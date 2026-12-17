using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RVTube;

/// <summary>
/// VPN de RV Tube : tout le trafic de l'appli (recherche, lecture, téléchargements, miniatures, cast)
/// passe par un proxy SOCKS5, par exemple celui de PIA (Private Internet Access).
/// Les noms de domaine sont résolus par le proxy (pas de fuite DNS).
/// </summary>
public static class Vpn
{
    public const string DefaultHost = "proxy-nl.privateinternetaccess.com";
    public const int DefaultPort = 1080;

    public sealed class Settings
    {
        public bool On { get; set; }
        public string Host { get; set; } = DefaultHost;
        public int Port { get; set; } = DefaultPort;
        public string User { get; set; } = "";
        public string Pass { get; set; } = "";
    }

    sealed class Stored
    {
        public bool On { get; set; }
        public string Host { get; set; } = DefaultHost;
        public int Port { get; set; } = DefaultPort;
        public string User { get; set; } = "";
        public string PassProtected { get; set; } = "";   // chiffré pour l'utilisateur Windows (DPAPI)
    }

    static string FilePath => Path.Combine(App.Dir, "RVTube.vpn.json");

    public static bool Active { get; private set; }

    public static Settings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new Settings();
            var s = JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath)) ?? new Stored();
            string pass = "";
            if (s.PassProtected.Length > 0)
                pass = Encoding.UTF8.GetString(ProtectedData.Unprotect(
                    Convert.FromBase64String(s.PassProtected), null, DataProtectionScope.CurrentUser));
            return new Settings { On = s.On, Host = s.Host, Port = s.Port, User = s.User, Pass = pass };
        }
        catch { return new Settings(); }
    }

    static void Save(Settings s)
    {
        var st = new Stored
        {
            On = s.On, Host = s.Host, Port = s.Port, User = s.User,
            PassProtected = s.Pass.Length == 0 ? "" : Convert.ToBase64String(ProtectedData.Protect(
                Encoding.UTF8.GetBytes(s.Pass), null, DataProtectionScope.CurrentUser)),
        };
        File.WriteAllText(FilePath, JsonSerializer.Serialize(st, new JsonSerializerOptions { WriteIndented = true }));
    }

    public static void Init() => Apply(Load());

    static void Apply(Settings s)
    {
        Active = s.On && !string.IsNullOrWhiteSpace(s.Host);
        Yt.Rebuild(Active ? s : null);
    }

    /// <summary>Gestionnaire HTTP passant (ou non) par le proxy SOCKS5.</summary>
    public static SocketsHttpHandler Handler(Settings? s)
    {
        var h = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All,
        };
        if (s != null)
        {
            h.Proxy = new WebProxy(new Uri($"socks5://{s.Host.Trim()}:{s.Port}"))
            {
                Credentials = s.User.Length > 0 ? new NetworkCredential(s.User, s.Pass) : null,
            };
            h.UseProxy = true;
        }
        else h.UseProxy = false;
        return h;
    }

    /// <summary>Adresse internet et pays vus de l'extérieur, avec ou sans VPN.</summary>
    static async Task<string> WhoAmIAsync(Settings s)
    {
        using var http = new HttpClient(Handler(s.On ? s : null)) { Timeout = TimeSpan.FromSeconds(15) };
        var json = await http.GetStringAsync("https://ipinfo.io/json");
        using var d = JsonDocument.Parse(json);
        string Get(string k) => d.RootElement.TryGetProperty(k, out var v) ? v.GetString() ?? "" : "";
        var where = string.Join(", ", new[] { Get("city"), Get("country") }.Where(x => x.Length > 0));
        return Get("ip") + (where.Length > 0 ? $" ({where})" : "") +
               (s.On ? "" : "\n(VPN coupé : c'est l'adresse réelle de ce PC)");
    }

    static string Explain(Exception e)
    {
        var m = e.InnerException?.Message ?? e.Message;
        if (m.Contains("authentication", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("credentials", StringComparison.OrdinalIgnoreCase))
            return "identifiant ou mot de passe SOCKS refusé";
        return m;
    }

    // ----- Fenêtre de réglage -----

    public static bool ShowDialog(Window owner)
    {
        var s = Load();
        var ink = (Brush)Application.Current.Resources["Ink"];
        var muted = (Brush)Application.Current.Resources["Muted"];
        var on = new CheckBox { Content = "Passer par le VPN", IsChecked = s.On, FontSize = 16, Margin = new Thickness(0, 0, 0, 12) };
        TextBox Box(string v) => new() { Text = v, FontSize = 14, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 2, 0, 10) };
        TextBlock Label(string t) => new() { Text = t, FontSize = 13, Foreground = muted };
        var host = Box(s.Host);
        var port = Box(s.Port.ToString());
        var user = Box(s.User);
        var pass = new PasswordBox { Password = s.Pass, FontSize = 14, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 2, 0, 10) };
        var help = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = muted, Margin = new Thickness(0, 0, 0, 10),
            Text = "PIA : sur privateinternetaccess.com, connectez-vous puis « Generate SOCKS Password » " +
                   "(rubrique des identifiants du compte). L'identifiant SOCKS commence par x : ce ne sont PAS " +
                   "l'identifiant et le mot de passe habituels de PIA.",
        };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14, Foreground = ink, Margin = new Thickness(0, 0, 0, 12) };

        Settings Current() => new()
        {
            On = on.IsChecked == true, Host = host.Text.Trim(),
            Port = int.TryParse(port.Text, out var p) ? p : DefaultPort, User = user.Text.Trim(), Pass = pass.Password,
        };

        var test = new Button { Content = "Tester", Style = (Style)Application.Current.Resources["Ghost"], Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Annuler", Style = (Style)Application.Current.Resources["Ghost"], Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var save = new Button { Content = "Enregistrer", Style = (Style)Application.Current.Resources["Btn"], IsDefault = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(test); buttons.Children.Add(cancel); buttons.Children.Add(save);

        var panel = new StackPanel { Margin = new Thickness(22) };
        foreach (var el in new UIElement[]
                 {
                     on, Label("Serveur"), host, Label("Port"), port, Label("Identifiant SOCKS"), user,
                     Label("Mot de passe SOCKS"), pass, help, status, buttons,
                 })
            panel.Children.Add(el);

        var w = new Window
        {
            Title = "VPN (PIA) — RV Tube", Owner = owner, Width = 460, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brushes.White, Content = panel, FontFamily = owner.FontFamily,
        };
        test.Click += async (_, _) =>
        {
            status.Text = "Test en cours…";
            test.IsEnabled = false;
            try { status.Text = "Adresse vue par YouTube : " + await WhoAmIAsync(Current()); }
            catch (Exception ex) { status.Text = "Échec : " + Explain(ex); }
            finally { test.IsEnabled = true; }
        };
        save.Click += (_, _) =>
        {
            var c = Current();
            try { Save(c); }
            catch (Exception ex) { status.Text = "Impossible d'enregistrer : " + ex.Message; return; }
            Apply(c);
            w.DialogResult = true;
        };
        return w.ShowDialog() == true;
    }
}
