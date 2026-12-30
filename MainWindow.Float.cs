using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RVTube;

/// <summary>Fenêtre flottante : la vidéo se détache de RV Tube et peut rester toujours au-dessus des autres fenêtres.</summary>
public partial class MainWindow
{
    /// <summary>Place, taille et épingle de la fenêtre flottante, gardées d'une fois sur l'autre.</summary>
    sealed class FloatSettings
    {
        public double Left { get; set; } = double.NaN;
        public double Top { get; set; } = double.NaN;
        public double Width { get; set; } = 560;
        public double Height { get; set; } = 400;
        public bool OnTop { get; set; } = true;
    }

    static string FloatPath => Path.Combine(App.Dir, "RVTube.fenetre.json");
    static readonly JsonSerializerOptions FloatJson = new()
    {
        WriteIndented = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    Window? _float;
    Border? _floatVideo;
    Button? _pinButton, _floatFullButton;
    FloatSettings _floatSet = new();
    bool _floating, _floatMoving, _floatFull, _exiting;
    Rect _floatBounds;

    async void Float_Click(object s, RoutedEventArgs e) => await SetFloatingAsync(!_floating);

    /// <summary>Détache la vidéo dans sa fenêtre, ou la remet dans RV Tube. La lecture continue pendant le passage.</summary>
    async Task SetFloatingAsync(bool on)
    {
        if (_floatMoving || on == _floating) return;
        _floatMoving = true;
        try
        {
            if (on)
            {
                if (_fullscreen) SetFullscreen(false);
                _float ??= CreateFloat();
                _floating = true;
                VideoHost.Child = null;
                // Le lecteur doit avoir fini de quitter une fenêtre avant d'entrer dans l'autre
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                VideoHost.Child = FloatPlaceholder();
                _float.Show();
                _floatVideo!.Child = Video;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                ApplyOnTop();
                _float.Activate();
            }
            else
            {
                SetFloatFull(false);
                SaveFloat();
                _floatVideo!.Child = null;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                if (_exiting) return;
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                VideoHost.Child = Video;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                if (GetWindow(Overlay) is { } overlay && overlay != this) overlay.Topmost = false;
                _float!.Hide();   // cachée et non fermée : elle resservira
                _floating = false;
                Activate();
            }
            FloatButton.Foreground = on ? (Brush)FindResource("Accent") : Brushes.White;
            FloatButton.ToolTip = on ? "Remettre la vidéo dans RV Tube (D)" : "Fenêtre flottante (D)";
        }
        finally { _floatMoving = false; }
    }

    /// <summary>Ce qui s'affiche dans RV Tube à la place de la vidéo détachée.</summary>
    UIElement FloatPlaceholder()
    {
        var back = new Button
        {
            Content = "Remettre la vidéo ici", Style = (Style)FindResource("Btn"),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 0),
        };
        back.Click += Float_Click;
        return new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = "La vidéo est dans la fenêtre flottante.", Foreground = Brushes.White, FontSize = 18,
                    TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
                },
                back,
            },
        };
    }

    Window CreateFloat()
    {
        LoadFloat();

        Button Btn(string icon, string tip, RoutedEventHandler click, Dock dock)
        {
            var b = new Button { Content = icon, ToolTip = tip, Style = (Style)FindResource("PlayerBtn"), FontSize = 15, Padding = new Thickness(8, 6, 8, 6) };
            b.Click += click;
            DockPanel.SetDock(b, dock);
            return b;
        }

        // Les commandes reprennent celles de la fenêtre principale
        var prev = Btn("\uE892", "Vidéo précédente (P)", Prev_Click, Dock.Left);
        prev.SetBinding(VisibilityProperty, new Binding("Visibility") { Source = PrevButton });
        var play = Btn("\uE768", "Lecture / pause (Espace)", PlayPause_Click, Dock.Left);
        play.SetBinding(ContentControl.ContentProperty, new Binding("Content") { Source = PlayButton });
        var next = Btn("\uE893", "Vidéo suivante (N)", Next_Click, Dock.Left);
        next.SetBinding(VisibilityProperty, new Binding("Visibility") { Source = NextButton });

        var cc = Btn("\uE7F0", "Sous-titres (C)", Subs_Click, Dock.Right);
        cc.SetBinding(ForegroundProperty, new Binding("Foreground") { Source = SubButton });
        var dock = Btn("\uE73F", "Remettre la vidéo dans RV Tube (D)", Float_Click, Dock.Right);
        _floatFullButton = Btn("\uE740", "Plein écran (F, Échap pour sortir)", (_, _) => SetFloatFull(!_floatFull), Dock.Right);
        _pinButton = Btn("\uE718", "", (_, _) => ToggleOnTop(), Dock.Right);

        var time = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xDD, 0xD7)), FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 8, 0),
        };
        time.SetBinding(TextBlock.TextProperty, new Binding("Text") { Source = TimeText });
        DockPanel.SetDock(time, Dock.Left);

        var volume = new Slider
        {
            Width = 64, Maximum = 100, Focusable = false, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 4, 0), ToolTip = "Volume (flèches haut/bas)",
        };
        volume.SetBinding(RangeBase.ValueProperty, new Binding("Value") { Source = VolumeSlider, Mode = BindingMode.TwoWay });
        DockPanel.SetDock(volume, Dock.Right);

        var pos = new Slider
        {
            Maximum = 1, Focusable = false, IsMoveToPointEnabled = true, VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Avancer / reculer (flèches gauche/droite : 10 s)",
        };
        pos.SetBinding(RangeBase.ValueProperty, new Binding("Value") { Source = PosSlider, Mode = BindingMode.TwoWay });
        pos.PreviewMouseLeftButtonDown += Pos_MouseDown;
        pos.PreviewMouseLeftButtonUp += Pos_MouseUp;

        var bar = new DockPanel { Children = { prev, play, next, time, dock, _floatFullButton, cc, _pinButton, volume, pos } };
        var controls = new Border { Background = new SolidColorBrush(Color.FromRgb(0x14, 0x11, 0x10)), Padding = new Thickness(6, 2, 6, 2), Child = bar };
        DockPanel.SetDock(controls, Dock.Bottom);
        _floatVideo = new Border { Background = Brushes.Black };

        var w = new Window
        {
            Width = _floatSet.Width, Height = _floatSet.Height, MinWidth = 400, MinHeight = 240,
            Background = Brushes.Black, FontFamily = FontFamily, Icon = Icon,
            Content = new DockPanel { Children = { controls, _floatVideo } },
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = _floatSet.Left, Top = _floatSet.Top,
        };
        w.SetBinding(Window.TitleProperty, new Binding("Title") { Source = this });
        w.PreviewKeyDown += (s, e) =>
        {
            if (e.Key == Key.Escape && _floatFull) { SetFloatFull(false); e.Handled = true; }
            else if (e.Key == Key.T) { ToggleOnTop(); e.Handled = true; }
            else Window_PreviewKeyDown(s, e);
        };
        w.Closing += (_, e) =>
        {
            if (_exiting) return;
            e.Cancel = true;                 // la croix remet la vidéo dans RV Tube
            _ = SetFloatingAsync(false);
        };
        // Fermer RV Tube ferme aussi la fenêtre flottante
        Closed += (_, _) =>
        {
            if (_floating) { SetFloatFull(false); SaveFloat(); }
            _exiting = true;
            w.Close();
        };
        return w;
    }

    void ToggleOnTop()
    {
        _floatSet.OnTop = !_floatSet.OnTop;
        ApplyOnTop();
        SaveFloat();
    }

    void ApplyOnTop()
    {
        var on = _floatSet.OnTop;
        _float!.Topmost = on;
        // La couche transparente posée sur la vidéo (clics, messages) est une fenêtre à part : elle doit suivre
        if (GetWindow(Overlay) is { } overlay && overlay != _float) overlay.Topmost = on;
        _pinButton!.Content = on ? "\uE77A" : "\uE718";
        _pinButton.Foreground = on ? (Brush)FindResource("Accent") : Brushes.White;
        _pinButton.ToolTip = "Toujours au-dessus : " + (on ? "oui" : "non") + " (T)";
    }

    void SetFloatFull(bool on)
    {
        if (_float == null || on == _floatFull) return;
        if (on)
        {
            _floatBounds = _float.RestoreBounds;
            _float.WindowState = WindowState.Normal;
            _float.WindowStyle = WindowStyle.None;
            _float.ResizeMode = ResizeMode.NoResize;
            _float.WindowState = WindowState.Maximized;
        }
        else
        {
            _float.WindowState = WindowState.Normal;
            _float.ResizeMode = ResizeMode.CanResize;
            _float.WindowStyle = WindowStyle.SingleBorderWindow;
            (_float.Left, _float.Top) = (_floatBounds.Left, _floatBounds.Top);
            (_float.Width, _float.Height) = (_floatBounds.Width, _floatBounds.Height);
        }
        _floatFull = on;
        _floatFullButton!.Content = on ? "\uE73F" : "\uE740";
    }

    void LoadFloat()
    {
        try
        {
            if (File.Exists(FloatPath))
                _floatSet = JsonSerializer.Deserialize<FloatSettings>(File.ReadAllText(FloatPath), FloatJson) ?? new();
        }
        catch { _floatSet = new(); }
        var s = _floatSet;
        if (!(s.Width >= 400)) s.Width = 560;
        if (!(s.Height >= 240)) s.Height = 400;
        // Première fois, ou écran débranché depuis : en bas à droite de l'écran
        double x = SystemParameters.VirtualScreenLeft, y = SystemParameters.VirtualScreenTop;
        var visible = s.Left + 80 < x + SystemParameters.VirtualScreenWidth && s.Left + s.Width - 80 > x
                      && s.Top >= y && s.Top + 40 < y + SystemParameters.VirtualScreenHeight;
        if (visible) return;
        var area = SystemParameters.WorkArea;
        s.Width = Math.Min(s.Width, area.Width);
        s.Height = Math.Min(s.Height, area.Height);
        s.Left = Math.Max(area.Left, area.Right - s.Width - 24);
        s.Top = Math.Max(area.Top, area.Bottom - s.Height - 24);
    }

    void SaveFloat()
    {
        if (_float == null) return;
        var r = _floatFull ? _floatBounds : _float.RestoreBounds;
        if (!r.IsEmpty) (_floatSet.Left, _floatSet.Top, _floatSet.Width, _floatSet.Height) = (r.Left, r.Top, r.Width, r.Height);
        try { File.WriteAllText(FloatPath, JsonSerializer.Serialize(_floatSet, FloatJson)); } catch { }
    }
}
