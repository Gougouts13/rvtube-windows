using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using YoutubeExplode.Videos.Streams;

namespace RVTube;

/// <summary>Un Chromecast (ou télé / enceinte compatible Google Cast) trouvé sur le réseau.</summary>
public sealed record CastDevice(string Name, string Host, int Port, string Model, bool Video)
{
    public override string ToString() => Name + (Video ? "" : "   (son seul)") + (Model.Length > 0 ? "   —   " + Model : "");
}

/// <summary>Recherche des appareils Google Cast (mDNS « _googlecast._tcp.local ») sur toutes les cartes réseau.</summary>
public static class CastDiscovery
{
    public static async Task<List<CastDevice>> ScanAsync(TimeSpan duration)
    {
        var found = new Dictionary<string, CastDevice>();
        var query = BuildQuery();
        var sockets = new List<UdpClient>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                try
                {
                    var u = new UdpClient(new IPEndPoint(ua.Address, 0));
                    u.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, ua.Address.GetAddressBytes());
                    u.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
                    sockets.Add(u);
                }
                catch { }
            }
        }
        var target = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
        using var cts = new CancellationTokenSource(duration);
        var tasks = sockets.Select(async u =>
        {
            try
            {
                for (int k = 0; k < 2; k++) { await u.SendAsync(query, target); }
                while (!cts.IsCancellationRequested)
                {
                    var r = await u.ReceiveAsync(cts.Token);
                    foreach (var d in Parse(r.Buffer, r.RemoteEndPoint.Address))
                        lock (found) found[d.Host + ":" + d.Port] = d;
                }
            }
            catch { }
        }).ToList();
        await Task.WhenAll(tasks);
        foreach (var u in sockets) u.Dispose();
        return found.Values.OrderBy(d => d.Name).ToList();
    }

    static byte[] BuildQuery()
    {
        var b = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };   // id, flags, 1 question
        foreach (var label in "_googlecast._tcp.local".Split('.'))
        {
            b.Add((byte)label.Length);
            b.AddRange(Encoding.ASCII.GetBytes(label));
        }
        b.Add(0);
        b.AddRange(new byte[] { 0, 12, 0x80, 1 });   // type PTR, classe IN + « réponse directe »
        return b.ToArray();
    }

    static string ReadName(byte[] m, ref int pos)
    {
        var parts = new List<string>();
        int p = pos, jumps = 0;
        bool jumped = false;
        while (p < m.Length)
        {
            int len = m[p];
            if (len == 0) { p++; break; }
            if ((len & 0xC0) == 0xC0)
            {
                if (p + 1 >= m.Length || ++jumps > 20) break;
                int ptr = ((len & 0x3F) << 8) | m[p + 1];
                if (!jumped) pos = p + 2;
                jumped = true;
                p = ptr;
                continue;
            }
            if (p + 1 + len > m.Length) break;
            parts.Add(Encoding.UTF8.GetString(m, p + 1, len));
            p += 1 + len;
        }
        if (!jumped) pos = p;
        return string.Join(".", parts);
    }

    static int U16(byte[] m, int p) => (m[p] << 8) | m[p + 1];

    static IEnumerable<CastDevice> Parse(byte[] m, IPAddress from)
    {
        if (m.Length < 12) return [];
        int qd = U16(m, 4), an = U16(m, 6), ns = U16(m, 8), ar = U16(m, 10);
        int pos = 12;
        try
        {
            for (int i = 0; i < qd; i++) { ReadName(m, ref pos); pos += 4; }
            var instances = new List<string>();
            var srv = new Dictionary<string, (int port, string target)>(StringComparer.OrdinalIgnoreCase);
            var txt = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            var a = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < an + ns + ar; i++)
            {
                var name = ReadName(m, ref pos);
                int type = U16(m, pos), rdlen = U16(m, pos + 8);
                int rd = pos + 10;
                pos = rd + rdlen;
                if (pos > m.Length) break;
                switch (type)
                {
                    case 12: { int p = rd; var inst = ReadName(m, ref p); if (inst.Contains("_googlecast")) instances.Add(inst); break; }
                    case 33: { int p = rd + 6; srv[name] = (U16(m, rd + 4), ReadName(m, ref p)); break; }
                    case 16:
                    {
                        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        for (int p = rd; p < rd + rdlen;)
                        {
                            int l = m[p];
                            var kv = Encoding.UTF8.GetString(m, p + 1, Math.Min(l, rd + rdlen - p - 1));
                            var eq = kv.IndexOf('=');
                            if (eq > 0) d[kv[..eq]] = kv[(eq + 1)..];
                            p += 1 + l;
                        }
                        txt[name] = d;
                        break;
                    }
                    case 1 when rdlen == 4: a[name] = new IPAddress(m.AsSpan(rd, 4)); break;
                }
            }
            if (instances.Count == 0) instances.AddRange(srv.Keys);
            var res = new List<CastDevice>();
            foreach (var inst in instances.Distinct())
            {
                txt.TryGetValue(inst, out var t);
                t ??= new Dictionary<string, string>();
                int port = 8009;
                var host = from;
                if (srv.TryGetValue(inst, out var sv))
                {
                    port = sv.port;
                    if (a.TryGetValue(sv.target, out var ip)) host = ip;
                }
                int ca = int.TryParse(t.GetValueOrDefault("ca"), out var c) ? c : 5;
                var name = t.GetValueOrDefault("fn") ?? inst.Split('.')[0];
                res.Add(new CastDevice(name, host.ToString(), port, t.GetValueOrDefault("md") ?? "", (ca & 1) != 0));
            }
            return res;
        }
        catch { return []; }
    }
}

