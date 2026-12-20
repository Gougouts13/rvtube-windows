using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;
using Container = YoutubeExplode.Videos.Streams.Container;

namespace RVTube;

/// <summary>
/// Une ligne de la liste de droite : une vidéo, une playlist YouTube (Kind = "yt")
/// ou une de mes playlists (Kind = "mine", Tag = la Playlist).
/// </summary>
public sealed class VideoItem : INotifyPropertyChanged
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Author { get; init; }
    public string Duration { get; init; } = "";
    public string? Thumb { get; init; }
    public string Kind { get; init; } = "video";
    public object? Tag { get; init; }
    public bool IsList => Kind != "video";
    /// <summary>Une de mes playlists (corbeille affichée dans la liste).</summary>
    public bool IsMine => Kind == "mine";

    bool _playing;
    /// <summary>Vidéo en cours de lecture (repérée dans la liste).</summary>
    public bool Playing { get => _playing; set { if (_playing == value) return; _playing = value; PropertyChanged?.Invoke(this, new(nameof(Playing))); } }

    System.Windows.Media.ImageSource? _image;
    /// <summary>Miniature, téléchargée par le client de l'appli (donc par le VPN s'il est actif).</summary>
    public System.Windows.Media.ImageSource? Image { get => _image; private set { _image = value; PropertyChanged?.Invoke(this, new(nameof(Image))); } }
    public event PropertyChangedEventHandler? PropertyChanged;

    public async Task LoadImageAsync()
    {
        if (Thumb == null) return;
        try
        {
            var bytes = await Yt.Http.GetByteArrayAsync(Thumb);
            var b = new System.Windows.Media.Imaging.BitmapImage();
            b.BeginInit();
            b.StreamSource = new MemoryStream(bytes);
            b.DecodePixelWidth = 336;
            b.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            b.EndInit();
            b.Freeze();
            Image = b;
        }
        catch { }
    }
}

/// <summary>Un choix proposé dans le menu « Télécharger ».</summary>
public sealed class DownloadChoice
{
    public required string Label { get; init; }
    public IVideoStreamInfo? Video { get; init; }
    public required IStreamInfo Audio { get; init; }
    public string Kind { get; init; } = "video"; // video | m4a | mp3
}

/// <summary>Un téléchargement affiché dans le panneau « Téléchargements ».</summary>
public sealed class DownloadItem : INotifyPropertyChanged
{
    public required string Title { get; init; }
    public CancellationTokenSource Cts { get; } = new();
    string _status = "En attente…";
    double _progress;
    bool _done;
    public string? FilePath { get; set; }
    /// <summary>Dossier, nom de fichier et titre (métadonnées) imposés, pour les playlists.</summary>
    public string? Folder { get; init; }
    public string? FileBase { get; init; }
    public string? MetaTitle { get; init; }
    public string Status { get => _status; set { _status = value; On(); } }
    public double Progress { get => _progress; set { _progress = value; On(); } }
    public bool Done { get => _done; set { _done = value; On(); On(nameof(Running)); } }
    public bool Running => !_done;
    public event PropertyChangedEventHandler? PropertyChanged;
    void On([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new(p));
}

public static class Yt
{
    /// <summary>Client HTTP de toute l'appli ; reconstruit quand le VPN est activé ou coupé.</summary>
    public static HttpClient Http { get; private set; } = new(Vpn.Handler(null)) { Timeout = TimeSpan.FromSeconds(60) };
    public static YoutubeClient Client { get; private set; } = new(Http);

    public static void Rebuild(Vpn.Settings? vpn)
    {
        Http = new HttpClient(Vpn.Handler(vpn)) { Timeout = TimeSpan.FromSeconds(60) };
        Client = new YoutubeClient(Http);
    }

