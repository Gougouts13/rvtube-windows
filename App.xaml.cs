using System.IO;
using System.Windows;

namespace RVTube;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, ex) =>
        {
            MessageBox.Show("Erreur inattendue :\n" + ex.Exception.Message, "RV Tube",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            ex.Handled = true;
        };

        Updater.CleanupOldVersion();
        Vpn.Init();   // avant tout accès à internet

        // Moteur vidéo VLC livré dans le dossier de l'application
        var vlcDir = Path.Combine(App.Dir, "libvlc", "win-x64");
        LibVLCSharp.Shared.Core.Initialize(Directory.Exists(vlcDir) ? vlcDir : null);

        Resources["Thumb"] = new ThumbConverter();
        base.OnStartup(e);
        new MainWindow(e.Args.FirstOrDefault()).Show();
    }

    /// <summary>Dossier du RVTube.exe (et non le dossier temporaire d'extraction).</summary>
    public static string Dir { get; } =
        Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
}