/// <summary>Connexion « Cast V2 » : TLS sur le port 8009, messages protobuf contenant du JSON.</summary>
public sealed class CastClient : IDisposable
{
    public const string NsConn = "urn:x-cast:com.google.cast.tp.connection";
    public const string NsHeartbeat = "urn:x-cast:com.google.cast.tp.heartbeat";
    public const string NsReceiver = "urn:x-cast:com.google.cast.receiver";
    public const string NsMedia = "urn:x-cast:com.google.cast.media";
    const string Sender = "sender-rvtube";

    readonly TcpClient _tcp;
    readonly SslStream _ssl;
    readonly SemaphoreSlim _write = new(1, 1);
    readonly CancellationTokenSource _cts = new();
    bool _open = true;

    public event Action<string, string, JsonObject>? Message;   // namespace, source, json
    public event Action? Closed;

    /// <summary>Adresse de ce PC sur le réseau, vue du Chromecast.</summary>
    public string LocalIp { get; }

    CastClient(TcpClient tcp, SslStream ssl)
    {
        _tcp = tcp; _ssl = ssl;
        LocalIp = ((IPEndPoint)tcp.Client.LocalEndPoint!).Address.MapToIPv4().ToString();
    }

    public static async Task<CastClient> ConnectAsync(string host, int port)
    {
        var tcp = new TcpClient();   // connexion directe sur le réseau local (jamais par le VPN)
        using (var t = new CancellationTokenSource(TimeSpan.FromSeconds(6)))
            await tcp.ConnectAsync(host, port, t.Token);
        // Les Chromecast ont un certificat auto-signé : on l'accepte (réseau local uniquement).
        var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync(host);
        var c = new CastClient(tcp, ssl);
        _ = c.ReadLoopAsync();
        _ = c.PingLoopAsync();
        return c;
    }

    static void Varint(List<byte> b, int v)
    {
        uint x = (uint)v;
        while (x >= 0x80) { b.Add((byte)(x | 0x80)); x >>= 7; }
        b.Add((byte)x);
    }

    static void Str(List<byte> b, byte tag, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        b.Add(tag); Varint(b, bytes.Length); b.AddRange(bytes);
    }

    static byte[] Encode(string src, string dst, string ns, string payload)
    {
        var b = new List<byte>();
        b.Add(0x08); Varint(b, 0);     // protocol_version = CASTV2_1_0
        Str(b, 0x12, src);             // source_id
        Str(b, 0x1a, dst);             // destination_id
        Str(b, 0x22, ns);              // namespace
        b.Add(0x28); Varint(b, 0);     // payload_type = STRING
        Str(b, 0x32, payload);         // payload_utf8
        return b.ToArray();
    }