    public static string FormatTime(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    static string? Thumb(IReadOnlyList<Thumbnail> t) =>
        t.OrderBy(x => Math.Abs(x.Resolution.Width - 336)).FirstOrDefault()?.Url;

    public static VideoItem Item(IVideo v) => new()
    {
        Id = v.Id.Value,
        Title = v.Title,
        Author = v.Author.ChannelTitle,
        Duration = v.Duration is { } d ? FormatTime(d) : "En direct",
        Thumb = Thumb(v.Thumbnails),
    };

    public static VideoItem Item(YoutubeExplode.Search.PlaylistSearchResult p) => new()
    {
        Id = p.Id.Value,
        Title = p.Title,
        Author = p.Author?.ChannelTitle ?? "YouTube",
        Duration = "Playlist",
        Thumb = Thumb(p.Thumbnails),
        Kind = "yt",
    };

    /// <summary>Lit la suite d'une liste YouTube, n éléments à la fois (résultats, playlist…).</summary>
    public static Func<int, Task<List<VideoItem>>> Pager<T>(IAsyncEnumerable<T> source, Func<T, VideoItem> map)
    {
        var it = source.GetAsyncEnumerator();
        var gate = new SemaphoreSlim(1, 1);
        bool end = false;
        return async n =>
        {
            await gate.WaitAsync();
            try
            {
                var list = new List<VideoItem>();
                while (!end && list.Count < n)
                {
                    if (!await it.MoveNextAsync()) { end = true; break; }
                    list.Add(map(it.Current));
                }
                foreach (var v in list) _ = v.LoadImageAsync();
                return list;
            }
            finally { gate.Release(); }
        };
    }

    /// <summary>Flux pour la lecture : vidéo H.264 jusqu'à 1080p + meilleur son (ou flux tout-en-un).</summary>
    public static (IStreamInfo video, IStreamInfo? audio) PickPlayback(StreamManifest m)
    {
        var audio = BestAudio(m);
        var vids = m.GetVideoOnlyStreams().Where(s => s.VideoQuality.MaxHeight <= 1080).ToList();
        var v = vids.Where(s => s.VideoCodec.StartsWith("avc1")).OrderByDescending(s => s.VideoQuality).FirstOrDefault()
                ?? vids.OrderByDescending(s => s.VideoQuality).FirstOrDefault();
        if (v != null && audio != null) return (v, audio);
        var muxed = m.GetMuxedStreams().GetWithHighestVideoQuality()
                    ?? throw new InvalidOperationException("Aucun flux lisible pour cette vidéo.");
        return (muxed, null);
    }

    /// <summary>Flux pour le Chromecast : vidéos H.264/MP4 jusqu'à 1080p (3 max) + son AAC/MP4.</summary>
    public static (List<VideoOnlyStreamInfo> videos, IStreamInfo? audio) PickCast(StreamManifest m)
    {
        var vids = m.GetVideoOnlyStreams()
            .Where(s => s.Container == Container.Mp4 && s.VideoCodec.StartsWith("avc1") && s.VideoQuality.MaxHeight <= 1080)
            .GroupBy(s => s.VideoQuality.MaxHeight).Select(g => g.OrderByDescending(s => s.VideoQuality.Framerate).First())
            .OrderByDescending(s => s.VideoQuality.MaxHeight).Take(3).ToList();
        var audio = m.GetAudioOnlyStreams().Where(s => s.Container == Container.Mp4).OrderByDescending(s => s.Bitrate).FirstOrDefault();
        return (vids, audio);
    }

    public static IStreamInfo? BestAudio(StreamManifest m) =>
        m.GetAudioOnlyStreams().Where(s => s.Container == Container.Mp4).OrderByDescending(s => s.Bitrate).FirstOrDefault()
        ?? (IStreamInfo?)m.GetAudioOnlyStreams().OrderByDescending(s => s.Bitrate).FirstOrDefault();

    public static string ExtensionOf(string kind) => kind switch { "m4a" => ".m4a", "mp3" => ".mp3", _ => ".mp4" };

    /// <summary>Format pour un téléchargement de playlist : vidéo jusqu'à maxHeight, ou son seul.</summary>
    public static DownloadChoice ChoiceFor(StreamManifest m, string kind, int maxHeight)
    {
        var audio = BestAudio(m) ?? throw new InvalidOperationException("pas de son disponible");
        if (kind != "video") return new DownloadChoice { Label = kind, Audio = audio, Kind = kind };
        var all = m.GetVideoOnlyStreams().ToList();
        if (all.Count == 0) throw new InvalidOperationException("pas d'image disponible");
        var under = all.Where(s => s.VideoQuality.MaxHeight <= maxHeight).ToList();
        var pool = under.Count > 0 ? under : all.Where(s => s.VideoQuality.MaxHeight == all.Min(x => x.VideoQuality.MaxHeight)).ToList();
        var v = pool.OrderByDescending(s => s.VideoQuality.MaxHeight)
                    .ThenByDescending(s => s.VideoCodec.StartsWith("avc1"))
                    .ThenByDescending(s => s.Container == Container.Mp4).First();
        return new DownloadChoice { Label = v.VideoQuality.Label, Video = v, Audio = audio, Kind = "video" };
    }

    public static List<DownloadChoice> Choices(StreamManifest m)
    {
        var res = new List<DownloadChoice>();
        var audio = BestAudio(m);
        if (audio == null) return res;
        foreach (var g in m.GetVideoOnlyStreams().GroupBy(s => s.VideoQuality.Label)
                     .OrderByDescending(g => g.First().VideoQuality))
        {
            // Préférer H.264 (lisible partout), puis MP4, puis le reste
            var v = g.OrderByDescending(s => s.VideoCodec.StartsWith("avc1"))
                     .ThenByDescending(s => s.Container == Container.Mp4).First();
            var mb = (v.Size.Bytes + audio.Size.Bytes) / 1_048_576.0;
            res.Add(new DownloadChoice { Label = $"Vidéo {g.Key}  —  MP4  (≈ {mb:0} Mo)", Video = v, Audio = audio });
        }
        var amb = audio.Size.Bytes / 1_048_576.0;
        res.Add(new DownloadChoice { Label = $"Audio seul  —  M4A  (≈ {amb:0} Mo)", Audio = audio, Kind = "m4a" });
        res.Add(new DownloadChoice { Label = "Audio seul  —  MP3", Audio = audio, Kind = "mp3" });
        return res;
    }

    public static string DownloadFolder
    {
        get
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "RV Tube");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    sealed class Counter { public long Value; }

    /// <summary>Télécharge et assemble image + son dans Téléchargements\RV Tube.</summary>
    public static async Task DownloadAsync(DownloadItem item, DownloadChoice c)
    {
        var ct = item.Cts.Token;
        var dir = item.Folder ?? DownloadFolder;
        Directory.CreateDirectory(dir);
        var stamp = Guid.NewGuid().ToString("N")[..8];
        var vPart = Path.Combine(dir, $".rvtube-{stamp}.video");
        var aPart = Path.Combine(dir, $".rvtube-{stamp}.audio");
        try
        {
            long total = c.Audio.Size.Bytes + (c.Video?.Size.Bytes ?? 0);
            var done = new Counter();
            item.Status = "Téléchargement…";
            using var ui = new PeriodicTimer(TimeSpan.FromMilliseconds(400));
            var fetch = Task.Run(async () =>
            {
                if (c.Video != null) await FetchAsync(c.Video.Url, c.Video.Size.Bytes, vPart, done, ct);
                await FetchAsync(c.Audio.Url, c.Audio.Size.Bytes, aPart, done, ct);
            }, ct);
            while (!fetch.IsCompleted)
            {
                await Task.WhenAny(fetch, ui.WaitForNextTickAsync(ct).AsTask());
                var got = Interlocked.Read(ref done.Value);
                item.Progress = total > 0 ? 100.0 * got / total : 0;
                item.Status = $"Téléchargement… {got / 1_048_576.0:0} / {total / 1_048_576.0:0} Mo";
            }
            await fetch;

            item.Status = "Assemblage…";
            var ext = c.Kind switch { "m4a" => ".m4a", "mp3" => ".mp3", _ => ".mp4" };
            var output = UniquePath(dir, SafeName(item.FileBase ?? item.Title), ext);
            var args = c.Kind switch
            {
                "m4a" => $"-i \"{aPart}\" -vn -c copy -movflags +faststart",
                "mp3" => $"-i \"{aPart}\" -vn -c:a libmp3lame -q:a 2",
                _ => $"-i \"{vPart}\" -i \"{aPart}\" -map 0:v:0 -map 1:a:0 -c copy -movflags +faststart",
            };
            await RunFfmpegAsync($"-y -hide_banner -loglevel error {args} -metadata title=\"{(item.MetaTitle ?? item.Title).Replace("\"", "'")}\" \"{output}\"", ct);
            item.FilePath = output;
            item.Progress = 100;
            item.Status = "Terminé  —  " + Path.GetFileName(output);
        }
        catch (OperationCanceledException)
        {
            item.Status = "Annulé";
        }
        catch (Exception ex)
        {
            item.Status = "Échec : " + ex.Message;
        }
        finally
        {
            item.Done = true;
            TryDelete(vPart);
            TryDelete(aPart);
        }
    }

