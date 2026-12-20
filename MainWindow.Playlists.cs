using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LibVLCSharp.Shared;

namespace RVTube;

/// <summary>Playlists : mes playlists, playlists YouTube et file de lecture.</summary>
public partial class MainWindow
{
    // ---------- Vues de la liste de droite ----------

    void ShowList(ObservableCollection<VideoItem> items, string view, string header, string name,
        Func<int, Task<List<VideoItem>>>? more, string empty)
    {
        _suppressSel = true;
        _shown = items;
        _view = view;
        _shownName = name;
        _more = more;
        Results.ItemsSource = items;
        Results.SelectedItem = null;
        _suppressSel = false;
        ResultsHeader.Text = header;
        ListActions.Children.Clear();
        ResultsEmpty.Text = empty;
        ResultsEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        items.CollectionChanged += (_, _) =>
        {
            if (ReferenceEquals(_shown, items))
                ResultsEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        };
        MarkPlaying();
        if (items.Count > 0) Results.ScrollIntoView(items[0]);
    }

    void ShowSearch()
    {
        KindPanel.Visibility = Visibility.Visible;
        ShowList(_searchItems, "search", _searchHeader.Length > 0 ? _searchHeader : "Résultats", "", _searchMore,
            "Les résultats de recherche s'afficheront ici.\n\nChoisissez « Playlists » en haut à droite pour chercher des playlists YouTube.");
    }