    static (string src, string ns, string payload)? Decode(byte[] d)
    {
        int p = 0;
        long ReadVarint()
        {
            long r = 0; int shift = 0;
            while (true)
            {
                if (p >= d.Length) throw new IOException("message tronqué");
                byte c = d[p++];
                r |= (long)(c & 0x7f) << shift;
                if ((c & 0x80) == 0) return r;
                shift += 7;
            }
        }
        string src = "", ns = ""; string? payload = null;
        while (p < d.Length)
        {
            int key = (int)ReadVarint();
            switch (key & 7)
            {
                case 0: ReadVarint(); break;
                case 2:
                    int len = (int)ReadVarint();
                    if (p + len > d.Length) return null;
                    var s = Encoding.UTF8.GetString(d, p, len);
                    p += len;
                    switch (key >> 3) { case 2: src = s; break; case 4: ns = s; break; case 6: payload = s; break; }
                    break;
                default: return null;
            }
        }
        return payload == null ? null : (src, ns, payload);
    }

    public async Task SendAsync(string ns, string dst, JsonObject json)
    {
        var msg = Encode(Sender, dst, ns, json.ToJsonString());
        var len = BitConverter.GetBytes(msg.Length);
        if (BitConverter.IsLittleEndian) Array.Reverse(len);
        await _write.WaitAsync();
        try { await _ssl.WriteAsync(len); await _ssl.WriteAsync(msg); await _ssl.FlushAsync(); }
        finally { _write.Release(); }
    }

    async Task ReadExactAsync(byte[] b)
    {
        int o = 0;
        while (o < b.Length)
        {
            int n = await _ssl.ReadAsync(b.AsMemory(o), _cts.Token);
            if (n == 0) throw new IOException("connexion fermée");
            o += n;
        }
    }

    async Task ReadLoopAsync()
    {
        try
        {
            var lenBuf = new byte[4];
            while (_open)
            {
                await ReadExactAsync(lenBuf);
                int n = (lenBuf[0] << 24) | (lenBuf[1] << 16) | (lenBuf[2] << 8) | lenBuf[3];
                if (n <= 0 || n > 1 << 20) break;
                var b = new byte[n];
                await ReadExactAsync(b);
                if (Decode(b) is not { } m) continue;
                JsonObject? j;
                try { j = JsonNode.Parse(m.payload) as JsonObject; } catch { continue; }
                if (j == null) continue;
                if (m.ns == NsHeartbeat && (string?)j["type"] == "PING")
                {
                    try { await SendAsync(NsHeartbeat, m.src, new JsonObject { ["type"] = "PONG" }); } catch { }
                    continue;
                }
                Message?.Invoke(m.ns, m.src, j);
            }
        }
        catch { }
        if (_open) { Dispose(); Closed?.Invoke(); }
    }

    async Task PingLoopAsync()
    {
        try
        {
            while (_open)
            {
                await Task.Delay(5000, _cts.Token);
                await SendAsync(NsHeartbeat, "receiver-0", new JsonObject { ["type"] = "PING" });
            }
        }
        catch { }
    }

    public void Dispose()
    {
        _open = false;
        try { _cts.Cancel(); } catch { }
        try { _ssl.Dispose(); } catch { }
        try { _tcp.Dispose(); } catch { }
    }
}

public sealed record CastLoad(string Url, string ContentType, bool Live = false);
public sealed record CastMedia(string Title, string Subtitle, string? Thumb, List<CastLoad> Loads);

/// <summary>
/// Diffusion en cours (une seule à la fois) : lance le « Default Media Receiver » de Google sur
/// l'appareil et lui donne la vidéo à lire, servie par le relais de RV Tube.
/// </summary>
public static class CastSession
{
    const string AppId = "CC1AD845";   // Default Media Receiver

    static CastClient? _client;
    static string? _transport, _session;
    static int _mediaSession = -1, _requestId = 1;
    static volatile bool _loadFailed;
    static double _time;
    static DateTime _timeAt;
    static readonly List<string> Keys = new();

    public static CastDevice? Device { get; private set; }
    public static CastMedia? Media { get; private set; }
    public static string PlayerState { get; private set; } = "";
    public static string IdleReason { get; private set; } = "";
    public static double Duration { get; private set; }
    public static double Volume { get; private set; } = 1;
    public static bool Active => _client != null;

    /// <summary>Signalé à chaque changement (pas forcément sur le fil de l'interface).</summary>
    public static event Action? Changed;

    public static double Position =>
        PlayerState == "PLAYING" ? _time + (DateTime.UtcNow - _timeAt).TotalSeconds : _time;

    static int NextId() => Interlocked.Increment(ref _requestId);