    /// <summary>
    /// Télécharge par morceaux de 8 Mo, 4 à la fois : YouTube bride les requêtes ouvertes,
    /// pas les requêtes bornées.
    /// </summary>
    static async Task FetchAsync(string url, long size, string path, Counter done, CancellationToken ct)
    {
        const long chunk = 8L * 1024 * 1024;
        using var handle = File.OpenHandle(path, FileMode.Create, FileAccess.Write, FileShare.None,
            FileOptions.Asynchronous, size);
        using var sem = new SemaphoreSlim(4);
        var tasks = new List<Task>();
        for (long off = 0; off < size; off += chunk)
        {
            long start = off, end = Math.Min(size, off + chunk) - 1;
            await sem.WaitAsync(ct);
            tasks.Add(Task.Run(async () =>
            {
                try { await FetchRangeAsync(url, start, end, handle, done, ct); }
                finally { sem.Release(); }
            }, ct));
        }
        await Task.WhenAll(tasks);
    }

    static async Task FetchRangeAsync(string url, long start, long end, Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        Counter done, CancellationToken ct)
    {
        long pos = start;
        var buf = new byte[128 * 1024];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Range = new RangeHeaderValue(pos, end);
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                await using var s = await resp.Content.ReadAsStreamAsync(ct);
                int n;
                while ((n = await s.ReadAsync(buf, ct)) > 0)
                {
                    await RandomAccess.WriteAsync(handle, buf.AsMemory(0, n), pos, ct);
                    pos += n;
                    Interlocked.Add(ref done.Value, n);
                }
                if (pos <= end) throw new IOException("Transfert interrompu");
                return;
            }
            catch (Exception) when (attempt < 5 && !ct.IsCancellationRequested)
            {
                await Task.Delay(1000 * (attempt + 1), ct);
            }
        }
    }

    public static string FfmpegPath
    {
        get
        {
            var local = Path.Combine(App.Dir, "ffmpeg.exe");
            return File.Exists(local) ? local : "ffmpeg";
        }
    }

    static async Task RunFfmpegAsync(string args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(FfmpegPath, args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg introuvable");
        var err = p.StandardError.ReadToEndAsync(ct);
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { try { p.Kill(); } catch { } throw; }
        if (p.ExitCode != 0) throw new InvalidOperationException("assemblage impossible : " + (await err).Trim());
    }

    public static string SafeName(string s)
    {
        foreach (var ch in Path.GetInvalidFileNameChars()) s = s.Replace(ch, ' ');
        s = string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.');
        return s.Length > 120 ? s[..120] : (s.Length == 0 ? "video" : s);
    }

    static string UniquePath(string dir, string name, string ext)
    {
        var p = Path.Combine(dir, name + ext);
        for (int i = 2; File.Exists(p); i++) p = Path.Combine(dir, $"{name} ({i}){ext}");
        return p;
    }

    static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
}
