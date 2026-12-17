using System.IO;
using System.Text.Json;

namespace RVTube;

/// <summary>Une vidéo enregistrée dans une playlist.</summary>
public sealed class PlEntry
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Author { get; set; } = "";
    public string Duration { get; set; } = "";
    public string? Thumb { get; set; }

    public static PlEntry From(VideoItem v) =>
        new() { Id = v.Id, Title = v.Title, Author = v.Author, Duration = v.Duration, Thumb = v.Thumb };

    public VideoItem ToItem() =>
        new() { Id = Id, Title = Title, Author = Author, Duration = Duration, Thumb = Thumb };
}

/// <summary>Une playlist personnelle.</summary>
public sealed class Playlist
{
    public string Name { get; set; } = "";
    public List<PlEntry> Items { get; set; } = new();
}

/// <summary>Les playlists personnelles, enregistrées dans RVTube.playlists.json à côté de RVTube.exe.</summary>
public static class Playlists
{
    static string FilePath => Path.Combine(App.Dir, "RVTube.playlists.json");
    static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static List<Playlist> All { get; private set; } = new();

    public static void Load()
    {
        try
        {
            if (File.Exists(FilePath))
                All = JsonSerializer.Deserialize<List<Playlist>>(File.ReadAllText(FilePath)) ?? new();
        }
        catch
        {
            // fichier abîmé : on le garde de côté plutôt que de l'écraser
            try { File.Copy(FilePath, FilePath + ".abime", true); } catch { }
            All = new();
        }
    }

    public static void Save()
    {
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(All, Opts));
        File.Move(tmp, FilePath, true);
    }

    public static string UniqueName(string name)
    {
        name = name.Trim();
        if (name.Length == 0) name = "Ma playlist";
        var n = name;
        for (int i = 2; All.Any(p => string.Equals(p.Name, n, StringComparison.OrdinalIgnoreCase)); i++) n = $"{name} ({i})";
        return n;
    }

    public static Playlist Create(string name)
    {
        var p = new Playlist { Name = UniqueName(name) };
        All.Add(p);
        Save();
        return p;
    }

    /// <summary>Ajoute des vidéos (sans doublon). Renvoie le nombre réellement ajouté.</summary>
    public static int Add(Playlist p, IEnumerable<VideoItem> videos)
    {
        int n = 0;
        foreach (var v in videos)
        {
            if (p.Items.Any(e => e.Id == v.Id)) continue;
            p.Items.Add(PlEntry.From(v));
            n++;
        }
        Save();
        return n;
    }
}