    /// <summary>Connecte l'appareil et lance la lecture. [build] reçoit l'adresse réseau du PC.</summary>
    public static async Task StartAsync(CastDevice d, Func<string, Task<CastMedia>> build)
    {
        await StopAsync();
        var c = await CastClient.ConnectAsync(d.Host, d.Port);
        _client = c; Device = d;
        _transport = null; _session = null; _mediaSession = -1;
        PlayerState = ""; IdleReason = ""; _time = 0; Duration = 0;
        c.Message += Handle;
        c.Closed += End;
        try
        {
            await c.SendAsync(CastClient.NsConn, "receiver-0", new JsonObject { ["type"] = "CONNECT" });
            await c.SendAsync(CastClient.NsReceiver, "receiver-0",
                new JsonObject { ["type"] = "LAUNCH", ["appId"] = AppId, ["requestId"] = NextId() });
            if (!await WaitAsync(25, () => _transport != null))
                throw new IOException("L'appareil n'a pas lancé le lecteur Google Cast");
            await c.SendAsync(CastClient.NsConn, _transport!, new JsonObject { ["type"] = "CONNECT" });

            var m = await build(c.LocalIp);
            Media = m;
            bool ok = false;
            foreach (var l in m.Loads)
            {
                _loadFailed = false; _mediaSession = -1;
                await LoadAsync(m, l);
                await WaitAsync(40, () => _loadFailed || (_mediaSession >= 0 && PlayerState is "PLAYING" or "PAUSED" or "BUFFERING"));
                if (!_loadFailed && _mediaSession >= 0) { ok = true; break; }
            }
            if (!ok) throw new IOException("L'appareil n'a pas pu lire cette vidéo");
            Changed?.Invoke();
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    static async Task LoadAsync(CastMedia m, CastLoad l)
    {
        var meta = new JsonObject { ["metadataType"] = 0, ["title"] = m.Title, ["subtitle"] = m.Subtitle };
        if (m.Thumb != null) meta["images"] = new JsonArray(new JsonObject { ["url"] = m.Thumb });
        var media = new JsonObject
        {
            ["contentId"] = l.Url, ["contentUrl"] = l.Url,
            ["streamType"] = l.Live ? "LIVE" : "BUFFERED",
            ["contentType"] = l.ContentType, ["metadata"] = meta,
        };
        if (_client == null || _transport == null) return;
        await _client.SendAsync(CastClient.NsMedia, _transport, new JsonObject
        {
            ["type"] = "LOAD", ["requestId"] = NextId(), ["sessionId"] = _session,
            ["media"] = media, ["autoplay"] = true, ["currentTime"] = 0,
        });
    }

    static async Task<bool> WaitAsync(int seconds, Func<bool> cond)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (cond()) return true;
            if (_client == null) return false;
            await Task.Delay(100);
        }
        return false;
    }

    static void Handle(string ns, string src, JsonObject j)
    {
        var type = (string?)j["type"];
        switch (ns)
        {
            case CastClient.NsReceiver when type == "RECEIVER_STATUS":
            {
                if (j["status"] is not JsonObject st) return;
                if (st["volume"] is JsonObject v && v["level"] is JsonValue lv) Volume = lv.GetValue<double>();
                JsonObject? mine = null;
                if (st["applications"] is JsonArray apps)
                    foreach (var a in apps)
                        if (a is JsonObject ao && (string?)ao["appId"] == AppId) mine = ao;
                if (mine != null)
                {
                    _transport = (string?)mine["transportId"];
                    _session = (string?)mine["sessionId"];
                }
                else if (_transport != null) { End(); return; }   // quelqu'un d'autre a pris la main
                Changed?.Invoke();
                break;
            }
            case CastClient.NsMedia when type == "MEDIA_STATUS":
            {
                if (j["status"] is not JsonArray arr || arr.Count == 0 || arr[0] is not JsonObject s) return;
                if (s["mediaSessionId"] is JsonValue ms) _mediaSession = ms.GetValue<int>();
                if (s["playerState"] is JsonValue ps) PlayerState = ps.GetValue<string>();
                IdleReason = s["idleReason"] is JsonValue ir ? ir.GetValue<string>() : "";
                if (s["currentTime"] is JsonValue ct) { _time = ct.GetValue<double>(); _timeAt = DateTime.UtcNow; }
                if (s["media"] is JsonObject md && md["duration"] is JsonValue du && du.GetValue<double>() > 0) Duration = du.GetValue<double>();
                if (PlayerState == "IDLE" && IdleReason == "ERROR") _loadFailed = true;
                Changed?.Invoke();
                break;
            }
            case CastClient.NsMedia when type is "LOAD_FAILED" or "LOAD_CANCELLED" or "INVALID_REQUEST":
                _loadFailed = true;
                Changed?.Invoke();
                break;
            case CastClient.NsConn when type == "CLOSE" && src == _transport:
                End();
                break;
        }
    }

