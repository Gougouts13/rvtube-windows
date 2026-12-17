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

    // ----- Sauvegarde, import, partage -----

    sealed class FileFormat
    {
        public string App { get; set; } = "RV Tube";
        public int Format { get; set; } = 1;
        public List<Playlist> Playlists { get; set; } = new();
    }

    static string Link(string id) => "https://www.youtube.com/watch?v=" + id;

    /// <summary>Enregistre des playlists dans un fichier : .json (RV Tube, complet) ou .txt (liste de liens).</summary>
    public static void Export(string path, IList<Playlist> lists)
    {
        if (Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase))
        {
            var sb = new System.Text.StringBuilder();
            foreach (var p in lists)
            {
                sb.AppendLine("# " + p.Name);
                foreach (var e in p.Items) sb.AppendLine(Link(e.Id) + "  " + e.Title);
                sb.AppendLine();
            }
            File.WriteAllText(path, sb.ToString(), new System.Text.UTF8Encoding(true));
        }
        else File.WriteAllText(path, JsonSerializer.Serialize(new FileFormat { Playlists = lists.ToList() }, Opts));
    }

    /// <summary>
    /// Lit un fichier : sauvegarde RV Tube (.json), ou n'importe quel texte contenant des liens YouTube
    /// (.txt, .m3u, .csv…). Dans un texte, les lignes « # Nom » commencent une nouvelle playlist.
    /// Les vidéos sans titre (simples liens) sont complétées plus tard.
    /// </summary>
    public static List<Playlist> ReadFile(string path)
    {
        var text = File.ReadAllText(path);
        var trimmed = text.TrimStart();
        if (trimmed.StartsWith("{") || trimmed.StartsWith("["))
        {
            try
            {
                if (trimmed.StartsWith("["))
                    return JsonSerializer.Deserialize<List<Playlist>>(text) ?? new();
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("Playlists", out _))
                    return JsonSerializer.Deserialize<FileFormat>(text)?.Playlists ?? new();
                var one = JsonSerializer.Deserialize<Playlist>(text);
                return one == null ? new() : new() { one };
            }
            catch (JsonException) { /* pas un fichier RV Tube : on cherche des liens */ }
        }
        return FromText(text, Path.GetFileNameWithoutExtension(path));
    }

    /// <summary>Playlists trouvées dans un texte (liens YouTube, titres « # Nom »).</summary>
    public static List<Playlist> FromText(string text, string defaultName)
    {
        var res = new List<Playlist>();
        Playlist? cur = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("#") && !line.StartsWith("#EXT"))
            {
                cur = new Playlist { Name = line.TrimStart('#').Trim() };
                res.Add(cur);
                continue;
            }
            foreach (var id in ExtractIds(line))
            {
                if (cur == null) { cur = new Playlist { Name = defaultName }; res.Add(cur); }
                if (cur.Items.All(e => e.Id != id)) cur.Items.Add(new PlEntry { Id = id });
            }
        }
        res.RemoveAll(p => p.Items.Count == 0);
        return res;
    }

    static readonly System.Text.RegularExpressions.Regex IdRx = new(
        @"(?:[?&]v=|youtu\.be/|/shorts/|/embed/|/live/)([A-Za-z0-9_-]{11})(?![A-Za-z0-9_-])");
    static readonly System.Text.RegularExpressions.Regex IdsRx = new(@"video_ids=([A-Za-z0-9_,%-]+)");

    /// <summary>Identifiants de vidéos YouTube présents dans un texte, dans l'ordre.</summary>
    public static List<string> ExtractIds(string text)
    {
        var ids = new List<string>();
        foreach (System.Text.RegularExpressions.Match m in IdsRx.Matches(text))
            ids.AddRange(Uri.UnescapeDataString(m.Groups[1].Value).Split(',').Where(s => s.Length == 11));
        foreach (System.Text.RegularExpressions.Match m in IdRx.Matches(text)) ids.Add(m.Groups[1].Value);
        return ids.Distinct().ToList();
    }

    /// <summary>
    /// Lien YouTube qui ouvre la playlist n'importe où (navigateur, téléphone, télé, RV Tube).
    /// YouTube accepte 50 vidéos au plus dans ce lien.
    /// </summary>
    public static string ShareLink(Playlist p) =>
        "https://www.youtube.com/watch_videos?video_ids=" + string.Join(",", p.Items.Take(50).Select(e => e.Id));

    /// <summary>La playlist en texte : nom, lien de partage, puis chaque vidéo avec son lien.</summary>
    public static string ShareText(Playlist p, int maxChars = int.MaxValue)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Playlist « {p.Name} » ({p.Items.Count} vidéos)");
        sb.AppendLine("À ouvrir dans YouTube : " + ShareLink(p) + (p.Items.Count > 50 ? "  (50 premières vidéos)" : ""));
        sb.AppendLine();
        int n = 0;
        foreach (var e in p.Items)
        {
            var line = $"{++n}. {(e.Title.Length > 0 ? e.Title + " — " : "")}https://youtu.be/{e.Id}";
            if (sb.Length + line.Length + 4 > maxChars) { sb.AppendLine("…"); break; }
            sb.AppendLine(line);
        }
        return sb.ToString();
    }

    /// <summary>Ajoute des playlists importées (noms rendus uniques). Renvoie celles créées.</summary>
    public static List<Playlist> AddImported(IEnumerable<Playlist> lists)
    {
        var added = new List<Playlist>();
        foreach (var p in lists)
        {
            var copy = new Playlist { Name = UniqueName(p.Name), Items = p.Items.Where(e => e.Id.Length == 11).ToList() };
            All.Add(copy);
            added.Add(copy);
        }
        Save();
        return added;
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
