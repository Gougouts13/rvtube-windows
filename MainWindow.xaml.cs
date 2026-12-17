using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using YoutubeExplode.Search;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;

namespace RVTube;

/// <summary>Miniatures chargées en petite taille, sans bloquer.</summary>
public sealed class ThumbConverter : IValueConverter
{
    public object? Convert(object value, Type t, object p, CultureInfo c)
    {
        if (value is not string url) return null;
        var b = new BitmapImage();
        b.BeginInit();
        b.UriSource = new Uri(url);
        b.DecodePixelWidth = 336;
        b.CacheOption = BitmapCacheOption.OnLoad;
        b.EndInit();
        return b;
    }
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public partial class MainWindow : Window
{
    readonly LibVLC _vlc;
    readonly MediaPlayer _mp;
    readonly ObservableCollection<VideoItem> _results = new();
    readonly ObservableCollection<DownloadItem> _downloads = new();
    readonly DispatcherTimer _timer;
    IAsyncEnumerator<VideoSearchResult>? _search;
    bool _loadingMore, _dragging, _fullscreen;
    string? _currentId, _currentTitle;
    StreamManifest? _manifest;
    YoutubeExplode.Videos.Video? _info;
    string? _keyV, _keyA;          // flux du lecteur dans le relais
    bool _wasCasting;
    WindowState _stateBeforeFull;

    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
    const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x1, ES_DISPLAY_REQUIRED = 0x2;

    public MainWindow(string? startUrl = null)
    {
        InitializeComponent();
        _vlc = new LibVLC("--no-video-title-show", "--network-caching=2500");
        _mp = new MediaPlayer(_vlc) { EnableHardwareDecoding = true };
        Video.Loaded += (_, _) => Video.MediaPlayer = _mp;

        Results.ItemsSource = _results;
        DownloadsList.ItemsSource = _downloads;

        _mp.Playing += (_, _) => Dispatcher.BeginInvoke(() => SetPlaying(true));
        _mp.Paused += (_, _) => Dispatcher.BeginInvoke(() => SetPlaying(false));
        _mp.Stopped += (_, _) => Dispatcher.BeginInvoke(() => SetPlaying(false));
        _mp.EndReached += (_, _) => Dispatcher.BeginInvoke(() => SetPlaying(false));
        _mp.EncounteredError += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            SetPlaying(false);
            ShowMessage("La lecture a échoué.\n\nSi cela arrive pour toutes les vidéos, cliquez sur « Mise à jour ».");
        });

        CastSession.Changed += () => Dispatcher.BeginInvoke(UpdateCastUi);
        UpdateVpnLabel();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => UpdateTime();
        _timer.Start();

