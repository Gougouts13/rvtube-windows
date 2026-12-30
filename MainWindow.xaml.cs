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
    readonly ObservableCollection<VideoItem> _searchItems = new();
    readonly ObservableCollection<DownloadItem> _downloads = new();
    readonly DispatcherTimer _timer;
    bool _loadingMore, _dragging, _fullscreen;

    // Liste affichée à droite
    ObservableCollection<VideoItem> _shown;
    string _view = "search";             // search | yt | mine-index | mine
    string _shownName = "";
    Func<int, Task<List<VideoItem>>>? _more, _searchMore;
    string _searchHeader = "";
    string? _lastQuery;
    Playlist? _openMine;
    bool _suppressSel, _tabSwitching;

    // File de lecture (playlist en cours)
    ObservableCollection<VideoItem>? _queue;
    Func<int, Task<List<VideoItem>>>? _queueMore;
    string _queueName = "";
    VideoItem? _qItem;
    readonly HashSet<string> _played = new();
    readonly Stack<VideoItem> _history = new();
    bool _shuffle, _advancing;
    int _repeat;                         // 0 non, 1 toute la playlist, 2 une vidéo
    object? _castDoneFor;
    readonly Random _rnd = new();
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
        _vlc = new LibVLC("--no-video-title-show", "--network-caching=2500", "--subsdec-encoding=UTF-8");
        _mp = new MediaPlayer(_vlc) { EnableHardwareDecoding = true };
        Video.Loaded += (_, _) => Video.MediaPlayer = _mp;

        _shown = _searchItems;
        Results.ItemsSource = _searchItems;
        DownloadsList.ItemsSource = _downloads;
        Playlists.Load();
        InitSubtitles();

        _mp.Playing += (_, _) => Dispatcher.BeginInvoke(() => SetPlaying(true));
        _mp.Paused += (_, _) => Dispatcher.BeginInvoke(() => SetPlaying(false));
        _mp.Stopped += (_, _) => Dispatcher.BeginInvoke(() => SetPlaying(false));
        _mp.EndReached += (_, _) => Dispatcher.BeginInvoke(async () =>
        {
            SetPlaying(false);
            if (_queue != null) await NextAsync(auto: true);   // playlist : vidéo suivante
        });
        _mp.EncounteredError += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            SetPlaying(false);
            ShowMessage("La lecture a échoué.\n\nSi cela arrive pour toutes les vidéos, cliquez sur « Mise à jour ».");
        });

        CastSession.Changed += () => Dispatcher.BeginInvoke(UpdateCastUi);
        UpdateVpnLabel();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => UpdateTime();
        if (Pia.Installed)
        {
            var piaTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            piaTimer.Tick += (_, _) => _ = PollPiaAsync();
            piaTimer.Start();
            _ = PollPiaAsync();
        }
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
        // Lien de partage (plusieurs vidéos) ou liste de liens collée
        var ids = Playlists.ExtractIds(q);
        if (ids.Count > 1 || q.Contains("video_ids="))
        {
            await OpenSharedAsync(ids);
            return;
        }
        // Lien de playlist YouTube collé : ouvrir la playlist et la lire
        if (q.Contains("list=") && YoutubeExplode.Playlists.PlaylistId.TryParse(q) is { } pl)
        {
            var start = q.Contains("v=") || q.Contains("youtu.be/") ? VideoId.TryParse(q)?.Value : null;
            SelectTab(search: true);
            await OpenYtPlaylistAsync(pl.Value, autoplay: true, startId: start);
            return;
        }
        // Lien de vidéo collé : lecture directe
        if (VideoId.TryParse(q) is { } id && (q.Contains("youtu") || q.Length == 11))
        {
            ClearQueue();
            await PlayAsync(id.Value, null);
            return;
        }
        await SearchAsync(q);
    }

    async Task SearchAsync(string q)
    {
        _lastQuery = q;
        SelectTab(search: true);
        var lists = KindLists.IsChecked == true;
        _searchItems.Clear();
        _searchHeader = (lists ? "Playlists pour « " : "Résultats pour « ") + q + " »";
        _searchMore = lists
            ? Yt.Pager(Yt.Client.Search.GetPlaylistsAsync(q), p => Yt.Item(p))
            : Yt.Pager(Yt.Client.Search.GetVideosAsync(q), v => Yt.Item(v));
        ShowSearch();
        ResultsEmpty.Text = "Recherche…";
        ResultsEmpty.Visibility = Visibility.Visible;
        var more = _searchMore;
        try
        {
            var first = await more(20);
            if (more != _searchMore) return;
            foreach (var v in first) _searchItems.Add(v);
            MarkPlaying();
            ResultsEmpty.Text = "Aucun résultat.";
            ResultsEmpty.Visibility = _searchItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_searchItems.Count > 0 && _view == "search") Results.ScrollIntoView(_searchItems[0]);
        }
        catch (Exception ex)
        {
            ResultsEmpty.Text = "La recherche a échoué :\n" + ex.Message +
                                "\n\nVérifiez la connexion Internet. Si cela continue, cliquez sur « Mise à jour ».";
        }
    }

    async void Kind_Checked(object s, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (_lastQuery != null) await SearchAsync(_lastQuery);
    }

    void Tab_Checked(object s, RoutedEventArgs e)
    {
        if (!IsLoaded || _tabSwitching) return;
        if (TabMine.IsChecked == true) ShowMineIndex();
        else ShowSearch();
    }

    void SelectTab(bool search)
    {
        _tabSwitching = true;
        (search ? TabSearch : TabMine).IsChecked = true;
        _tabSwitching = false;
        KindPanel.Visibility = search ? Visibility.Visible : Visibility.Collapsed;
    }

    async void Results_ScrollChanged(object s, ScrollChangedEventArgs e)
    {
        // Charger la suite quand on arrive en bas de la liste
        if (_more == null || _loadingMore || e.ExtentHeight == 0) return;
        if (e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - 300) return;
        _loadingMore = true;
        var list = _shown;
        try { foreach (var v in await _more(30)) list.Add(v); MarkPlaying(); UpdateQueueUi(); }
        catch { }
        finally { _loadingMore = false; }
    }

    async void Results_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (_suppressSel || Results.SelectedItem is not VideoItem v) return;
        switch (v.Kind)
        {
            case "yt":
                await OpenYtPlaylistAsync(v.Id, autoplay: false, startId: null);
                break;
            case "mine":
                OpenMine((Playlist)v.Tag!);
                break;
            default:
                if (_view is "yt" or "mine") await StartQueueAsync(_shown, v, _view == "yt" ? _more : null, _shownName);
                else if (v.Id != _currentId) { ClearQueue(); await PlayAsync(v.Id, v.Title); }
                break;
        }
    }

    // ---------- Lecture ----------

    async Task PlayAsync(string id, string? title, bool retry = true)
    {
        _currentId = id;
        _manifest = null;
        _info = null;
        ResetSubtitles();
        MarkPlaying();
        DownloadButton.IsEnabled = false;
        CastButton.IsEnabled = false;
        CopyButton.IsEnabled = true;
        AddButton.IsEnabled = true;
        TitleText.Text = title ?? "";
        SubText.Text = "";
        TimeText.Text = "0:00 / 0:00";
        PosSlider.Value = 0;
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
            _ = LoadSubtitlesAsync(id);

            var info = await videoTask;
            if (id != _currentId) return;
            _info = info;
            ShowInfo(info);
        }
        catch (Exception ex) when (retry && id == _currentId && ex.Message.Contains("403"))
        {
            // YouTube a refusé : on repart d'une connexion neuve (nouveaux cookies) et on réessaie une fois
            Vpn.Init();
            await PlayAsync(id, title, retry: false);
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
        if (Pia.Installed) Pia.ShowDialog(this, () => _ = PollPiaAsync());
        else if (Vpn.ShowDialog(this)) UpdateVpnLabel();
    }

    string _piaState = "", _piaRegion = "";
    bool _piaPolling;

    /// <summary>Lit l'état de PIA (toutes les 8 s) ; si la connexion change, repartir d'un client neuf.</summary>
    async Task PollPiaAsync()
    {
        if (!Pia.Installed || _piaPolling) return;
        _piaPolling = true;
        try
        {
            var st = await Pia.StateAsync();
            var reg = st == "Connected" ? await Pia.RegionAsync() : "";
            var changed = (st, reg) != (_piaState, _piaRegion);
            var first = _piaState.Length == 0;
            _piaState = st; _piaRegion = reg;
            if (changed && !first && st is "Connected" or "Disconnected") Vpn.Init();
            UpdateVpnLabel();
        }
        catch { }
        finally { _piaPolling = false; }
    }

    void UpdateVpnLabel()
    {
        var pia = _piaState == "Connected";
        var on = pia || Vpn.Active;
        VpnLabel.Text = pia ? "VPN : " + Pia.CountryOf(_piaRegion) : Vpn.Active ? "VPN actif" : "VPN";
        VpnIcon.Foreground = on ? (System.Windows.Media.Brush)FindResource("Accent") : (System.Windows.Media.Brush)FindResource("Ink");
        VpnLabel.FontWeight = on ? FontWeights.Bold : FontWeights.SemiBold;
        VpnButton.ToolTip = pia ? $"VPN PIA activé : {Pia.LabelOf(_piaRegion)}. Cliquer pour changer de pays ou le couper."
                                : "VPN : activer PIA et choisir le pays";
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
        // Fin d'une vidéo sur l'appareil : suivante de la playlist (une seule fois par vidéo)
        if (CastSession.Active && CastSession.PlayerState == "IDLE" && CastSession.IdleReason == "FINISHED"
            && _queue != null && !_advancing && CastSession.Media is { } m && !ReferenceEquals(m, _castDoneFor))
        {
            _castDoneFor = m;
            _ = NextAsync(auto: true);
        }
        if (!CastSession.Active && _wasCasting)
        {
            _wasCasting = false;
            PlayButton.Content = "";
            ShowMessage("Diffusion terminée.\n\nCliquez sur une vidéo pour la regarder ici, ou sur « Caster ».");
        }
    }

    void Overlay_MouseLeftButtonDown(object s, MouseButtonEventArgs e)
    {
        if (_floating) _float?.Activate();   // garder les raccourcis clavier
        if (e.ClickCount == 2) SetFullscreen(!_fullscreen);
        else TogglePlay();
    }

    void Fullscreen_Click(object s, RoutedEventArgs e) => SetFullscreen(!_fullscreen);

    void SetFullscreen(bool on)
    {
        if (_floating) { SetFloatFull(!_floatFull); return; }   // la vidéo est dans la fenêtre flottante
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
            case Key.N when _queue != null: _ = NextAsync(auto: false); e.Handled = true; break;
            case Key.P when _queue != null: _ = PrevAsync(); e.Handled = true; break;
            case Key.C: ToggleSubtitles(); e.Handled = true; break;
            case Key.D: _ = SetFloatingAsync(!_floating); e.Handled = true; break;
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
        DownloadsTitle.Text = running > 0 ? $"Téléchargements  ·  {running} en cours ou en attente" : "Téléchargements";
        CancelAllButton.Visibility = running > 1 ? Visibility.Visible : Visibility.Collapsed;
        ClearDownloadsButton.Visibility = _downloads.Any(d => d.Done) ? Visibility.Visible : Visibility.Collapsed;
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