    Button Action(string icon, string text, Action click, bool primary = false)
    {
        var b = new Button
        {
            Style = (Style)FindResource(primary ? "Btn" : "Small"),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new TextBlock { FontFamily = (FontFamily)FindResource("Icons"), Text = icon, Margin = new Thickness(0, 2, 6, 0) },
                    new TextBlock { Text = text },
                },
            },
        };
        if (primary) { b.Padding = new Thickness(12, 5, 12, 5); b.FontSize = 12.5; b.Margin = new Thickness(0, 0, 6, 6); }
        b.Click += (_, _) => click();
        ListActions.Children.Add(b);
        return b;
    }

    // ----- Playlist YouTube -----

    async Task OpenYtPlaylistAsync(string id, bool autoplay, string? startId)
    {
        var items = new ObservableCollection<VideoItem>();
        var more = Yt.Pager(Yt.Client.Playlists.GetVideosAsync(id), v => Yt.Item(v));
        var fromSearch = _searchItems.Count > 0;
        ShowList(items, "yt", "Playlist YouTube…", "Playlist YouTube", more, "Chargement de la playlist…");
        KindPanel.Visibility = Visibility.Collapsed;
        void Buttons(string title)
        {
            ListActions.Children.Clear();
            if (fromSearch) Action("", "Résultats", ShowSearch);
            Action("", "Tout lire", () => _ = PlayAllAsync(shuffle: false), primary: true);
            Action("", "Aléatoire", () => _ = PlayAllAsync(shuffle: true));
            Action("", "Enregistrer dans mes playlists", () => _ = SaveYtPlaylistAsync(items, more, title));
            var dl = Action("", "Télécharger tout", () => { });
            dl.Click += (_, _) => DownloadAllMenu(dl, ShownVideos(items, more), title);
        }
        Buttons("Playlist YouTube");
        try
        {
            var meta = await Yt.Client.Playlists.GetAsync(id);
            if (!ReferenceEquals(_shown, items)) return;
            var count = meta.Count is { } c ? $"  ·  {c} vidéos" : "";
            ResultsHeader.Text = meta.Title + (meta.Author != null ? "  —  " + meta.Author.ChannelTitle : "") + count;
            _shownName = meta.Title;
            Buttons(meta.Title);
            foreach (var v in await more(50)) items.Add(v);
            MarkPlaying();
            ResultsEmpty.Text = "Cette playlist est vide.";
            ResultsEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!autoplay || items.Count == 0) return;
            VideoItem? first = null;
            if (startId != null)
            {
                // le lien désigne une vidéo de la playlist : commencer par elle
                for (int i = 0; i < 20 && (first = items.FirstOrDefault(v => v.Id == startId)) == null; i++)
                {
                    var next = await more(100);
                    if (next.Count == 0) break;
                    foreach (var v in next) items.Add(v);
                }
            }
            await StartQueueAsync(items, first ?? items[0], more, meta.Title);
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_shown, items)) return;
            ResultsHeader.Text = "Playlist YouTube";
            ResultsEmpty.Text = "Impossible d'ouvrir cette playlist :\n" + ex.Message +
                                "\n\nLes playlists privées et les « mix » automatiques de YouTube ne peuvent pas toujours être lues.";
            ResultsEmpty.Visibility = Visibility.Visible;
        }
    }

    async Task SaveYtPlaylistAsync(ObservableCollection<VideoItem> items, Func<int, Task<List<VideoItem>>>? more, string title)
    {
        var name = Prompt("Enregistrer dans mes playlists", "Nom de la playlist :", title);
        if (name == null) return;
        ShowToast("Lecture de toute la playlist…");
        await LoadAllAsync(items, more);
        var p = Playlists.Create(name);
        var n = Playlists.Add(p, items.Where(v => !v.IsList));
        ShowToast($"Playlist « {p.Name} » enregistrée : {n} vidéos");
    }

    static async Task LoadAllAsync(ObservableCollection<VideoItem> items, Func<int, Task<List<VideoItem>>>? more)
    {
        if (more == null) return;
        while (items.Count < 5000)
        {
            var next = await more(200);
            if (next.Count == 0) break;
            foreach (var v in next) items.Add(v);
        }
    }

    // ----- Mes playlists -----

    void ShowMineIndex()
    {
        KindPanel.Visibility = Visibility.Collapsed;
        var items = new ObservableCollection<VideoItem>(Playlists.All.Select(p => new VideoItem
        {
            Id = "pl:" + p.Name,
            Title = p.Name,
            Author = p.Items.Count switch { 0 => "vide", 1 => "1 vidéo", var n => $"{n} vidéos" },
            Duration = p.Items.Count.ToString(),
            Thumb = p.Items.FirstOrDefault()?.Thumb,
            Kind = "mine",
            Tag = p,
        }));
        foreach (var v in items) _ = v.LoadImageAsync();
        ShowList(items, "mine-index", "Mes playlists", "", null,
            "Aucune playlist pour l'instant.\n\nCliquez sur « Nouvelle playlist », ou sur « Playlist » sous une vidéo pour l'y ajouter.\n" +
            "Une playlist YouTube peut aussi être enregistrée ici.");
        Action("", "Nouvelle playlist", () =>
        {
            var name = Prompt("Nouvelle playlist", "Nom de la playlist :", "Ma playlist");
            if (name == null) return;
            var p = Playlists.Create(name);
            ShowMineIndex();
            ShowToast($"Playlist « {p.Name} » créée");
        }, primary: true);
        var import = Action("", "Importer", () => { });
        import.Click += (_, _) => ShowMenu(import,
            ("Un fichier (sauvegarde RV Tube ou liste de liens)…", ImportFile),
            ("Des liens copiés (presse-papiers)", ImportClipboard));
        if (Playlists.All.Count > 0)
            Action("", "Sauvegarder tout", () => ExportFile(Playlists.All, "Mes playlists RV Tube"));
    }

    void ShowMenu(FrameworkElement target, params (string text, Action action)[] items)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom, FontSize = 14 };
        foreach (var (text, action) in items)
        {
            var mi = new MenuItem { Header = text, Padding = new Thickness(6, 5, 6, 5) };
            mi.Click += (_, _) => action();
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    // ---------- Sauvegarde, import, partage ----------

    static string Documents => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    void ExportFile(IList<Playlist> lists, string name)
    {
        foreach (var c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c, ' ');
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Sauvegarder", FileName = name.Trim(), InitialDirectory = Documents, AddExtension = true,
            Filter = "Sauvegarde RV Tube (*.json)|*.json|Liste de liens YouTube (*.txt)|*.txt", DefaultExt = ".json",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            Playlists.Export(dlg.FileName, lists);
            ShowToast((lists.Count == 1 ? $"Playlist « {lists[0].Name} »" : $"{lists.Count} playlists") +
                      " sauvegardée" + (lists.Count == 1 ? "" : "s") + " dans " + System.IO.Path.GetFileName(dlg.FileName));
        }
        catch (Exception ex) { MessageBox.Show(this, "Impossible d'enregistrer le fichier :\n" + ex.Message, "Sauvegarder"); }
    }

    async void ImportFile()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Importer des playlists", InitialDirectory = Documents, Multiselect = true,
            Filter = "Playlists (*.json;*.txt;*.m3u;*.m3u8;*.csv)|*.json;*.txt;*.m3u;*.m3u8;*.csv|Tous les fichiers|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        var lists = new List<Playlist>();
        foreach (var f in dlg.FileNames)
        {
            try { lists.AddRange(Playlists.ReadFile(f)); }
            catch (Exception ex) { MessageBox.Show(this, $"Impossible de lire {System.IO.Path.GetFileName(f)} :\n{ex.Message}", "Importer"); }
        }
        await ImportAsync(lists, "Aucune vidéo YouTube trouvée dans ce fichier.");
    }

    async void ImportClipboard()
    {
        var text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
        // Un simple lien de playlist YouTube : l'ouvrir (on pourra l'enregistrer ensuite)
        if (Playlists.ExtractIds(text).Count == 0 && text.Contains("list=")
            && YoutubeExplode.Playlists.PlaylistId.TryParse(text.Trim()) is { } pl)
        {
            SelectTab(search: true);
            await OpenYtPlaylistAsync(pl.Value, autoplay: false, startId: null);
            ShowToast("Playlist YouTube ouverte : « Enregistrer dans mes playlists » pour la garder");
            return;
        }
        await ImportAsync(Playlists.FromText(text, "Playlist importée"),
            "Aucun lien YouTube dans le presse-papiers.\nCopiez d'abord le lien d'une playlist, ou une liste de liens de vidéos.");
    }

    async Task ImportAsync(List<Playlist> lists, string nothing)
    {
        if (lists.Sum(p => p.Items.Count) == 0) { MessageBox.Show(this, nothing, "Importer"); return; }
        var added = Playlists.AddImported(lists);
        SelectTab(search: false);
        ShowMineIndex();
        var n = added.Sum(p => p.Items.Count);
        ShowToast(added.Count == 1 ? $"Playlist « {added[0].Name} » importée : {n} vidéos" : $"{added.Count} playlists importées : {n} vidéos");
        await FillTitlesAsync(added);
    }

    /// <summary>Complète titre, chaîne, durée et miniature des vidéos importées à partir de simples liens.</summary>
    async Task FillTitlesAsync(List<Playlist> lists)
    {
        var todo = lists.SelectMany(p => p.Items).Where(e => string.IsNullOrEmpty(e.Title)).ToList();
        if (todo.Count == 0) return;
        int done = 0, failed = 0;
        using var sem = new SemaphoreSlim(4);
        var tasks = todo.Select(async e =>
        {
            await sem.WaitAsync();
            try
            {
                var v = Yt.Item(await Yt.Client.Videos.GetAsync(e.Id));
                e.Title = v.Title; e.Author = v.Author; e.Duration = v.Duration; e.Thumb = v.Thumb;
            }
            catch { e.Title = "Vidéo " + e.Id; Interlocked.Increment(ref failed); }
            finally
            {
                sem.Release();
                var d = Interlocked.Increment(ref done);
                if (d % 5 == 0 || d == todo.Count) _ = Dispatcher.BeginInvoke(() => ShowToast($"Lecture des titres : {d} / {todo.Count}"));
            }
        });
        await Task.WhenAll(tasks);
        Playlists.Save();
        if (_view == "mine-index") ShowMineIndex();
        else if (_view == "mine" && _openMine != null && lists.Contains(_openMine)) OpenMine(_openMine);
        ShowToast(failed == 0 ? "Titres des vidéos récupérés"
                              : $"Titres récupérés ; {failed} vidéo(s) introuvable(s) sur YouTube (supprimées ou privées ?)");
    }

    void SharePlaylist(Playlist p, FrameworkElement target)
    {
        if (p.Items.Count == 0) { ShowToast("Cette playlist est vide"); return; }
        ShowMenu(target,
            ("Copier le lien YouTube (s'ouvre partout)" + (p.Items.Count > 50 ? " — 50 premières vidéos" : ""), () =>
            {
                Clipboard.SetText(Playlists.ShareLink(p));
                ShowToast("Lien copié : collez-le dans un message, il ouvre la playlist sur YouTube ou dans RV Tube");
            }),
            ("Copier la liste (titres et liens)", () => { Clipboard.SetText(Playlists.ShareText(p)); ShowToast("Liste copiée"); }),
            ("Envoyer par e-mail…", () =>
            {
                // texte limité : les messageries n'acceptent pas les liens « mailto » trop longs
                var body = Playlists.ShareText(p, 1500);
                var url = "mailto:?subject=" + Uri.EscapeDataString("Playlist « " + p.Name + " »") + "&body=" + Uri.EscapeDataString(body);
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
                catch { MessageBox.Show(this, "Aucune messagerie n'est configurée sur ce PC.\nUtilisez « Copier la liste » puis collez-la dans un message.", "Partager"); }
            }),
            ("Enregistrer dans un fichier (à envoyer)…", () => ExportFile(new[] { p }, p.Name)));
    }

    /// <summary>Lien de partage collé (plusieurs vidéos) : afficher la liste, prête à lire ou à enregistrer.</summary>
    async Task OpenSharedAsync(List<string> ids)
    {
        SelectTab(search: true);
        KindPanel.Visibility = Visibility.Collapsed;
        var items = new ObservableCollection<VideoItem>();
        var fromSearch = _searchItems.Count > 0;
        ShowList(items, "yt", $"Playlist partagée  ·  {ids.Count} vidéos", "Playlist partagée", null, "Lecture de la playlist…");
        if (fromSearch) Action("", "Résultats", ShowSearch);
        Action("", "Tout lire", () => _ = PlayAllAsync(shuffle: false), primary: true);
        Action("", "Aléatoire", () => _ = PlayAllAsync(shuffle: true));
        Action("", "Enregistrer dans mes playlists", () => _ = SaveYtPlaylistAsync(items, null, "Playlist partagée"));
        var dlShared = Action("", "Télécharger tout", () => { });
        dlShared.Click += (_, _) => DownloadAllMenu(dlShared, ShownVideos(items, null), "Playlist partagée");
        var found = new VideoItem?[ids.Count];
        using var sem = new SemaphoreSlim(4);
        await Task.WhenAll(ids.Select(async (id, i) =>
        {
            await sem.WaitAsync();
            try { found[i] = Yt.Item(await Yt.Client.Videos.GetAsync(id)); }
            catch
            {
                // Titre indisponible (YouTube limite parfois ces requêtes) : on garde la vidéo quand même
                found[i] = new PlEntry { Id = id, Title = $"Vidéo {i + 1} ({id})",
                                         Thumb = $"https://i.ytimg.com/vi/{id}/mqdefault.jpg" }.ToItem();
            }
            finally { sem.Release(); }
        }));
        if (!ReferenceEquals(_shown, items)) return;
        foreach (var v in found) if (v != null) { _ = v.LoadImageAsync(); items.Add(v); }
        MarkPlaying();
        ResultsEmpty.Text = "Aucune de ces vidéos n'est disponible.";
        if (items.Count > 0) await StartQueueAsync(items, items[0], null, "Playlist partagée");
    }

    void OpenMine(Playlist p)
    {
        KindPanel.Visibility = Visibility.Collapsed;
        var items = new ObservableCollection<VideoItem>(p.Items.Select(e => e.ToItem()));
        foreach (var v in items) _ = v.LoadImageAsync();
        _openMine = p;
        ShowList(items, "mine", MineHeader(p), p.Name, null,
            "Cette playlist est vide.\n\nPendant une vidéo, cliquez sur « Playlist » sous le lecteur pour l'ajouter ici.");
        Action("", "Mes playlists", ShowMineIndex);
        Action("", "Tout lire", () => _ = PlayAllAsync(shuffle: false), primary: true);
        Action("", "Aléatoire", () => _ = PlayAllAsync(shuffle: true));
        var dlMine = Action("", "Télécharger tout", () => { });
        dlMine.Click += (_, _) => DownloadAllMenu(dlMine, ShownVideos(items, null), p.Name);
        var share = Action("", "Partager", () => { });
        share.Click += (_, _) => SharePlaylist(p, share);
        Action("", "Renommer", () =>
        {
            var name = Prompt("Renommer la playlist", "Nouveau nom :", p.Name);
            if (name == null || name.Trim() == p.Name) return;
            p.Name = "";   // pour ne pas se compter soi-même
            p.Name = Playlists.UniqueName(name);
            Playlists.Save();
            if (ReferenceEquals(_queue, items)) { _queueName = p.Name; UpdateQueueUi(); }
            _shownName = p.Name;
            ResultsHeader.Text = MineHeader(p);
        });
        Action("", "Effacer la playlist", () => DeleteMine(p));
    }

    void DeleteMine_Click(object s, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((s as FrameworkElement)?.Tag is VideoItem { Tag: Playlist p }) DeleteMine(p);
    }

    /// <summary>Efface une de mes playlists, après confirmation.</summary>
    void DeleteMine(Playlist p)
    {
        if (MessageBox.Show(this, $"Effacer la playlist « {p.Name} » ?\n\nLes vidéos restent sur YouTube ; seule la liste est effacée.",
                "Effacer la playlist", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Playlists.All.Remove(p);
        Playlists.Save();
        if (ReferenceEquals(_openMine, p)) _openMine = null;
        ShowMineIndex();
        ShowToast($"Playlist « {p.Name} » effacée");
    }

    static string MineHeader(Playlist p) =>
        p.Name + "  ·  " + (p.Items.Count switch { 0 => "vide", 1 => "1 vidéo", var n => $"{n} vidéos" });

    /// <summary>Ajoute des vidéos à une de mes playlists et met l'affichage à jour.</summary>
    void AddTo(Playlist p, IList<VideoItem> videos)
    {
        var before = p.Items.Count;
        var n = Playlists.Add(p, videos);
        if (_view == "mine" && ReferenceEquals(_openMine, p))
        {
            foreach (var e in p.Items.Skip(before))
            {
                var it = e.ToItem();
                _ = it.LoadImageAsync();
                _shown.Add(it);
            }
            ResultsHeader.Text = MineHeader(p);
            UpdateQueueUi();
        }
        else if (_view == "mine-index") ShowMineIndex();
        ShowToast(n == 0 ? $"Déjà dans « {p.Name} »"
                 : videos.Count == 1 ? $"Ajoutée à « {p.Name} »" : $"{n} vidéos ajoutées à « {p.Name} »");
    }

    /// <summary>Menu « ajouter à… » : mes playlists + « Nouvelle playlist… ».</summary>
    List<MenuItem> AddMenuItems(Func<IList<VideoItem>> videos)
    {
        var list = new List<MenuItem>();
        foreach (var p in Playlists.All)
        {
            var mi = new MenuItem { Header = p.Name, Padding = new Thickness(6, 5, 6, 5) };
            mi.Click += (_, _) => AddTo(p, videos());
            list.Add(mi);
        }
        var create = new MenuItem { Header = "Nouvelle playlist…", FontWeight = FontWeights.SemiBold, Padding = new Thickness(6, 5, 6, 5) };
        create.Click += (_, _) =>
        {
            var name = Prompt("Nouvelle playlist", "Nom de la playlist :", "Ma playlist");
            if (name == null) return;
            AddTo(Playlists.Create(name), videos());
        };
        list.Add(create);
        return list;
    }

    VideoItem? CurrentVideo()
    {
        if (_currentId == null) return null;
        if (_info != null && _info.Id.Value == _currentId) return Yt.Item(_info);
        if (_qItem?.Id == _currentId) return _qItem;
        return _shown.FirstOrDefault(v => v.Id == _currentId)
               ?? new VideoItem { Id = _currentId, Title = _currentTitle ?? TitleText.Text, Author = "" };
    }

    void AddToPlaylist_Click(object s, RoutedEventArgs e)
    {
        if (CurrentVideo() is not { } v) return;
        var menu = new ContextMenu { PlacementTarget = AddButton, Placement = PlacementMode.Bottom, FontSize = 14 };
        menu.Items.Add(new MenuItem { Header = "Ajouter à :", IsEnabled = false });
        foreach (var mi in AddMenuItems(() => new[] { v })) menu.Items.Add(mi);
        menu.IsOpen = true;
    }

    // ----- Clic droit sur la liste -----

    void Results_RightClick(object s, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Results, (DependencyObject)e.OriginalSource) is not ListBoxItem c
            || c.DataContext is not VideoItem v) return;
        e.Handled = true;   // ne pas sélectionner (cela lancerait la vidéo)
        var menu = new ContextMenu { PlacementTarget = c, FontSize = 14 };
        MenuItem Item(string text, Action a, bool enabled = true)
        {
            var mi = new MenuItem { Header = text, IsEnabled = enabled, Padding = new Thickness(6, 5, 6, 5) };
            mi.Click += (_, _) => a();
            menu.Items.Add(mi);
            return mi;
        }
        switch (v.Kind)
        {
            case "video":
                Item("Lire", () => Results.SelectedItem = v);
                var add = new MenuItem { Header = "Ajouter à une playlist", Padding = new Thickness(6, 5, 6, 5) };
                foreach (var mi in AddMenuItems(() => new[] { v })) add.Items.Add(mi);
                menu.Items.Add(add);
                if (_view == "mine" && _openMine is { } p)
                {
                    menu.Items.Add(new Separator());
                    var i = _shown.IndexOf(v);
                    Item("Monter", () => MoveInMine(p, v, -1), i > 0);
                    Item("Descendre", () => MoveInMine(p, v, +1), i < _shown.Count - 1);
                    Item("Retirer de la playlist", () => RemoveFromMine(p, v));
                }
                menu.Items.Add(new Separator());
                Item("Copier le lien", () => Clipboard.SetText("https://www.youtube.com/watch?v=" + v.Id));
                break;
            case "yt":
                Item("Ouvrir la playlist", () => _ = OpenYtPlaylistAsync(v.Id, autoplay: false, startId: null));
                Item("Tout lire", () => _ = OpenYtPlaylistAsync(v.Id, autoplay: true, startId: null));
                Item("Télécharger toute la playlist…", () => DownloadAllMenu(c, async () =>
                {
                    ShowToast("Lecture de toute la playlist…");
                    var all = new ObservableCollection<VideoItem>();
                    await LoadAllAsync(all, Yt.Pager(Yt.Client.Playlists.GetVideosAsync(v.Id), x => Yt.Item(x)));
                    return all.ToList();
                }, v.Title));
                Item("Copier le lien", () => Clipboard.SetText("https://www.youtube.com/playlist?list=" + v.Id));
                break;
            case "mine":
                var pl = (Playlist)v.Tag!;
                Item("Ouvrir", () => OpenMine(pl));
                Item("Tout lire", () => { OpenMine(pl); _ = PlayAllAsync(shuffle: false); }, pl.Items.Count > 0);
                menu.Items.Add(new Separator());
                Item("Partager…", () => SharePlaylist(pl, c), pl.Items.Count > 0);
                Item("Sauvegarder dans un fichier…", () => ExportFile(new[] { pl }, pl.Name));
                Item("Télécharger toute la playlist…", () => DownloadAllMenu(c, () => Task.FromResult(pl.Items.Select(e => e.ToItem()).ToList()), pl.Name), pl.Items.Count > 0);
                menu.Items.Add(new Separator());
                Item("Effacer la playlist…", () => DeleteMine(pl));
                break;
        }
        menu.IsOpen = true;
    }

    void Results_KeyDown(object s, KeyEventArgs e)
    {
        // Suppr : effacer la playlist qui a le focus, ou retirer de la playlist la vidéo qui a le focus
        if (e.Key == Key.Delete && Keyboard.FocusedElement is ListBoxItem { DataContext: VideoItem { Tag: Playlist mine } })
        {
            e.Handled = true;
            DeleteMine(mine);
            return;
        }
        if (e.Key != Key.Delete || _view != "mine" || _openMine is not { } p) return;
        if (Keyboard.FocusedElement is ListBoxItem { DataContext: VideoItem v }) { RemoveFromMine(p, v); e.Handled = true; }
    }

    void MoveInMine(Playlist p, VideoItem v, int delta)
    {
        int i = _shown.IndexOf(v), j = i + delta;
        if (i < 0 || j < 0 || j >= _shown.Count) return;
        _shown.Move(i, j);
        var e = p.Items[i];
        p.Items.RemoveAt(i);
        p.Items.Insert(j, e);
        Playlists.Save();
        UpdateQueueUi();
    }

    void RemoveFromMine(Playlist p, VideoItem v)
    {
        var i = _shown.IndexOf(v);
        if (i < 0) return;
        _shown.RemoveAt(i);
        p.Items.RemoveAll(e => e.Id == v.Id);
        Playlists.Save();
        ResultsHeader.Text = MineHeader(p);
        if (ReferenceEquals(_qItem, v)) _qItem = null;
        UpdateQueueUi();
        ShowToast($"Retirée de « {p.Name} »");
    }

    // ---------- File de lecture ----------

    async Task PlayAllAsync(bool shuffle)
    {
        var items = _shown;
        if (_view == "yt" && shuffle) await LoadAllAsync(items, _more);
        var videos = items.Where(v => !v.IsList).ToList();
        if (videos.Count == 0) return;
        _shuffle = shuffle;
        await StartQueueAsync(items, shuffle ? videos[_rnd.Next(videos.Count)] : videos[0],
            _view == "yt" ? _more : null, _shownName);
    }

    async Task StartQueueAsync(ObservableCollection<VideoItem> items, VideoItem first,
        Func<int, Task<List<VideoItem>>>? more, string name)
    {
        if (!ReferenceEquals(_queue, items)) { _played.Clear(); _history.Clear(); }
        _queue = items;
        _queueMore = more;
        _queueName = name;
        await PlayQueueItemAsync(first, remember: true);
    }

    async Task PlayQueueItemAsync(VideoItem v, bool remember)
    {
        if (remember && _qItem != null && !ReferenceEquals(_qItem, v)) _history.Push(_qItem);
        _qItem = v;
        _played.Add(v.Id);
        UpdateQueueUi();
        if (ReferenceEquals(_shown, _queue))
        {
            _suppressSel = true;
            Results.SelectedItem = v;
            Results.ScrollIntoView(v);
            _suppressSel = false;
        }
        _advancing = true;
        try { await PlayAsync(v.Id, v.Title); }
        finally { _advancing = false; }
    }

    void ClearQueue()
    {
        _queue = null;
        _queueMore = null;
        _qItem = null;
        _played.Clear();
        _history.Clear();
        UpdateQueueUi();
    }

    async void Next_Click(object s, RoutedEventArgs e) => await NextAsync(auto: false);
    async void Prev_Click(object s, RoutedEventArgs e) => await PrevAsync();

    async Task NextAsync(bool auto)
    {
        var q = _queue;
        if (q == null) return;
        if (auto && _repeat == 2 && _qItem != null) { await PlayQueueItemAsync(_qItem, remember: false); return; }
        VideoItem? next = null;
        if (_shuffle)
        {
            if (_queueMore != null) await LoadAllAsync(q, _queueMore);
            var left = q.Where(v => !v.IsList && !_played.Contains(v.Id)).ToList();
            if (left.Count == 0 && (_repeat == 1 || !auto))
            {
                _played.Clear();
                left = q.Where(v => !v.IsList && v.Id != _qItem?.Id).ToList();
            }
            if (left.Count > 0) next = left[_rnd.Next(left.Count)];
        }
        else
        {
            var i = _qItem == null ? -1 : q.IndexOf(_qItem);
            if (i + 1 >= q.Count && _queueMore != null)
                foreach (var v in await _queueMore(50)) q.Add(v);
            if (i + 1 < q.Count) next = q[i + 1];
            else if (_repeat == 1 || !auto) next = q.FirstOrDefault(v => !v.IsList);
        }
        if (next == null)
        {
            ShowMessage($"Fin de la playlist « {_queueName} ».\n\nCliquez sur « Tout lire » pour la relancer.");
            return;
        }
        await PlayQueueItemAsync(next, remember: true);
    }

    async Task PrevAsync()
    {
        var q = _queue;
        if (q == null) return;
        // Plus de 5 s de lecture : revenir au début de la vidéo
        var pos = CastSession.Active ? CastSession.Position * 1000 : _mp.Time;
        if (pos > 5000 && _currentId != null)
        {
            if (CastSession.Active) await CastSession.SeekAsync(0);
            else _mp.Time = 0;
            return;
        }
        VideoItem? prev = null;
        while (_history.Count > 0 && prev == null)
        {
            var h = _history.Pop();
            if (q.Contains(h)) prev = h;
        }
        if (prev == null)
        {
            var i = _qItem == null ? 0 : q.IndexOf(_qItem);
            prev = i > 0 ? q[i - 1] : q.LastOrDefault(v => !v.IsList);
        }
        if (prev != null) await PlayQueueItemAsync(prev, remember: false);
    }

    void Shuffle_Click(object s, RoutedEventArgs e)
    {
        _shuffle = !_shuffle;
        if (_shuffle) _played.Clear();
        if (_qItem != null) _played.Add(_qItem.Id);
        UpdateQueueUi();
        ShowToast(_shuffle ? "Lecture aléatoire" : "Lecture dans l'ordre");
    }

    void Repeat_Click(object s, RoutedEventArgs e)
    {
        _repeat = (_repeat + 1) % 3;
        UpdateQueueUi();
        ShowToast(_repeat switch { 1 => "Répéter toute la playlist", 2 => "Répéter cette vidéo", _ => "Ne pas répéter" });
    }

    void UpdateQueueUi()
    {
        var on = _queue != null;
        var vis = on ? Visibility.Visible : Visibility.Collapsed;
        PrevButton.Visibility = NextButton.Visibility = ShuffleButton.Visibility = RepeatButton.Visibility = vis;
        QueueText.Visibility = vis;
        if (!on) return;
        var videos = _queue!.Where(v => !v.IsList).ToList();
        var i = _qItem == null ? -1 : videos.IndexOf(_qItem);
        QueueText.Text = $"Playlist « {_queueName} »  ·  " + (i >= 0 ? $"{i + 1} / {videos.Count}" : $"{videos.Count} vidéos")                         + (_shuffle ? "  ·  aléatoire" : "") + (_repeat == 1 ? "  ·  en boucle" : _repeat == 2 ? "  ·  répète la vidéo" : "");
        var active = (Brush)FindResource("Accent");
        var off = new SolidColorBrush(Color.FromRgb(0x8A, 0x7F, 0x79));
        ShuffleButton.Foreground = _shuffle ? active : off;
        ShuffleButton.ToolTip = "Lecture aléatoire : " + (_shuffle ? "oui" : "non");
        RepeatButton.Foreground = _repeat > 0 ? active : off;
        RepeatButton.Content = _repeat == 2 ? "" : "";
        RepeatButton.ToolTip = "Répéter : " + (_repeat switch { 1 => "toute la playlist", 2 => "cette vidéo", _ => "non" });
    }

    /// <summary>Repère la vidéo en cours dans la liste affichée.</summary>
    void MarkPlaying()
    {
        foreach (var v in _shown) v.Playing = !v.IsList && v.Id == _currentId
                                             && (_qItem == null || !ReferenceEquals(_shown, _queue) || ReferenceEquals(v, _qItem));
    }

    // ---------- Petits outils ----------

    DispatcherTimer? _toastTimer;

    void ShowToast(string text)
    {
        ToastText.Text = text;
        Toast.Visibility = Visibility.Visible;
        _toastTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.8) };
        _toastTimer.Stop();
        _toastTimer.Tick -= HideToast;
        _toastTimer.Tick += HideToast;
        _toastTimer.Start();
    }

    void HideToast(object? s, EventArgs e) { _toastTimer?.Stop(); Toast.Visibility = Visibility.Collapsed; }

    /// <summary>Petite fenêtre pour saisir un nom. Renvoie null si annulé.</summary>
    string? Prompt(string title, string label, string value)
    {
        var box = new TextBox { Text = value, FontSize = 15, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 6, 0, 16) };
        var ok = new Button { Content = "OK", Style = (Style)FindResource("Btn"), IsDefault = true, MinWidth = 90 };
        var cancel = new Button { Content = "Annuler", Style = (Style)FindResource("Ghost"), IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(cancel); buttons.Children.Add(ok);
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 14, Foreground = (Brush)FindResource("Ink") });
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        var w = new Window
        {
            Title = title + " — RV Tube", Owner = this, Width = 440, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brushes.White, Content = panel, FontFamily = FontFamily, ShowInTaskbar = false,
        };
        ok.Click += (_, _) => { if (box.Text.Trim().Length > 0) w.DialogResult = true; };
        w.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return w.ShowDialog() == true ? box.Text.Trim() : null;
    }
}