    static async Task MediaCmdAsync(string type, Action<JsonObject>? extra = null)
    {
        if (_client == null || _transport == null || _mediaSession < 0) return;
        var j = new JsonObject { ["type"] = type, ["requestId"] = NextId(), ["mediaSessionId"] = _mediaSession };
        extra?.Invoke(j);
        try { await _client.SendAsync(CastClient.NsMedia, _transport, j); } catch { End(); }
    }

    public static Task PlayAsync() => MediaCmdAsync("PLAY");
    public static Task PauseAsync() => MediaCmdAsync("PAUSE");
    public static Task RefreshAsync() => MediaCmdAsync("GET_STATUS");

    public static Task SeekAsync(double seconds)
    {
        _time = Math.Max(0, Duration > 0 ? Math.Min(seconds, Duration) : seconds);
        _timeAt = DateTime.UtcNow;
        return MediaCmdAsync("SEEK", j => j["currentTime"] = _time);
    }

    public static async Task SetVolumeAsync(double level)
    {
        Volume = Math.Clamp(level, 0, 1);
        if (_client == null) return;
        try
        {
            await _client.SendAsync(CastClient.NsReceiver, "receiver-0", new JsonObject
            {
                ["type"] = "SET_VOLUME", ["requestId"] = NextId(), ["volume"] = new JsonObject { ["level"] = Volume },
            });
        }
        catch { End(); }
    }

    /// <summary>Arrête la lecture sur l'appareil et termine la diffusion.</summary>
    public static async Task StopAsync()
    {
        var c = _client;
        if (c == null) return;
        try
        {
            if (_session != null)
                await c.SendAsync(CastClient.NsReceiver, "receiver-0",
                    new JsonObject { ["type"] = "STOP", ["sessionId"] = _session, ["requestId"] = NextId() });
        }
        catch { }
        End();
    }

    static readonly object Gate = new();

    static void End()
    {
        CastClient? c;
        lock (Gate) { c = _client; _client = null; }
        if (c == null) return;
        c.Dispose();
        _transport = null; _session = null; _mediaSession = -1;
        PlayerState = ""; Media = null;
        foreach (var k in Keys) Relay.Remove(k);
        Keys.Clear();
        Changed?.Invoke();
    }

    // ----- Préparation du média -----

    /// <summary>
    /// Flux DASH (meilleure qualité jusqu'en 1080p, image et son séparés) servi par le relais,
    /// ou le son seul pour une enceinte.
    /// </summary>
    public static async Task<CastMedia> BuildMediaAsync(StreamManifest m, string title, string subtitle, string? thumb,
        TimeSpan duration, string localIp, bool video)
    {
        var port = Relay.LanPort;
        var b = $"http://{localIp}:{port}";
        var (videos, audio) = Yt.PickCast(m);
        if (audio == null) throw new IOException("Aucun son compatible avec le Chromecast pour cette vidéo");
        var loads = new List<CastLoad>();
        var ak = Relay.Put("ca", new Relay.Src(audio.Url, audio.Size.Bytes, "audio/mp4"));
        Keys.Add(ak);
        if (!video)
        {
            loads.Add(new CastLoad($"{b}/s/{ak}", "audio/mp4"));
            return new CastMedia(title, subtitle, thumb, loads);
        }
        var aIdx = await ProbeAsync(audio.Url);
        var reps = new List<(VideoOnlyStreamInfo s, string key, (long initEnd, long idxStart, long idxEnd) idx)>();
        foreach (var v in videos)
        {
            var idx = await ProbeAsync(v.Url);
            if (idx == null) continue;
            var k = Relay.Put("cv", new Relay.Src(v.Url, v.Size.Bytes, "video/mp4"));
            Keys.Add(k);
            reps.Add((v, k, idx.Value));
        }
        if (reps.Count == 0 || aIdx == null) throw new IOException("Format de la vidéo non pris en charge par le Chromecast");
        Relay.Manifest = Dash(duration, b, reps, (audio, ak, aIdx.Value));
        loads.Add(new CastLoad($"{b}/manifest.mpd", "application/dash+xml"));
        return new CastMedia(title, subtitle, thumb, loads);
    }

