using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Media;

namespace Isle.Core;

/// <summary>
/// The file shelf: files dropped on the island, kept handy until they're dragged out somewhere
/// else. It holds the files' locations, not copies, so nothing is duplicated; files that are
/// moved or deleted drop off. Saved in %AppData%\Isle\shelf.json. UI thread.
/// </summary>
public static class Shelf
{
    const int Max = 60;
    static readonly List<string> _items = new();
    static readonly Dictionary<string, ImageSource?> Icons = new(StringComparer.OrdinalIgnoreCase);
    static bool _loaded;

    public static IReadOnlyList<string> Items
    {
        get
        {
            Load();
            return _items;
        }
    }

    public static event Action? Changed;

    static string FilePath => Path.Combine(Paths.DataDir, "shelf.json");

    static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    public static void Load()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(FilePath)) return;
            var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(FilePath)) ?? new();
            _items.AddRange(list.Where(p => !string.IsNullOrWhiteSpace(p) && Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase).Take(Max));
        }
        catch (Exception ex)
        {
            Log.Error("shelf load", ex);
        }
    }

    static void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(_items)); }
        catch (Exception ex) { Log.Error("shelf save", ex); }
    }

    /// <summary>Adds files and folders (newest first). Returns how many were new.</summary>
    public static int Add(IEnumerable<string> paths)
    {
        Load();
        int added = 0;
        foreach (var p in paths.Reverse())
        {
            if (string.IsNullOrWhiteSpace(p) || !Exists(p)) continue;
            int at = _items.FindIndex(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase));
            if (at >= 0) _items.RemoveAt(at);
            else added++;
            _items.Insert(0, p);
        }
        while (_items.Count > Max) _items.RemoveAt(_items.Count - 1);
        Save();
        Changed?.Invoke();
        return added;
    }

    public static void Remove(IEnumerable<string> paths)
    {
        Load();
        var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        if (_items.RemoveAll(set.Contains) == 0) return;
        Save();
        Changed?.Invoke();
    }

    public static void Clear()
    {
        Load();
        if (_items.Count == 0) return;
        _items.Clear();
        Save();
        Changed?.Invoke();
    }

    /// <summary>Drops files that were moved or deleted since. Call before showing the shelf.</summary>
    public static void Prune()
    {
        Load();
        if (_items.RemoveAll(p => !Exists(p)) == 0) return;
        Save();
        Changed?.Invoke();
    }

    /// <summary>Explorer's thumbnail (pictures, videos) or icon for a shelf item. Cached.</summary>
    public static ImageSource? Icon(string path)
    {
        if (Icons.TryGetValue(path, out var img)) return img;
        img = AppIdentity.FileImage(path, 96) ?? AppIdentity.FileImage(path, 96, iconOnly: true);
        if (Icons.Count > 200) Icons.Clear();
        return Icons[path] = img;
    }

    public static string DisplayName(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\', '/'));
        return string.IsNullOrEmpty(name) ? path : name;
    }
}
