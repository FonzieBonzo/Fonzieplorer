using System.Text.Json;

namespace Fonzieplorer;

/// <summary>Recente paden en favorieten, opgeslagen in %AppData%\Fonzieplorer\settings.json.</summary>
public static class Settings
{
    public sealed class Data
    {
        public List<string> Recent { get; set; } = new();
        public List<string> Favorites { get; set; } = new();
        public List<string> Tabs { get; set; } = new();
        public int SelectedTab { get; set; }
        public bool DarkMode { get; set; } = true;
        public bool PreviewVisible { get; set; }
        /// <summary>Details panel ("Info") under the file list.</summary>
        public bool DetailsVisible { get; set; }
        /// <summary>The CMD, PowerShell and "As admin" buttons in the command bar.</summary>
        public bool ShowShellButtons { get; set; } = true;
        /// <summary>Details view: a popup with a large picture when the mouse rests on a file.</summary>
        public bool HoverPreview { get; set; } = true;
        public List<string> HiddenColumns { get; set; } = new() { "Created" };
        public Dictionary<string, double> ColumnWidths { get; set; } = new();
        public int ViewMode { get; set; }
        public string StartFolder { get; set; } = "";
        public int NewTabMode { get; set; }
        public bool RestoreTabs { get; set; } = true;
        public bool ShowHiddenDefault { get; set; }
        public double FontSize { get; set; } = 12;
        public bool DualPane { get; set; }
        public string SecondaryPath { get; set; } = "";
        public List<RemoteProfile> Remotes { get; set; } = new();
        /// <summary>Program used to open files from any FTP/SFTP server: "" = Windows default, "npp", "vscode", or the path of an .exe.</summary>
        public string RemoteEditor { get; set; } = "";
        /// <summary>Look on the website for a newer version (at most every 2 hours, in the background).</summary>
        public bool CheckUpdates { get; set; } = true;
        /// <summary>Public address of the folder with Fonzieplorer-Setup.zip and Fonzieplorer-Setup.version.txt.</summary>
        public string UpdateUrl { get; set; } = "https://easyfactuur.com/fonzieplorer/";
        /// <summary>When the website was last asked (UTC); the update button of an earlier check stays visible after a restart.</summary>
        public DateTime LastUpdateCheck { get; set; }
        public string PendingUpdateStamp { get; set; } = "";
        public string PendingUpdateSha { get; set; } = "";
    }

    private static readonly string FilePath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Fonzieplorer", "settings.json");

    private static Data _data = Load();

    public static IReadOnlyList<string> Recent => _data.Recent;
    public static IReadOnlyList<string> Favorites => _data.Favorites;
    public static event Action? FavoritesChanged;

    public static Data Current => _data;

    /// <summary>Replace all settings (used by import).</summary>
    public static void Replace(Data data) { _data = data; Save(); FavoritesChanged?.Invoke(); }
    public static void Update(Action<Data> change) { change(_data); Save(); }

    public static event Action? ColumnsChanged;
    public static bool IsColumnVisible(string key) => !_data.HiddenColumns.Contains(key);
    public static void SetColumnVisible(string key, bool visible)
    {
        _data.HiddenColumns.Remove(key);
        if (!visible) _data.HiddenColumns.Add(key);
        Save();
        ColumnsChanged?.Invoke();
    }
    public static double ColumnWidth(string key, double def) => _data.ColumnWidths.TryGetValue(key, out var w) && w > 20 ? w : def;
    public static void SetColumnWidths(Dictionary<string, double> widths)
    {
        foreach (var (k, v) in widths) if (v > 20) _data.ColumnWidths[k] = v;
        Save();
    }
    public static int ViewMode => _data.ViewMode;
    public static void SetViewMode(int m) { _data.ViewMode = m; Save(); }

    public static bool PreviewVisible => _data.PreviewVisible;
    public static void SetPreviewVisible(bool on) { _data.PreviewVisible = on; Save(); }

    public static bool DarkMode => _data.DarkMode;
    public static void SetDarkMode(bool dark) { _data.DarkMode = dark; Save(); }

    public static IReadOnlyList<string> SavedTabs => _data.Tabs;
    public static int SavedSelectedTab => _data.SelectedTab;

    public static void SaveTabs(IEnumerable<string> paths, int selected)
    {
        _data.Tabs = paths.ToList();
        _data.SelectedTab = selected;
        Save();
    }

    private static Data Load()
    {
        try
        {
            // settings from the old program name (Fonzieplorder) are carried over once
            string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Fonzie" + "plorder", "settings.json");
            if (!File.Exists(FilePath) && File.Exists(old))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.Copy(old, FilePath);
            }
        }
        catch { }
        try
        {
            if (File.Exists(FilePath))
            {
                var d = JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath)) ?? new Data();
                // the editor used to be chosen per connection: carry the first choice over to the global setting
                if (d.RemoteEditor == "") d.RemoteEditor = d.Remotes.Select(r => r.Editor).FirstOrDefault(e => !string.IsNullOrEmpty(e)) ?? "";
                return d;
            }
        }
        catch { }
        return new Data();
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_data, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private static string Clean(string p) => p.Length > 3 ? p.TrimEnd('\\') : p;

    /// <summary>Zet pad bovenaan; geen dubbelen (hoofdletterongevoelig); maximaal 10.</summary>
    public static void AddRecent(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        path = Clean(path);
        _data.Recent.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        _data.Recent.Insert(0, path);
        if (_data.Recent.Count > 10) _data.Recent.RemoveRange(10, _data.Recent.Count - 10);
        Save();
    }

    public static bool IsFavorite(string path) =>
        path != "" && _data.Favorites.Any(p => string.Equals(p, Clean(path), StringComparison.OrdinalIgnoreCase));

    public static void AddFavorite(string path)
    {
        if (path == "" || IsFavorite(path)) return;
        _data.Favorites.Add(Clean(path));
        Save();
        FavoritesChanged?.Invoke();
    }

    public static void RemoveFavorite(string path)
    {
        if (_data.Favorites.RemoveAll(p => string.Equals(p, Clean(path), StringComparison.OrdinalIgnoreCase)) > 0)
        {
            Save();
            FavoritesChanged?.Invoke();
        }
    }

    public static void ToggleFavorite(string path)
    {
        if (IsFavorite(path)) RemoveFavorite(path); else AddFavorite(path);
    }
}