    /// <summary>
    /// Trouve dans un fichier MP4 la fin de l'en-tête (ftyp + moov) et la table d'index (sidx),
    /// nécessaires au Chromecast pour lire et avancer dans la vidéo.
    /// </summary>
    static async Task<(long initEnd, long idxStart, long idxEnd)?> ProbeAsync(string url)
    {
        try
        {
            long pos = 0, initEnd = -1;
            for (int i = 0; i < 8; i++)
            {
                var h = await Relay.FetchAsync(url, pos, pos + 15);
                if (h.Length < 8) return null;
                long size = ((long)h[0] << 24) | ((long)h[1] << 16) | ((long)h[2] << 8) | h[3];
                var type = Encoding.ASCII.GetString(h, 4, 4);
                if (size == 1 && h.Length >= 16)
                {
                    size = 0;
                    for (int k = 8; k < 16; k++) size = (size << 8) | h[k];
                }
                if (size < 8) return null;
                if (type == "sidx") return initEnd > 0 ? (initEnd, pos, pos + size - 1) : null;
                if (type == "moov") initEnd = pos + size - 1;
                pos += size;
            }
        }
        catch { }
        return null;
    }

    static string Esc(string s) => s.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;");

    static string Dash(TimeSpan duration, string b,
        List<(VideoOnlyStreamInfo s, string key, (long initEnd, long idxStart, long idxEnd) idx)> videos,
        (IStreamInfo s, string key, (long initEnd, long idxStart, long idxEnd) idx) audio)
    {
        var d = $"PT{Math.Max(1, (int)duration.TotalSeconds)}S";
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<MPD xmlns=\"urn:mpeg:dash:schema:mpd:2011\" profiles=\"urn:mpeg:dash:profile:isoff-on-demand:2011\" ");
        sb.Append($"type=\"static\" mediaPresentationDuration=\"{d}\" minBufferTime=\"PT2S\">\n");
        sb.Append($"<Period id=\"0\" start=\"PT0S\" duration=\"{d}\">\n");
        sb.Append("<AdaptationSet id=\"0\" contentType=\"video\" mimeType=\"video/mp4\" subsegmentAlignment=\"true\" subsegmentStartsWithSAP=\"1\">\n");
        int n = 0;
        foreach (var (s, key, idx) in videos)
        {
            var fps = s.VideoQuality.Framerate > 0 ? $" frameRate=\"{s.VideoQuality.Framerate}\"" : "";
            sb.Append($"<Representation id=\"v{n++}\" codecs=\"{Esc(s.VideoCodec)}\" bandwidth=\"{Math.Max(1, s.Bitrate.BitsPerSecond)}\" ");
            sb.Append($"width=\"{s.VideoResolution.Width}\" height=\"{s.VideoResolution.Height}\"{fps}>\n");
            sb.Append($"<BaseURL>{b}/s/{key}</BaseURL>\n");
            sb.Append($"<SegmentBase indexRange=\"{idx.idxStart}-{idx.idxEnd}\"><Initialization range=\"0-{idx.initEnd}\"/></SegmentBase>\n");
            sb.Append("</Representation>\n");
        }
        sb.Append("</AdaptationSet>\n");
        var ac = audio.s is AudioOnlyStreamInfo ao ? ao.AudioCodec : "mp4a.40.2";
        sb.Append("<AdaptationSet id=\"1\" contentType=\"audio\" mimeType=\"audio/mp4\" subsegmentAlignment=\"true\" subsegmentStartsWithSAP=\"1\">\n");
        sb.Append($"<Representation id=\"a0\" codecs=\"{Esc(ac)}\" bandwidth=\"{Math.Max(1, audio.s.Bitrate.BitsPerSecond)}\" audioSamplingRate=\"44100\">\n");
        sb.Append("<AudioChannelConfiguration schemeIdUri=\"urn:mpeg:dash:23003:3:audio_channel_configuration:2011\" value=\"2\"/>\n");
        sb.Append($"<BaseURL>{b}/s/{audio.key}</BaseURL>\n");
        sb.Append($"<SegmentBase indexRange=\"{audio.idx.idxStart}-{audio.idx.idxEnd}\"><Initialization range=\"0-{audio.idx.initEnd}\"/></SegmentBase>\n");
        sb.Append("</Representation>\n</AdaptationSet>\n</Period>\n</MPD>\n");
        return sb.ToString();
    }
}
