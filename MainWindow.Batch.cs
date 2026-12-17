using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace RVTube;

/// <summary>Téléchargement d'une playlist entière.</summary>
public partial class MainWindow
{
    static readonly (string label, string kind, int height)[] BatchFormats =
    {
        ("Vidéo MP4 — 1080p maximum", "video", 1080),
        ("Vidéo MP4 — 720p maximum (fichiers plus légers)", "video", 720),
        ("Vidéo MP4 — 480p maximum (encore plus légers)", "video", 480),
        ("Audio seul — M4A", "m4a", 0),
        ("Audio seul — MP3", "mp3", 0),
    };

    /// <summary>Menu « Télécharger tout » : choix du format, puis téléchargement de toute la liste.</summary>
    void DownloadAllMenu(FrameworkElement target, Func<Task<List<VideoItem>>> videos, string name)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, FontSize = 14 };
        menu.Items.Add(new MenuItem { Header = $"Télécharger toute la playlist « {name} » :", IsEnabled = false });
        foreach (var (label, kind, height) in BatchFormats)
        {
            var mi = new MenuItem { Header = label, Padding = new Thickness(6, 5, 6, 5) };
            mi.Click += async (_, _) => await DownloadAllAsync(await videos(), name, kind, height);
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    /// <summary>Les vidéos d'une liste affichée (toute la playlist YouTube est d'abord lue).</summary>
    Func<Task<List<VideoItem>>> ShownVideos(ObservableCollection<VideoItem> items, Func<int, Task<List<VideoItem>>>? more) => async () =>
    {
        if (more != null) { ShowToast("Lecture de toute la playlist…"); await LoadAllAsync(items, more); }
        return items.Where(v => !v.IsList).ToList();
    };

    async Task DownloadAllAsync(List<VideoItem> videos, string name, string kind, int height)
    {
        if (videos.Count == 0) { ShowToast("Cette playlist est vide"); return; }
        var folder = Path.Combine(Yt.DownloadFolder, Yt.SafeName(name));
        var ext = Yt.ExtensionOf(kind);
        var digits = Math.Max(2, videos.Count.ToString().Length);
        var already = 0;
        var jobs = new List<(VideoItem v, DownloadItem d)>();
        for (int i = 0; i < videos.Count; i++)
        {
            var v = videos[i];
            var fileBase = $"{(i + 1).ToString().PadLeft(digits, '0')} - {v.Title}";
            var d = new DownloadItem
            {
                Title = $"{name} · {fileBase}" + (kind == "video" ? "" : $" ({kind.ToUpperInvariant()})"),
                Folder = folder, FileBase = fileBase, MetaTitle = v.Title,
            };
            // Déjà téléchargée (playlist relancée) : on ne recommence pas
            if (File.Exists(Path.Combine(folder, Yt.SafeName(fileBase) + ext)))
            {
                d.FilePath = Path.Combine(folder, Yt.SafeName(fileBase) + ext);
                d.Status = "Déjà téléchargée";
                d.Progress = 100;
                d.Done = true;
                already++;
            }
            else jobs.Add((v, d));
            _downloads.Add(d);
        }
        _downloadsShown = true;
        if (!_fullscreen) DownloadsPanel.Visibility = Visibility.Visible;
        foreach (var (_, d) in jobs)
            d.PropertyChanged += (_, a) => { if (a.PropertyName == nameof(DownloadItem.Done)) UpdateDownloadsLabel(); };
        UpdateDownloadsLabel();
        ShowToast($"Téléchargement de « {name} » : {jobs.Count} vidéos" + (already > 0 ? $" ({already} déjà là)" : "") +
                  $"  →  Téléchargements\\RV Tube\\{Yt.SafeName(name)}");

        // Deux à la fois : plus rapide, sans trop solliciter YouTube
        using var sem = new SemaphoreSlim(2);
        int ok = 0, failed = 0, cancelled = 0;
        await Task.WhenAll(jobs.Select(async job =>
        {
            var (v, d) = job;
            try { await sem.WaitAsync(d.Cts.Token); }
            catch (OperationCanceledException) { d.Status = "Annulé"; d.Done = true; Interlocked.Increment(ref cancelled); return; }
            try
            {
                d.Status = "Préparation…";
                var m = await Yt.Client.Videos.Streams.GetManifestAsync(v.Id, d.Cts.Token);
                var c = Yt.ChoiceFor(m, kind, height);
                await Yt.DownloadAsync(d, c);
                if (d.Status.StartsWith("Terminé")) Interlocked.Increment(ref ok);
                else if (d.Status == "Annulé") Interlocked.Increment(ref cancelled);
                else Interlocked.Increment(ref failed);
            }
            catch (OperationCanceledException) { d.Status = "Annulé"; d.Done = true; Interlocked.Increment(ref cancelled); }
            catch (Exception ex)
            {
                d.Status = "Échec : " + ex.Message.Split('\n')[0];
                d.Done = true;
                Interlocked.Increment(ref failed);
            }
            finally { sem.Release(); }
        }));
        UpdateDownloadsLabel();
        var msg = $"« {name} » : {ok + already} / {videos.Count} vidéos téléchargées";
        if (failed > 0) msg += $", {failed} en échec";
        if (cancelled > 0) msg += $", {cancelled} annulées";
        ShowToast(msg);
        if (failed > 0 && ok == 0)
            MessageBox.Show(this, msg + ".\n\nSi YouTube refuse tout, activez le VPN (bouton « VPN ») puis relancez « Télécharger tout » : " +
                "les vidéos déjà téléchargées ne sont pas refaites.", "Télécharger la playlist", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    void CancelAll_Click(object s, RoutedEventArgs e)
    {
        foreach (var d in _downloads.Where(d => d.Running)) d.Cts.Cancel();
    }

    void ClearDownloads_Click(object s, RoutedEventArgs e)
    {
        foreach (var d in _downloads.Where(d => d.Done).ToList()) _downloads.Remove(d);
        UpdateDownloadsLabel();
        if (_downloads.Count == 0) { _downloadsShown = false; DownloadsPanel.Visibility = Visibility.Collapsed; }
    }
}