        Loaded += async (_, _) =>
        {
            SearchBox.Focus();
            if (!string.IsNullOrWhiteSpace(startUrl)) { SearchBox.Text = startUrl; await GoAsync(); }
            await Updater.AutoCheckAsync(this);
        };
    }

    // ---------- Recherche ----------

    async void Search_Click(object s, RoutedEventArgs e) => await GoAsync();

    async void SearchBox_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; await GoAsync(); }
    }

    void SearchBox_TextChanged(object s, TextChangedEventArgs e) =>
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    async Task GoAsync()
    {
        var q = SearchBox.Text.Trim();
        if (q.Length == 0) return;
        // Lien YouTube collé : lecture directe
        if (VideoId.TryParse(q) is { } id && (q.Contains("youtu") || q.Length == 11))
        {
            await PlayAsync(id.Value, null);
            return;
        }
        _results.Clear();
        ResultsEmpty.Text = "Recherche…";
        ResultsEmpty.Visibility = Visibility.Visible;
        ResultsHeader.Text = "Résultats pour « " + q + " »";
        try
        {
            if (_search != null) await _search.DisposeAsync();
            _search = Yt.Client.Search.GetVideosAsync(q).GetAsyncEnumerator();
            foreach (var v in await Yt.TakeAsync(_search, 20)) _results.Add(v);
            ResultsEmpty.Visibility = _results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ResultsEmpty.Text = "Aucun résultat.";
            if (_results.Count > 0) Results.ScrollIntoView(_results[0]);
        }
        catch (Exception ex)
        {
            ResultsEmpty.Text = "La recherche a échoué :\n" + ex.Message +
                                "\n\nVérifiez la connexion Internet. Si cela continue, cliquez sur « Mise à jour ».";
        }
    }

    async void Results_ScrollChanged(object s, ScrollChangedEventArgs e)
    {
        // Charger la suite quand on arrive en bas de la liste
        if (_search == null || _loadingMore || e.ExtentHeight == 0) return;
        if (e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - 300) return;
        _loadingMore = true;
        try { foreach (var v in await Yt.TakeAsync(_search, 20)) _results.Add(v); }
        catch { }
        finally { _loadingMore = false; }
    }

    async void Results_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (Results.SelectedItem is VideoItem v && v.Id != _currentId) await PlayAsync(v.Id, v.Title);
    }

    // ---------- Lecture ----------

    async Task PlayAsync(string id, string? title)
    {
        _currentId = id;
        _manifest = null;
        _info = null;
        DownloadButton.IsEnabled = false;
        CastButton.IsEnabled = false;
        CopyButton.IsEnabled = true;
        TitleText.Text = title ?? "";
        SubText.Text = "";
        ShowMessage("Chargement…");
        await Task.Run(() => _mp.Stop());
        try
        {
            var videoTask = Yt.Client.Videos.GetAsync(id).AsTask();
            var manifest = await Yt.Client.Videos.Streams.GetManifestAsync(id);
            if (id != _currentId) return;
            _manifest = manifest;
            DownloadButton.IsEnabled = true;
            CastButton.IsEnabled = true;

            if (CastSession.Active && CastSession.Device is { } dev)
            {
                // Diffusion en cours : la nouvelle vidéo part sur le même appareil
                _info = await videoTask;
                if (id != _currentId) return;
                ShowInfo(_info);
                await CastToAsync(dev);
                return;
            }

            var (v, a) = Yt.PickPlayback(manifest);
            Relay.Remove(_keyV); Relay.Remove(_keyA);
            _keyV = Relay.Put("pv", new Relay.Src(v.Url, v.Size.Bytes, v.Container.Name == "webm" ? "video/webm" : "video/mp4"));
            _keyA = a == null ? null : Relay.Put("pa", new Relay.Src(a.Url, a.Size.Bytes, a.Container.Name == "webm" ? "audio/webm" : "audio/mp4"));
            var media = new Media(_vlc, new Uri($"http://127.0.0.1:{Relay.LocalPort}/s/{_keyV}"));
            if (_keyA != null) media.AddSlave(MediaSlaveType.Audio, 4, $"http://127.0.0.1:{Relay.LocalPort}/s/{_keyA}");
            _mp.Play(media);
            media.Dispose();

            var info = await videoTask;
            if (id != _currentId) return;
            _info = info;
            ShowInfo(info);
        }
        catch (Exception ex)
        {
            if (id != _currentId) return;
            ShowMessage("Impossible de charger la vidéo\n" + ex.Message +
                        "\n\nSi cela arrive pour toutes les vidéos, cliquez sur « Mise à jour »." +
                        (Vpn.Active ? "\nLe VPN est actif : YouTube bloque parfois les adresses des VPN, essayez sans." : ""));
        }
    }

    void ShowInfo(YoutubeExplode.Videos.Video info)
    {
        {
            _currentTitle = info.Title;
            TitleText.Text = info.Title;
            Title = info.Title + " — RV Tube";
            SubText.Text = $"{info.Author.ChannelTitle}  ·  {info.Engagement.ViewCount:N0} vues  ·  {info.UploadDate:d MMMM yyyy}";
        }
    }

    void ShowMessage(string? text)
    {
        OverlayText.Text = text ?? "";
        OverlayText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    void SetPlaying(bool playing)
    {
        PlayButton.Content = playing ? "" : "";
        if (playing) ShowMessage(null);
        // Empêcher la mise en veille de l'écran pendant la lecture
        SetThreadExecutionState(playing ? ES_CONTINUOUS | ES_DISPLAY_REQUIRED | ES_SYSTEM_REQUIRED : ES_CONTINUOUS);
    }

    void UpdateTime()
    {
        if (CastSession.Active)
        {
            var dur = CastSession.Duration;
            PlayButton.Content = CastSession.PlayerState == "PLAYING" ? "" : "";
            if (dur <= 0) return;
            if (!_dragging) PosSlider.Value = Math.Clamp(CastSession.Position / dur, 0, 1);
            var at = _dragging ? PosSlider.Value * dur : CastSession.Position;
            TimeText.Text = Yt.FormatTime(TimeSpan.FromSeconds(Math.Max(0, at))) + " / " + Yt.FormatTime(TimeSpan.FromSeconds(dur));
            if (++_castTicks % 12 == 0) _ = CastSession.RefreshAsync();
            return;
        }
        var len = _mp.Length;
        if (len <= 0) return;
        var t = Math.Max(0, _mp.Time);
        if (!_dragging) PosSlider.Value = (double)t / len;
        var shown = _dragging ? (long)(PosSlider.Value * len) : t;
        TimeText.Text = Yt.FormatTime(TimeSpan.FromMilliseconds(shown)) + " / " + Yt.FormatTime(TimeSpan.FromMilliseconds(len));
    }

    void PlayPause_Click(object s, RoutedEventArgs e) => TogglePlay();

    void TogglePlay()
    {
        if (CastSession.Active)
        {
            _ = CastSession.PlayerState == "PLAYING" ? CastSession.PauseAsync() : CastSession.PlayAsync();
            return;
        }
        if (_mp.Media == null) return;
        if (_mp.State == VLCState.Ended)
        {
            _mp.Stop();
            _mp.Play();
        }
        else if (_mp.IsPlaying) _mp.Pause();
        else _mp.Play();
    }

    void Seek(long deltaMs)
    {
        if (CastSession.Active) { _ = CastSession.SeekAsync(CastSession.Position + deltaMs / 1000.0); return; }
        if (_mp.Length <= 0) return;
        _mp.Time = Math.Clamp(_mp.Time + deltaMs, 0, _mp.Length - 500);
    }

    void Pos_MouseDown(object s, MouseButtonEventArgs e) => _dragging = true;

    void Pos_MouseUp(object s, MouseButtonEventArgs e)
    {
        // Laisser le curseur se placer, puis aller à cet endroit
        Dispatcher.BeginInvoke(() =>
        {
            if (CastSession.Active) { if (CastSession.Duration > 0) _ = CastSession.SeekAsync(PosSlider.Value * CastSession.Duration); }
            else if (_mp.Length > 0) _mp.Position = (float)PosSlider.Value;
            _dragging = false;
        }, DispatcherPriority.Input);
    }

    void Volume_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (CastSession.Active) { _ = CastSession.SetVolumeAsync(e.NewValue / 100); return; }
        if (_mp != null) _mp.Volume = (int)e.NewValue;
    }

    // ---------- VPN ----------

    void Vpn_Click(object s, RoutedEventArgs e)
    {
        if (Vpn.ShowDialog(this)) UpdateVpnLabel();
    }

    void UpdateVpnLabel()
    {
        VpnLabel.Text = Vpn.Active ? "VPN actif" : "VPN";
        VpnIcon.Foreground = Vpn.Active ? (System.Windows.Media.Brush)FindResource("Accent") : (System.Windows.Media.Brush)FindResource("Ink");
        VpnLabel.FontWeight = Vpn.Active ? FontWeights.Bold : FontWeights.SemiBold;
    }

    // ---------- Diffusion sur Chromecast ----------

    int _castTicks;

    async void Cast_Click(object s, RoutedEventArgs e)
    {
        if (CastSession.Active) { await CastSession.StopAsync(); return; }
        var dev = await PickDeviceAsync();
        if (dev != null) await CastToAsync(dev);
    }

    /// <summary>Fenêtre de choix de l'appareil (recherche sur le réseau local).</summary>
    async Task<CastDevice?> PickDeviceAsync()
    {
        var list = new ListBox { Height = 220, FontSize = 15, Margin = new Thickness(0, 8, 0, 12) };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14, Foreground = (System.Windows.Media.Brush)FindResource("Muted") };
        var rescan = new Button { Content = "Rechercher à nouveau", Style = (Style)FindResource("Ghost"), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Annuler", Style = (Style)FindResource("Ghost"), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var ok = new Button { Content = "Caster", Style = (Style)FindResource("Btn"), IsDefault = true, IsEnabled = false };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(rescan); buttons.Children.Add(cancel); buttons.Children.Add(ok);
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(status); panel.Children.Add(list); panel.Children.Add(buttons);
        var w = new Window
        {
            Title = "Caster sur… — RV Tube", Owner = this, Width = 520, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = System.Windows.Media.Brushes.White, Content = panel, FontFamily = FontFamily,
        };
        CastDevice? chosen = null;
        list.SelectionChanged += (_, _) => ok.IsEnabled = list.SelectedItem != null;
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem is CastDevice d) { chosen = d; w.DialogResult = true; } };
        ok.Click += (_, _) => { chosen = list.SelectedItem as CastDevice; w.DialogResult = true; };
        async Task Scan()
        {
            rescan.IsEnabled = false;
            status.Text = "Recherche des Chromecast sur le réseau…";
            var found = await CastDiscovery.ScanAsync(TimeSpan.FromSeconds(4));
            list.ItemsSource = found;
            if (found.Count > 0) { list.SelectedIndex = 0; status.Text = "Choisissez l'appareil :"; }
            else status.Text = "Aucun Chromecast trouvé.\nLe PC doit être sur le même réseau que le Chromecast. " +
                               "Si PIA est allumé sur ce PC, activez « Autoriser l'accès au réseau local » (Allow LAN) dans ses réglages.";
            rescan.IsEnabled = true;
        }
        rescan.Click += async (_, _) => await Scan();
        w.Loaded += async (_, _) => await Scan();
        return w.ShowDialog() == true ? chosen : null;
    }

    async Task CastToAsync(CastDevice dev)
    {
        var id = _currentId;
        if (id == null) return;
        CastButton.IsEnabled = false;
        ShowMessage($"Connexion à « {dev.Name} »…");
        try
        {
            await Task.Run(() => _mp.Stop());
            _manifest ??= await Yt.Client.Videos.Streams.GetManifestAsync(id);
            _info ??= await Yt.Client.Videos.GetAsync(id);
            var info = _info;
            var manifest = _manifest;
            var thumb = info.Thumbnails.OrderByDescending(t => t.Resolution.Width).FirstOrDefault()?.Url;
            await CastSession.StartAsync(dev, ip => CastSession.BuildMediaAsync(manifest, info.Title, info.Author.ChannelTitle,
                thumb, info.Duration ?? TimeSpan.Zero, ip, dev.Video));
            _wasCasting = true;
            ShowMessage($"Diffusion sur « {dev.Name} »\n\n{info.Title}\n\nLes commandes ci-dessous pilotent l'appareil.");
        }
        catch (Exception ex)
        {
            ShowMessage(null);
            MessageBox.Show(this, ex.Message + "\n\nVérifiez que l'appareil est allumé et sur le même réseau que ce PC.\n" +
                "Si Windows a demandé d'autoriser RV Tube sur le réseau, il faut accepter (réseaux privés).\n" +
                "Si PIA est allumé sur ce PC, activez « Allow LAN » dans ses réglages.",
                "Diffusion impossible", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            CastButton.IsEnabled = true;
            UpdateCastUi();
        }
    }

    void UpdateCastUi()
    {
        CastLabel.Text = CastSession.Active ? "Arrêter la diffusion" : "Caster";
        if (!CastSession.Active && _wasCasting)
        {
            _wasCasting = false;
            PlayButton.Content = "";
            ShowMessage("Diffusion terminée.\n\nCliquez sur une vidéo pour la regarder ici, ou sur « Caster ».");
        }
    }

    void Overlay_MouseLeftButtonDown(object s, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) SetFullscreen(!_fullscreen);
        else TogglePlay();
    }

    void Fullscreen_Click(object s, RoutedEventArgs e) => SetFullscreen(!_fullscreen);

    void SetFullscreen(bool on)
    {
        if (on == _fullscreen) return;
        _fullscreen = on;
        var vis = on ? Visibility.Collapsed : Visibility.Visible;
        TopBar.Visibility = vis;
        InfoPanel.Visibility = vis;
        ResultsPanel.Visibility = vis;
        DownloadsPanel.Visibility = on || _downloads.Count == 0 || !_downloadsShown ? Visibility.Collapsed : Visibility.Visible;
        ResultsColumn.Width = on ? new GridLength(0) : new GridLength(440);
        PlayerArea.Margin = on ? new Thickness(0) : new Thickness(18, 16, 10, 16);
        FullButton.Content = on ? "" : "";
        if (on)
        {
            _stateBeforeFull = WindowState;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Normal; // nécessaire pour couvrir la barre des tâches
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = _stateBeforeFull;
        }
    }

    void Window_PreviewKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _fullscreen) { SetFullscreen(false); e.Handled = true; return; }
        if (SearchBox.IsKeyboardFocused) return;
        var inList = Results.IsKeyboardFocusWithin;
        switch (e.Key)
        {
            case Key.Space: TogglePlay(); e.Handled = true; break;
            case Key.F or Key.F11: SetFullscreen(!_fullscreen); e.Handled = true; break;
            case Key.Left when !inList: Seek(-10_000); e.Handled = true; break;
            case Key.Right when !inList: Seek(10_000); e.Handled = true; break;
            case Key.Up when !inList: VolumeSlider.Value = Math.Min(100, VolumeSlider.Value + 10); e.Handled = true; break;
            case Key.Down when !inList: VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - 10); e.Handled = true; break;
        }
    }

    // ---------- Téléchargement ----------

    bool _downloadsShown;

    async void Download_Click(object s, RoutedEventArgs e)
    {
        var id = _currentId;
        if (id == null) return;
        try { _manifest ??= await Yt.Client.Videos.Streams.GetManifestAsync(id); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Téléchargement"); return; }
        var choices = Yt.Choices(_manifest);
        if (choices.Count == 0) { MessageBox.Show(this, "Aucun format téléchargeable.", "Téléchargement"); return; }

        var menu = new ContextMenu { PlacementTarget = DownloadButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var c in choices)
        {
            var mi = new MenuItem { Header = c.Label, FontSize = 14, Padding = new Thickness(6, 6, 6, 6) };
            mi.Click += (_, _) => StartDownload(c);
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    void StartDownload(DownloadChoice c)
    {
        var title = _currentTitle ?? TitleText.Text;
        if (string.IsNullOrWhiteSpace(title)) title = _currentId ?? "video";
        var item = new DownloadItem { Title = title + (c.Kind == "video" ? "" : $" ({c.Kind.ToUpperInvariant()})") };
        _downloads.Insert(0, item);
        _downloadsShown = true;
        if (!_fullscreen) DownloadsPanel.Visibility = Visibility.Visible;
        UpdateDownloadsLabel();
        item.PropertyChanged += (_, a) => { if (a.PropertyName == nameof(DownloadItem.Done)) UpdateDownloadsLabel(); };
        _ = Yt.DownloadAsync(item, c);
    }

    void UpdateDownloadsLabel()
    {
        var running = _downloads.Count(d => d.Running);
        DownloadsLabel.Text = running > 0 ? $"Téléchargements ({running})" : "Téléchargements";
    }

    void DownloadsButton_Click(object s, RoutedEventArgs e)
    {
        _downloadsShown = DownloadsPanel.Visibility != Visibility.Visible;
        DownloadsPanel.Visibility = _downloadsShown ? Visibility.Visible : Visibility.Collapsed;
        if (_downloadsShown && _downloads.Count == 0)
            MessageBox.Show(this, "Aucun téléchargement pour l'instant.\nLancez une vidéo puis cliquez sur « Télécharger ».",
                "Téléchargements", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    void CancelDownload_Click(object s, RoutedEventArgs e)
    {
        if ((s as FrameworkElement)?.Tag is DownloadItem d) d.Cts.Cancel();
    }

    void OpenDownload_Click(object s, RoutedEventArgs e)
    {
        if ((s as FrameworkElement)?.Tag is DownloadItem { FilePath: { } p } && System.IO.File.Exists(p))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{p}\""));
        else OpenFolder_Click(s, e);
    }

    void OpenFolder_Click(object s, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Yt.DownloadFolder}\""));

    void CopyLink_Click(object s, RoutedEventArgs e)
    {
        if (_currentId == null) return;
        Clipboard.SetText("https://www.youtube.com/watch?v=" + _currentId);
        CopyButton.ToolTip = "Lien copié";
    }

    async void UpdateButton_Click(object s, RoutedEventArgs e)
    {
        UpdateButton.IsEnabled = false;
        try { await Updater.CheckAsync(this, manual: true); }
        finally { UpdateButton.IsEnabled = true; }
    }

    void Window_Closing(object? s, System.ComponentModel.CancelEventArgs e)
    {
        if (_downloads.Any(d => d.Running) &&
            MessageBox.Show(this, "Des téléchargements sont en cours. Quitter quand même ?", "RV Tube",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        foreach (var d in _downloads) d.Cts.Cancel();
        if (CastSession.Active) Task.Run(CastSession.StopAsync).Wait(1500);
        SetThreadExecutionState(ES_CONTINUOUS);
        var mp = _mp;
        Task.Run(() => { mp.Stop(); }).Wait(2000);
    }
}

