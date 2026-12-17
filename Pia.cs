using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RVTube;

/// <summary>
/// Pilotage de l'application PIA (Private Internet Access) installée sur le PC, par son outil
/// en ligne de commande piactl : activer / couper le VPN et choisir le pays.
/// Le VPN PIA s'applique à tout le PC, pas seulement à RV Tube.
/// </summary>
public static class Pia
{
    static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Private Internet Access");
    static string Ctl => Path.Combine(Folder, "piactl.exe");
    static string Client => Path.Combine(Folder, "pia-client.exe");

    public static bool Installed => File.Exists(Ctl);

    public sealed record Region(string Id, string Label, string Country)
    {
        public override string ToString() => Label;
    }

    /// <summary>Lance piactl et renvoie (code de sortie, texte affiché).</summary>
    static async Task<(int code, string output)> RunAsync(params string[] args)
    {
        var psi = new ProcessStartInfo(Ctl)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("piactl introuvable");
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(); } catch { } throw new TimeoutException("PIA ne répond pas"); }
        return (p.ExitCode, ((await outTask) + (await errTask)).Trim());
    }

    static async Task<string> GetAsync(string what)
    {
        var (code, o) = await RunAsync("get", what);
        return code == 0 ? o : "";
    }

    public static Task<string> StateAsync() => GetAsync("connectionstate");
    public static Task<string> RegionAsync() => GetAsync("region");
    public static Task<string> VpnIpAsync() => GetAsync("vpnip");

    public static async Task<List<Region>> RegionsAsync()
    {
        var o = await GetAsync("regions");
        var ids = o.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => s.Length > 0);
        var list = ids.Where(id => id != "auto").Select(MakeRegion)
            .OrderBy(r => r.Country, StringComparer.Create(new CultureInfo("fr-FR"), true))
            .ThenBy(r => r.Label, StringComparer.Create(new CultureInfo("fr-FR"), true)).ToList();
        list.Insert(0, new Region("auto", "Automatique (serveur le plus rapide)", ""));
        return list;
    }

    /// <summary>Connecte le VPN dans le pays demandé (ou change de pays s'il est déjà connecté).</summary>
    public static async Task ConnectAsync(string regionId, IProgress<string> progress)
    {
        progress.Report("Choix du pays…");
        var (code, o) = await RunAsync("set", "region", regionId);
        if (code != 0) throw new InvalidOperationException("PIA a refusé ce pays : " + o);
        progress.Report("Connexion du VPN…");
        (code, o) = await RunAsync("connect");
        if (code != 0)
        {
            // L'application PIA doit être ouverte : on la lance, puis on réessaie
            if (!File.Exists(Client)) throw new InvalidOperationException("Impossible de connecter PIA : " + o);
            progress.Report("Ouverture de l'application PIA…");
            Process.Start(new ProcessStartInfo(Client) { UseShellExecute = true });
            for (int i = 0; i < 15 && code != 0; i++)
            {
                await Task.Delay(2000);
                (code, o) = await RunAsync("connect");
            }
            if (code != 0)
                throw new InvalidOperationException("PIA ne se connecte pas. Ouvrez l'application PIA, vérifiez que vous y êtes connecté à votre compte, puis réessayez.\n" + o);
        }
        for (int i = 0; i < 45; i++)
        {
            await Task.Delay(1000);
            var st = await StateAsync();
            progress.Report("Connexion du VPN… (" + FrenchState(st) + ")");
            if (st == "Connected" && await RegionAsync() == regionId) return;
        }
        throw new TimeoutException("PIA n'a pas réussi à se connecter dans ce pays. Essayez-en un autre.");
    }

    public static async Task DisconnectAsync()
    {
        await RunAsync("disconnect");
        for (int i = 0; i < 20 && await StateAsync() != "Disconnected"; i++) await Task.Delay(1000);
    }

    public static string FrenchState(string s) => s switch
    {
        "Connected" => "connecté",
        "Connecting" => "connexion…",
        "Reconnecting" or "DisconnectingToReconnect" => "reconnexion…",
        "Interrupted" => "interrompu",
        "Disconnecting" => "déconnexion…",
        "Disconnected" => "coupé",
        "" => "inconnu",
        _ => s,
    };

    /// <summary>YouTube accepte-t-il de fournir une vidéo depuis l'adresse actuelle ?</summary>
    public static async Task<string?> YouTubeProblemAsync()
    {
        try
        {
            Vpn.Init();   // connexion neuve, par la nouvelle adresse
            await Yt.Client.Videos.Streams.GetManifestAsync("aqz-KE-bpKQ");
            return null;
        }
        catch (Exception e)
        {
            var m = e.Message;
            if (m.Contains("bot", StringComparison.OrdinalIgnoreCase) || m.Contains("Sign in", StringComparison.OrdinalIgnoreCase))
                return "YouTube bloque cette adresse (« Sign in to confirm you're not a bot »)";
            if (m.Contains("403")) return "YouTube refuse cette adresse (erreur 403)";
            return m.Split('\n')[0];
        }
    }

    // ----- Noms des pays en français -----

    static readonly Dictionary<string, string> Countries = new()
    {
        ["es"] = "Espagne", ["it"] = "Italie", ["ch"] = "Suisse", ["uk"] = "Royaume-Uni", ["be"] = "Belgique", ["fr"] = "France",
        ["de"] = "Allemagne", ["nl"] = "Pays-Bas", ["lu"] = "Luxembourg", ["at"] = "Autriche", ["dk"] = "Danemark", ["hu"] = "Hongrie",
        ["sk"] = "Slovaquie", ["se"] = "Suède", ["pt"] = "Portugal", ["pl"] = "Pologne", ["fi"] = "Finlande", ["rs"] = "Serbie",
        ["ro"] = "Roumanie", ["lt"] = "Lituanie", ["il"] = "Israël", ["us"] = "États-Unis", ["ca"] = "Canada", ["mx"] = "Mexique",
        ["sg"] = "Singapour", ["za"] = "Afrique du Sud", ["au"] = "Australie", ["cl"] = "Chili", ["br"] = "Brésil", ["ar"] = "Argentine",
        ["kr"] = "Corée du Sud", ["tw"] = "Taïwan", ["jp"] = "Japon", ["nz"] = "Nouvelle-Zélande",
        ["switzerland"] = "Suisse", ["croatia"] = "Croatie", ["nigeria"] = "Nigeria", ["andorra"] = "Andorre", ["belgium"] = "Belgique",
        ["france"] = "France", ["algeria"] = "Algérie", ["lebanon"] = "Liban", ["kenya"] = "Kenya", ["netherlands"] = "Pays-Bas",
        ["luxembourg"] = "Luxembourg", ["armenia"] = "Arménie", ["isle-of-man"] = "Île de Man", ["montenegro"] = "Monténégro",
        ["belarus"] = "Biélorussie", ["bosnia-and-herzegovina"] = "Bosnie-Herzégovine", ["egypt"] = "Égypte", ["ghana"] = "Ghana",
        ["monaco"] = "Monaco", ["turkey"] = "Turquie", ["jersey"] = "Jersey", ["liechtenstein"] = "Liechtenstein", ["malta"] = "Malte",
        ["uzbekistan"] = "Ouzbékistan", ["austria"] = "Autriche", ["ireland"] = "Irlande", ["czech-republic"] = "Tchéquie",
        ["albania"] = "Albanie", ["denmark"] = "Danemark", ["hungary"] = "Hongrie", ["norway"] = "Norvège", ["slovakia"] = "Slovaquie",
        ["portugal"] = "Portugal", ["poland"] = "Pologne", ["slovenia"] = "Slovénie", ["serbia"] = "Serbie", ["ukraine"] = "Ukraine",
        ["morocco"] = "Maroc", ["cyprus"] = "Chypre", ["north-macedonia"] = "Macédoine du Nord", ["bulgaria"] = "Bulgarie",
        ["azerbaijan"] = "Azerbaïdjan", ["kazakhstan"] = "Kazakhstan", ["romania"] = "Roumanie", ["georgia"] = "Géorgie",
        ["moldova"] = "Moldavie", ["estonia"] = "Estonie", ["lithuania"] = "Lituanie", ["latvia"] = "Lettonie", ["israel"] = "Israël",
        ["greece"] = "Grèce", ["iceland"] = "Islande", ["greenland"] = "Groenland", ["bahamas"] = "Bahamas", ["costa-rica"] = "Costa Rica",
        ["honduras"] = "Honduras", ["venezuela"] = "Venezuela", ["dominican-republic"] = "République dominicaine", ["panama"] = "Panama",
        ["puerto-rico"] = "Porto Rico", ["bermuda"] = "Bermudes", ["cayman-islands"] = "Îles Caïmans", ["cuba"] = "Cuba",
        ["jamaica"] = "Jamaïque", ["trinidad-and-tobago"] = "Trinité-et-Tobago", ["mexico"] = "Mexique", ["singapore"] = "Singapour",
        ["bolivia"] = "Bolivie", ["uruguay"] = "Uruguay", ["ecuador"] = "Équateur", ["guatemala"] = "Guatemala", ["peru"] = "Pérou",
        ["malaysia"] = "Malaisie", ["china"] = "Chine", ["colombia"] = "Colombie", ["laos"] = "Laos", ["philippines"] = "Philippines",
        ["bhutan"] = "Bhoutan", ["indonesia"] = "Indonésie", ["thailand"] = "Thaïlande", ["bangladesh"] = "Bangladesh",
        ["brunei"] = "Brunei", ["macao"] = "Macao", ["hong-kong"] = "Hong Kong", ["vietnam"] = "Viêt Nam", ["cambodia"] = "Cambodge",
        ["myanmar"] = "Birmanie", ["pakistan"] = "Pakistan", ["sri-lanka"] = "Sri Lanka", ["guam"] = "Guam", ["india"] = "Inde",
        ["mongolia"] = "Mongolie", ["nepal"] = "Népal", ["south-africa"] = "Afrique du Sud", ["chile"] = "Chili",
        ["united-arab-emirates"] = "Émirats arabes unis", ["brazil"] = "Brésil", ["argentina"] = "Argentine",
        ["south-korea"] = "Corée du Sud", ["taiwan"] = "Taïwan", ["saudi-arabia"] = "Arabie saoudite", ["qatar"] = "Qatar",
        ["new-zealand"] = "Nouvelle-Zélande", ["australia"] = "Australie",
    };

    // mots de pays répétés dans certains noms (« de-germany-streaming-optimized »)
    static readonly HashSet<string> Noise = new() { "germany", "netherlands", "australia" };

    static Region MakeRegion(string id)
    {
        var streaming = id.EndsWith("streaming-optimized");
        var core = streaming ? id[..^"streaming-optimized".Length].TrimEnd('-') : id;
        string country, city = "";
        if (Countries.TryGetValue(core, out var c)) country = c;
        else
        {
            var dash = core.IndexOf('-');
            var prefix = dash > 0 ? core[..dash] : core;
            if (Countries.TryGetValue(prefix, out c))
            {
                country = c;
                var rest = dash > 0 ? core[(dash + 1)..] : "";
                city = string.Join(' ', rest.Split('-', StringSplitOptions.RemoveEmptyEntries)
                    .Where(w => !Noise.Contains(w)).Select(w => char.ToUpper(w[0]) + w[1..]));
            }
            else country = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(core.Replace('-', ' '));
        }
        city = city switch { "East" => "Est", "West" => "Ouest", _ => city };
        var label = country + (city.Length > 0 ? " — " + city : "") + (streaming ? "  (streaming)" : "");
        return new Region(id, label, country);
    }

    public static string LabelOf(string id) => id == "auto" ? "Automatique" : MakeRegion(id).Label;
    public static string CountryOf(string id) => id == "auto" ? "auto" : MakeRegion(id).Country;

    // ----- Fenêtre « VPN » -----

    /// <summary>Fenêtre VPN : PIA de ce PC (pays, activer, couper) + accès aux réglages SOCKS5.</summary>
    public static void ShowDialog(Window owner, Action changed)
    {
        var res = Application.Current.Resources;
        var muted = (Brush)res["Muted"];
        var ink = (Brush)res["Ink"];
        var state = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = ink, TextWrapping = TextWrapping.Wrap };
        var ip = new TextBlock { FontSize = 13, Foreground = muted, Margin = new Thickness(0, 2, 0, 14), TextWrapping = TextWrapping.Wrap };
        var combo = new ComboBox { FontSize = 14, Height = 34, IsTextSearchEnabled = true, Margin = new Thickness(0, 4, 0, 8),
            VerticalContentAlignment = VerticalAlignment.Center, MaxDropDownHeight = 420 };
        var tip = new TextBlock
        {
            FontSize = 12.5, Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
            Text = "Le VPN PIA protège tout le PC. YouTube bloque certains pays (par exemple la Belgique ou les Pays-Bas) : " +
                   "RV Tube vérifie YouTube après chaque connexion. Tapez la première lettre d'un pays pour le trouver vite.",
        };
        var yt = new TextBlock { FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) };
        var connect = new Button { Content = "Activer le VPN", Style = (Style)res["Btn"], Margin = new Thickness(0, 0, 8, 0) };
        var off = new Button { Content = "Couper le VPN", Style = (Style)res["Ghost"], Margin = new Thickness(0, 0, 8, 0) };
        var close = new Button { Content = "Fermer", Style = (Style)res["Ghost"], IsCancel = true };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(connect); row.Children.Add(off); row.Children.Add(close);
        var socks = new Button
        {
            Content = "Avancé : proxy SOCKS5 (seulement RV Tube)…", Style = (Style)res["Ghost"], FontSize = 12.5,
            Padding = new Thickness(12, 5, 12, 5), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 18, 0, 0),
        };

        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "VPN PIA de ce PC", FontSize = 13, Foreground = (Brush)res["Accent"], FontWeight = FontWeights.SemiBold });
        panel.Children.Add(state);
        panel.Children.Add(ip);
        panel.Children.Add(new TextBlock { Text = "Pays de connexion", FontSize = 13, Foreground = muted });
        panel.Children.Add(combo);
        panel.Children.Add(tip);
        panel.Children.Add(yt);
        panel.Children.Add(row);
        panel.Children.Add(socks);

        var w = new Window
        {
            Title = "VPN — RV Tube", Owner = owner, Width = 520, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brushes.White, Content = panel, FontFamily = owner.FontFamily,
        };

        bool busy = false;
        void Busy(bool b) { busy = b; connect.IsEnabled = off.IsEnabled = combo.IsEnabled = !b; }

        async Task Refresh()
        {
            var st = await StateAsync();
            var reg = await RegionAsync();
            var on = st == "Connected";
            state.Text = on ? "VPN activé  —  " + LabelOf(reg) : "VPN " + FrenchState(st);
            ip.Text = on ? "Adresse internet du PC : " + await VpnIpAsync() : "Le PC utilise son adresse internet normale.";
            connect.Content = on ? "Changer de pays" : "Activer le VPN";
            off.Visibility = on || st is "Connecting" or "Reconnecting" ? Visibility.Visible : Visibility.Collapsed;
            if (!busy && combo.ItemsSource is List<Region> regions && !combo.IsDropDownOpen)
                combo.SelectedItem = regions.FirstOrDefault(r => r.Id == reg) ?? combo.SelectedItem;
        }

        async Task<bool> CheckYouTube()
        {
            yt.Foreground = muted;
            yt.Text = "Vérification de YouTube…";
            var problem = await YouTubeProblemAsync();
            yt.Foreground = problem == null ? new SolidColorBrush(Color.FromRgb(0x2E, 0x7D, 0x32)) : (Brush)res["Accent"];
            yt.Text = problem == null ? "✔ YouTube fonctionne avec cette connexion."
                                      : "✖ " + problem + ".\nEssayez un autre pays (la Suisse ou la France marchent souvent).";
            return problem == null;
        }

        connect.Click += async (_, _) =>
        {
            if (combo.SelectedItem is not Region r) return;
            Busy(true);
            yt.Text = "";
            try
            {
                // PIA donne un serveur différent à chaque connexion : si YouTube bloque celui-ci, on en essaie un autre
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    if (attempt > 1)
                    {
                        state.Text = $"YouTube bloque ce serveur : essai d'un autre serveur ({attempt}/3)…";
                        await DisconnectAsync();
                    }
                    await ConnectAsync(r.Id, new Progress<string>(m => state.Text = attempt > 1 ? m + $"  (serveur {attempt}/3)" : m));
                    await Refresh();
                    changed();
                    if (await CheckYouTube()) break;
                    if (attempt == 3)
                        yt.Text += "\n(3 serveurs de ce pays essayés.)";
                }
            }
            catch (Exception ex) { yt.Foreground = (Brush)res["Accent"]; yt.Text = ex.Message; await Refresh(); }
            finally { Busy(false); changed(); }
        };
        off.Click += async (_, _) =>
        {
            Busy(true);
            state.Text = "Déconnexion…";
            yt.Text = "";
            try { await DisconnectAsync(); await Refresh(); changed(); await CheckYouTube(); }
            catch (Exception ex) { yt.Text = ex.Message; }
            finally { Busy(false); changed(); }
        };
        socks.Click += (_, _) => { if (Vpn.ShowDialog(w)) changed(); };
        w.Loaded += async (_, _) =>
        {
            Busy(true);
            state.Text = "Lecture de l'état de PIA…";
            try
            {
                var regions = await RegionsAsync();
                combo.ItemsSource = regions;
                if (regions.Count <= 1) throw new InvalidOperationException("PIA ne donne pas la liste des pays. Ouvrez l'application PIA puis réessayez.");
                var cur = await RegionAsync();
                combo.SelectedItem = regions.FirstOrDefault(x => x.Id == cur) ?? regions[0];
                await Refresh();
            }
            catch (Exception ex) { yt.Text = ex.Message; }
            finally { Busy(false); }
        };
        w.ShowDialog();
    }
}
