using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Newtonsoft.Json;

namespace JFSI_MissingMusic_Downloader;

/// <summary>
///     After each run, collects what actually changed in tracks/ into MissingJsons/runs/RunN/ (same Artist/Album/Song
///     layout, so it can be dropped straight onto the Jellyfin library) plus RunN_changes.txt listing what was added,
///     changed, moved and removed. tracks/ stays the full, current library; the first run records the whole collection
///     as Run1. mp3s in a run folder are hard links (no extra disk space; they keep the content of that run even if
///     tracks/ later changes), everything else is a small copy.
/// </summary>
internal static class Changes
{
    private static readonly string[] Tracked = [".mp3", ".lrc", ".txt", ".jpg", ".m3u"];

    private class State
    {
        public int Run { get; set; }
        public Dictionary<string, string> Files { get; set; } = new(StringComparer.Ordinal);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int link(string oldpath, string newpath);

    public static void Run(string saveLocation)
    {
        var runs = Program.DataDir + "runs/";
        Directory.CreateDirectory(runs);
        var statePath = runs + "state.json";
        State? old = null;
        try { if (File.Exists(statePath)) old = JsonConvert.DeserializeObject<State>(File.ReadAllText(statePath)); }
        catch { /* treated as a first run */ }

        var now = Scan(saveLocation);
        Console.WriteLine();

        if (old == null || old.Run == 0)
        {
            var dir = runs + "Run1/";
            Directory.CreateDirectory(dir);
            Populate(saveLocation, dir, now.Keys);
            File.WriteAllLines(runs + "Run1_changes.txt",
                [$"Run1 {DateTime.Now:yyyy-MM-dd HH:mm}: the whole collection as it stood ({now.Count} files)"]);
            Save(statePath, new State { Run = 1, Files = now });
            Console.WriteLine("Run1 recorded: the whole collection ({0} files) is in {1}", now.Count, dir);
            return;
        }

        var before = old.Files;
        var added = now.Keys.Where(k => !before.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        var removed = before.Keys.Where(k => !now.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        var changed = now.Keys.Where(k => before.TryGetValue(k, out var v) && v != now[k]).OrderBy(k => k, StringComparer.Ordinal).ToList();

        // A file that disappeared from one path and appeared, identical, at another was moved.
        var moved = new List<(string From, string To)>();
        var byValue = removed.GroupBy(r => before[r]).ToDictionary(g => g.Key, g => new Queue<string>(g));
        foreach (var a in added.ToList())
            if (byValue.TryGetValue(now[a], out var q) && q.Count > 0)
            {
                moved.Add((q.Dequeue(), a));
                added.Remove(a);
            }
        var movedFrom = moved.Select(m => m.From).ToHashSet();
        removed = removed.Where(r => !movedFrom.Contains(r)).ToList();

        if (added.Count + removed.Count + changed.Count + moved.Count == 0)
        {
            Console.WriteLine("No changes since Run{0}: no new run folder", old.Run);
            return;
        }

        var run = old.Run + 1;
        var folder = runs + "Run" + run + "/";
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        Populate(saveLocation, folder, added.Concat(changed).Concat(moved.Select(m => m.To)));

        var report = new List<string> { $"Run{run} {DateTime.Now:yyyy-MM-dd HH:mm}  (compared with Run{old.Run})", "" };
        void Section(string title, IEnumerable<string> items, string hint)
        {
            var list = items.ToList();
            if (list.Count == 0) return;
            report.Add($"{title} ({list.Count}) {hint}");
            report.AddRange(list.Select(i => "  " + i));
            report.Add("");
        }

        Section("ADDED", added, "- in the Run" + run + " folder");
        Section("CHANGED", changed, "- re-tagged / new lyrics or cover; in the Run" + run + " folder, replace the old file");
        Section("MOVED", moved.Select(m => m.From + "  ->  " + m.To), "- in the Run" + run + " folder at the new path; delete the old path");
        Section("REMOVED", removed, "- delete these from Jellyfin's library");
        File.WriteAllLines(runs + "Run" + run + "_changes.txt", report);
        Save(statePath, new State { Run = run, Files = now });

        int Songs(IEnumerable<string> l) => l.Count(x => x.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase));
        Console.WriteLine("Run{0}: {1} song(s) added, {2} changed, {3} moved, {4} removed (plus lyrics/covers/playlists) -> {5}",
            run, Songs(added), Songs(changed), Songs(moved.Select(m => m.To)), Songs(removed), folder);
    }

    /// <summary>Tracked files under tracks/ -> a fingerprint (size + time for mp3s, content hash for the small files).</summary>
    private static Dictionary<string, string> Scan(string saveLocation)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(saveLocation, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(saveLocation, path).Replace('\\', '/');
            var ext = Path.GetExtension(rel).ToLowerInvariant();
            if (!Tracked.Contains(ext) || rel.Split('/').Any(p => p.StartsWith('.'))) continue;
            if (ext == ".m3u" && rel.Contains('/')) continue; // playlists only live in tracks/ itself
            try
            {
                var info = new FileInfo(path);
                result[rel] = ext == ".mp3"
                    ? info.Length + "|" + new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds()
                    : info.Length + "|" + Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(path)))[..16];
            }
            catch { /* vanished while scanning */ }
        }

        return result;
    }

    private static void Populate(string saveLocation, string target, IEnumerable<string> relatives)
    {
        foreach (var rel in relatives)
        {
            var from = saveLocation + rel;
            var to = target + rel;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                if (rel.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
                {
                    // Tagger replaces mp3s by renaming a new file over them, so a hard link keeps this run's content.
                    if (!OperatingSystem.IsLinux() || link(from, to) != 0) File.Copy(from, to, true);
                }
                else File.Copy(from, to, true);
            }
            catch (Exception e)
            {
                UI.WriteLine("  (could not add {0} to the run folder: {1})", rel, e.Message);
            }
        }
    }

    private static void Save(string path, State state)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonConvert.SerializeObject(state, Formatting.Indented));
        File.Move(tmp, path, true);
    }
}
