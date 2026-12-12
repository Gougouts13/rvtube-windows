using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace RVTube;

/// <summary>
/// Mises à jour : cherche la dernière version publiée sur GitHub (vX.Y.Z + RVTube.exe),
/// la télécharge, remplace l'exe et redémarre.
/// </summary>
public static class Updater
{
    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("RVTube-Updater");
        return h;
    }

    public static string Repo =>
        Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "UpdateRepo")?.Value ?? "";

    public static Version Current
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
        }
    }

    static string ExePath => Environment.ProcessPath ?? Path.Combine(App.Dir, "RVTube.exe");
    static string SettingsPath => Path.Combine(App.Dir, "RVTube.settings.json");

    public static void CleanupOldVersion()
    {
        var old = ExePath + ".old";
        if (!File.Exists(old)) return;
        // L'ancienne version peut mettre une seconde à se fermer
        Task.Run(async () =>
        {
            for (int i = 0; i < 10; i++)
            {
                try { File.Delete(old); return; } catch { await Task.Delay(1000); }
            }
        });
    }

    sealed record Release(Version Version, string ExeUrl, long Size);

    static async Task<Release?> GetLatestAsync()
    {
        if (string.IsNullOrEmpty(Repo)) throw new InvalidOperationException("aucun dépôt de mise à jour configuré");
        var json = await Http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest");
        using var doc = JsonDocument.Parse(json);
        var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var ver)) return null;
        foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
        {
            var name = a.GetProperty("name").GetString() ?? "";
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return new Release(ver, a.GetProperty("browser_download_url").GetString()!, a.GetProperty("size").GetInt64());
        }
        return null;
    }

    /// <summary>Vérification automatique, une fois par jour au plus.</summary>
    public static async Task AutoCheckAsync(Window owner)
    {
        try
        {
            var today = DateTime.Now.ToString("yyyy-MM-dd");
            if (File.Exists(SettingsPath))
            {
                using var d = JsonDocument.Parse(await File.ReadAllTextAsync(SettingsPath));
                if (d.RootElement.TryGetProperty("lastCheck", out var lc) && lc.GetString() == today) return;
            }
            try { await File.WriteAllTextAsync(SettingsPath, JsonSerializer.Serialize(new { lastCheck = today })); } catch { }
            await CheckAsync(owner, manual: false);
        }
        catch { /* silencieux en automatique */ }
    }

    public static async Task CheckAsync(Window owner, bool manual)
    {
        Release? r;
        try { r = await GetLatestAsync(); }
        catch (Exception ex)
        {
            if (manual) MessageBox.Show(owner, "Impossible de vérifier les mises à jour :\n" + ex.Message,
                "Mise à jour", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (r == null || r.Version <= Current)
        {
            if (manual) MessageBox.Show(owner, $"RV Tube est à jour (version {Current}).", "Mise à jour",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var ask = MessageBox.Show(owner,
            $"Une nouvelle version de RV Tube est disponible : {r.Version} (vous avez la {Current}).\n\n" +
            "L'installer maintenant ? RV Tube va redémarrer.",
            "Mise à jour", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ask != MessageBoxResult.Yes) return;
        await InstallAsync(owner, r);
    }

    static async Task InstallAsync(Window owner, Release r)
    {
        var bar = new ProgressBar { Height = 14, Width = 360, Maximum = 100, Margin = new Thickness(0, 12, 0, 0) };
        var dlg = new Window
        {
            Title = "Mise à jour", Owner = owner, SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(24),
                Children = { new TextBlock { Text = $"Téléchargement de RV Tube {r.Version}…", FontSize = 14 }, bar },
            },
        };
        dlg.Show();
        var exe = ExePath;
        var tmp = exe + ".new";
        try
        {
            using (var resp = await Http.GetAsync(r.ExeUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? r.Size;
                await using var src = await resp.Content.ReadAsStreamAsync();
                await using var dst = File.Create(tmp);
                var buf = new byte[81920];
                long got = 0; int n;
                while ((n = await src.ReadAsync(buf)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n));
                    got += n;
                    if (total > 0) bar.Value = 100.0 * got / total;
                }
            }
            // Contrôle : c'est bien un programme Windows complet
            var head = new byte[2];
            await using (var f = File.OpenRead(tmp)) { await f.ReadExactlyAsync(head); if (f.Length < 1_000_000) throw new IOException("fichier incomplet"); }
            if (head[0] != 'M' || head[1] != 'Z') throw new IOException("fichier invalide");

            // Un exe en cours d'exécution peut être renommé, pas écrasé
            File.Move(exe, exe + ".old", overwrite: true);
            File.Move(tmp, exe);
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = App.Dir });
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            dlg.Close();
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            if (!File.Exists(exe) && File.Exists(exe + ".old")) File.Move(exe + ".old", exe);
            MessageBox.Show(owner, "La mise à jour a échoué :\n" + ex.Message, "Mise à jour",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
