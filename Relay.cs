using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace RVTube;

/// <summary>
/// Petit serveur HTTP intégré. Le lecteur VLC du PC et le Chromecast y lisent les vidéos, que
/// RV Tube va chercher chez YouTube (par le VPN s'il est actif, par morceaux de 4 Mo pour éviter le bridage).
/// Les liens YouTube sont liés à l'adresse internet de RV Tube : ni VLC ni le Chromecast ne pourraient
/// les lire directement quand le VPN est actif.
/// </summary>
public static class Relay
{
    public sealed record Src(string Url, long Length, string Mime);

    static readonly ConcurrentDictionary<string, Src> Srcs = new();
    static TcpListener? _local, _lan;
    static int _counter;
    const long Chunk = 4L * 1024 * 1024;

    public static string Manifest { get; set; } = "";

    /// <summary>Port réservé à ce PC (lecteur VLC), invisible du réseau.</summary>
    public static int LocalPort => (_local ??= Listen(IPAddress.Loopback)).LocalEndpoint is IPEndPoint ep ? ep.Port : 0;

    /// <summary>Port ouvert sur le réseau local, pour le Chromecast (Windows peut demander l'autorisation).</summary>
    public static int LanPort => (_lan ??= Listen(IPAddress.Any)).LocalEndpoint is IPEndPoint ep ? ep.Port : 0;

    static TcpListener Listen(IPAddress addr)
    {
        var l = new TcpListener(addr, 0);
        l.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await l.AcceptTcpClientAsync(); } catch { break; }
                _ = Task.Run(() => ServeAsync(c));
            }
        });
        return l;
    }

    /// <summary>Enregistre un flux et renvoie sa clé (unique, pour éviter tout mélange entre vidéos).</summary>
    public static string Put(string prefix, Src s)
    {
        var key = prefix + Interlocked.Increment(ref _counter);
        Srcs[key] = s;
        return key;
    }

    public static void Remove(string? key) { if (key != null) Srcs.TryRemove(key, out _); }

    static async Task<string?> ReadLineAsync(Stream s)
    {
        var sb = new StringBuilder();
        var b = new byte[1];
        while (true)
        {
            if (await s.ReadAsync(b) == 0) return sb.Length == 0 ? null : sb.ToString();
            if (b[0] == '\n') return sb.ToString().TrimEnd('\r');
            if (sb.Length > 8192) throw new IOException("ligne trop longue");
            sb.Append((char)b[0]);
        }
    }

    static async Task ServeAsync(TcpClient c)
    {
        using var _ = c;
        try
        {
            c.NoDelay = true;
            var s = c.GetStream();
            var first = await ReadLineAsync(s);
            if (first == null) return;
            var parts = first.Split(' ');
            if (parts.Length < 2) return;
            var method = parts[0].ToUpperInvariant();
            var path = parts[1].Split('?')[0];
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                var h = await ReadLineAsync(s);
                if (h == null) return;
                if (h.Length == 0) break;
                var i = h.IndexOf(':');
                if (i > 0) headers[h[..i].Trim()] = h[(i + 1)..].Trim();
            }
            if (method == "OPTIONS") await HeadAsync(s, "204 No Content", new() { ["Content-Length"] = "0" });
            else if (path == "/manifest.mpd")
            {
                var b = Encoding.UTF8.GetBytes(Manifest);
                await HeadAsync(s, "200 OK", new() { ["Content-Type"] = "application/dash+xml", ["Content-Length"] = b.Length.ToString() });
                if (method != "HEAD") await s.WriteAsync(b);
            }
            else if (path.StartsWith("/s/") && Srcs.TryGetValue(path[3..], out var src))
                await StreamAsync(s, method, src, headers.GetValueOrDefault("Range"));
            else await HeadAsync(s, "404 Not Found", new() { ["Content-Length"] = "0" });
            await s.FlushAsync();
        }
        catch
        {
            // le lecteur a fermé la connexion (avance rapide, arrêt…) : normal
        }
    }

    static async Task HeadAsync(Stream s, string status, Dictionary<string, string> h)
    {
        var sb = new StringBuilder($"HTTP/1.1 {status}\r\n");
        sb.Append("Access-Control-Allow-Origin: *\r\n");
        sb.Append("Access-Control-Allow-Methods: GET, HEAD, OPTIONS\r\n");
        sb.Append("Access-Control-Allow-Headers: Range, Content-Type, Origin, Accept\r\n");
        sb.Append("Access-Control-Expose-Headers: Content-Length, Content-Range, Accept-Ranges\r\n");
        foreach (var (k, v) in h) sb.Append($"{k}: {v}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        await s.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
    }

    static async Task StreamAsync(Stream s, string method, Src src, string? range)
    {
        long total = src.Length, start = 0, end = total - 1;
        var m = range == null ? null : Regex.Match(range, @"bytes=(\d*)-(\d*)");
        bool partial = m is { Success: true };
        if (partial)
        {
            var a = m!.Groups[1].Value; var b = m.Groups[2].Value;
            if (a.Length == 0) start = Math.Max(0, total - (long.TryParse(b, out var n) ? n : 0));
            else
            {
                start = long.Parse(a);
                if (b.Length > 0) end = Math.Min(long.Parse(b), total - 1);
            }
        }
        if (start >= total || start > end)
        {
            await HeadAsync(s, "416 Range Not Satisfiable", new() { ["Content-Range"] = $"bytes */{total}", ["Content-Length"] = "0" });
            return;
        }
        var h = new Dictionary<string, string>
        {
            ["Content-Type"] = src.Mime, ["Content-Length"] = (end - start + 1).ToString(), ["Accept-Ranges"] = "bytes",
        };
        if (partial) h["Content-Range"] = $"bytes {start}-{end}/{total}";
        await HeadAsync(s, partial ? "206 Partial Content" : "200 OK", h);
        if (method == "HEAD") return;

        var buf = new byte[64 * 1024];
        long pos = start;
        while (pos <= end)
        {
            long to = Math.Min(end, pos + Chunk - 1), before = pos;
            using (var req = new HttpRequestMessage(HttpMethod.Get, src.Url))
            {
                req.Headers.Range = new RangeHeaderValue(pos, to);
                using var resp = await Yt.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                if (resp.StatusCode != HttpStatusCode.PartialContent)
                    throw new IOException("YouTube : HTTP " + (int)resp.StatusCode);
                await using var body = await resp.Content.ReadAsStreamAsync();
                int n;
                while (pos <= to && (n = await body.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, to - pos + 1)))) > 0)
                {
                    await s.WriteAsync(buf.AsMemory(0, n));
                    pos += n;
                }
            }
            if (pos == before) throw new IOException("YouTube : réponse vide");
        }
    }

    /// <summary>Lit les premiers octets d'un flux via le client de l'appli.</summary>
    public static async Task<byte[]> FetchAsync(string url, long from, long to)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new RangeHeaderValue(from, to);
        using var resp = await Yt.Http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync();
    }
}
