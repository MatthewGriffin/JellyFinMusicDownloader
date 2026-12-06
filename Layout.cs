using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace JFSI_MissingMusic_Downloader;

/// <summary>
///     Songs live in tracks/Album Artist/Album/Song.mp3 with the album's cover.jpg beside them: Jellyfin only
///     builds proper albums (and shows their art) when each album has its own folder. Playlists (.m3u) and logs stay in
///     tracks/ itself. Throughout the app a "file name" is the path relative to tracks/, using '/'.
///     Existing flat libraries are only reorganised on request: --organize (preview), --organize --apply, --organize-undo.
/// </summary>
internal static class Layout
{
    // Two of these plus a file name still has to fit comfortably in a Windows path.
    private const int MaxFolderChars = 60;
    private const string CoverName = "cover.jpg";

    private static readonly HashSet<string> Reserved = new(
        new[] { "CON", "PRN", "AUX", "NUL" }.Concat(Enumerable.Range(0, 10).SelectMany(i => new[] { "COM" + i, "LPT" + i })),
        StringComparer.OrdinalIgnoreCase);

    // relative folder ignoring case -> the one spelling in use, so "The Album" and "the album" never become two folders
    private static readonly Dictionary<string, string> Casing = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    // ---------------------------------------------------------------- naming

    public static string FolderName(string value)
    {
        var clean = new string(value.Select(c => c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).Trim();
        if (clean.Length > MaxFolderChars)
        {
            var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(clean)))[..6];
            var cut = MaxFolderChars - 7;
            if (char.IsHighSurrogate(clean[cut - 1])) cut--;
            clean = clean[..cut].TrimEnd() + "~" + hash;
        }

        // Windows refuses a dot or space at the end. A leading dot makes a hidden folder, which scanners skip.
        clean = clean.Trim('.', ' ');
        if (clean.Length == 0) return "Unknown";
        return Reserved.Contains(clean.Split('.')[0].TrimEnd()) ? "_" + clean : clean;
    }

    /// <summary>"Album Artist/Album" for a track, from the same values Tagger writes into the file.</summary>
    public static string AlbumFolder(TrackObj t)
    {
        var source = string.IsNullOrWhiteSpace(t.album_artist) ? t.artist : t.album_artist;
        var artist = source.Split(',').Select(a => a.Trim()).FirstOrDefault(a => a.Length > 0) ?? "";
        lock (Gate)
        {
            var parent = Canonical(FolderName(artist));
            return Canonical(parent + "/" + FolderName(t.album));
        }
    }

    private static string Canonical(string relative)
    {
        if (Casing.TryGetValue(relative, out var known)) return known;
        Casing[relative] = relative;
        return relative;
    }

    /// <summary>Remember the spelling of the folders that already exist.</summary>
    public static void Init(string saveLocation)
    {
        lock (Gate)
        {
            Casing.Clear();
            foreach (var artist in Directory.GetDirectories(saveLocation).OrderBy(d => d, StringComparer.Ordinal))
            {
                var a = Canonical(Path.GetFileName(artist));
                foreach (var album in Directory.GetDirectories(artist).OrderBy(d => d, StringComparer.Ordinal))
                    Canonical(a + "/" + Path.GetFileName(album));
            }
        }
    }

    /// <summary>The relative folder of a relative path ("" for a file loose in tracks/).</summary>
    public static string FolderOf(string relative)
    {
        var slash = relative.LastIndexOf('/');
        return slash < 0 ? "" : relative[..slash];
    }

    public static string Join(string folder, string name) => folder.Length == 0 ? name : folder + "/" + name;

    /// <summary>Every mp3 under tracks/, as relative paths.</summary>
    public static List<string> Mp3s(string saveLocation) =>
        Directory.GetFiles(saveLocation, "*.mp3", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(saveLocation, f).Replace('\\', '/'))
            .ToList();

    // ---------------------------------------------------------------- covers and folders

    /// <summary>Put cover.jpg in an album folder. Never in tracks/ itself or an artist folder (that would be artist art).</summary>
    /// <returns>true if a cover was newly created.</returns>
    public static bool WriteCover(string saveLocation, string folder, string artFile, bool overwrite)
    {
        if (folder.Count(c => c == '/') != 1) return false;
        var target = saveLocation + folder + "/" + CoverName;
        lock (Gate)
        {
            var existed = File.Exists(target);
            if (existed && !overwrite) return false;
            File.Copy(artFile, target, true);
            return !existed;
        }
    }

    /// <summary>Use the picture embedded in an mp3 as its album folder's cover.jpg (when there is none yet).</summary>
    private static bool ExtractCover(string saveLocation, string relative)
    {
        var folder = FolderOf(relative);
        var target = saveLocation + folder + "/" + CoverName;
        if (folder.Count(c => c == '/') != 1 || File.Exists(target)) return false;
        try
        {
            var psi = new ProcessStartInfo { FileName = "ffmpeg", RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "-v", "error", "-n", "-i", saveLocation + relative, "-map", "0:v:0", "-c", "copy", "-frames:v", "1", "-update", "1", "-f", "image2", target })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return false;
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode == 0 && File.Exists(target)) return true;
            if (File.Exists(target)) File.Delete(target); // half written
            return false;
        }
        catch
        {
            return false; // no ffmpeg or no embedded picture
        }
    }

    /// <summary>
    ///     After a file left <paramref name="relative" />: delete its album and artist folders if nothing but our
    ///     cover.jpg remains in them.
    /// </summary>
    public static void RemoveEmptyFolders(string saveLocation, string relative)
    {
        for (var folder = FolderOf(relative); folder.Length > 0; folder = FolderOf(folder))
        {
            var path = saveLocation + folder;
            if (!Directory.Exists(path)) continue;
            var left = Directory.GetFileSystemEntries(path);
            if (left.Any(e => Path.GetFileName(e) != CoverName || Directory.Exists(e))) return;
            foreach (var f in left) File.Delete(f);
            Directory.Delete(path);
        }
    }

    // ---------------------------------------------------------------- reorganising an existing library

    private sealed class Journal
    {
        public List<Step> moves { get; set; } = [];
        public List<string> covers { get; set; } = [];
    }

    private sealed record Step(string from, string to);

    private static string DataDir(string saveLocation) => Path.GetFullPath(Path.Combine(saveLocation, ".."));

    /// <summary>Where each file that a Spotify entry uses should be, for those that are not there yet.</summary>
    private static List<Step> Plan(string saveLocation, IEnumerable<PlaylistDef> playlists)
    {
        // The same entry Tagger uses, so the folder always agrees with the file's album tags.
        var entries = Tagger.EntryPerFile(saveLocation, playlists)
            .Select(x => (x.Track, x.File, Folder: AlbumFolder(x.Track)))
            .OrderBy(x => x.File, StringComparer.Ordinal)
            .ToList();

        // Paths in use now are never handed out again, so no move can overwrite or depend on another.
        var taken = Mp3s(saveLocation).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plan = new List<Step>();
        foreach (var x in entries)
        {
            if (Library.IsSongName(x.File, x.Track) && FolderOf(x.File).Equals(x.Folder, StringComparison.OrdinalIgnoreCase)) continue;
            var to = Library.FreePath(Program.TrackKey(x.Track), x.Folder, Library.DefaultFileName(x.Track), taken.Contains);
            taken.Add(to);
            plan.Add(new Step(x.File, to));
        }

        return plan.OrderBy(s => s.to, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <returns>false if nothing could be done safely.</returns>
    public static bool Organize(string saveLocation, IReadOnlyList<PlaylistDef> playlists, bool apply)
    {
        var plan = Plan(saveLocation, playlists);
        var planned = plan.Select(s => s.from).ToHashSet(StringComparer.Ordinal);
        var unclaimed = Mp3s(saveLocation).Where(f => FolderOf(f).Length == 0 && !planned.Contains(f)).ToList();

        var preview = Path.Combine(DataDir(saveLocation), "organize_preview.txt");
        File.WriteAllLines(preview, plan.Select(s => s.from + "  ->  " + s.to)
            .Concat(unclaimed.Select(f => f + "  (in no playlist: not moved)")));

        Console.WriteLine("{0} song(s) to move or rename, in {1} album folder(s)", plan.Count,
            plan.Select(s => FolderOf(s.to)).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        if (unclaimed.Count > 0) Console.WriteLine("{0} loose song(s) are in no playlist and stay where they are", unclaimed.Count);
        Console.WriteLine("Every move is listed in " + preview);

        // Never overwrite anything: check all destinations before touching the first file.
        var clashes = plan.Where(s => File.Exists(saveLocation + s.to))
            .Concat(plan.GroupBy(s => s.to, StringComparer.OrdinalIgnoreCase).SelectMany(g => g.Skip(1)))
            .ToList();
        if (clashes.Count > 0)
        {
            Console.WriteLine("Nothing was moved: these destinations are already taken:");
            foreach (var c in clashes) Console.WriteLine("  " + c.to);
            return false;
        }

        if (!apply)
        {
            foreach (var s in plan.Take(8)) Console.WriteLine("  {0}  ->  {1}", s.from, s.to);
            if (plan.Count > 8) Console.WriteLine("  ... and {0} more", plan.Count - 8);
            Console.WriteLine("PREVIEW ONLY, nothing was moved. Run with --organize --apply to do it.");
            return true;
        }

        if (plan.Count == 0) return true;

        // The journal is written BEFORE the first move, so an interrupted run can still be undone.
        var journalPath = Path.Combine(DataDir(saveLocation), $"organize_journal_{DateTime.Now:yyyyMMdd_HHmmss_fff}.json");
        var journal = new Journal { moves = plan };
        void SaveJournal() => File.WriteAllText(journalPath, JsonConvert.SerializeObject(journal, Formatting.Indented));
        SaveJournal();

        foreach (var s in plan)
        {
            Directory.CreateDirectory(saveLocation + FolderOf(s.to));
            File.Move(saveLocation + s.from, saveLocation + s.to);
            Lyrics.MoveSidecars(saveLocation + s.from, saveLocation + s.to);
            Library.Moved(s.from, s.to);
            RemoveEmptyFolders(saveLocation, s.from);
            if (ExtractCover(saveLocation, s.to))
            {
                journal.covers.Add(FolderOf(s.to) + "/" + CoverName);
                SaveJournal();
            }
        }

        Console.WriteLine("Moved {0} song(s) and created {1} cover.jpg file(s)", plan.Count, journal.covers.Count);
        Console.WriteLine("To reverse this, run with --organize-undo (journal: {0})", journalPath);
        return true;
    }

    /// <summary>Reverse the most recent --organize --apply.</summary>
    public static bool Undo(string saveLocation)
    {
        var journalPath = Directory.GetFiles(DataDir(saveLocation), "organize_journal_*.json")
            .OrderByDescending(f => f, StringComparer.Ordinal).FirstOrDefault();
        if (journalPath == null)
        {
            Console.WriteLine("There is nothing to undo");
            return false;
        }

        var journal = JsonConvert.DeserializeObject<Journal>(File.ReadAllText(journalPath));
        if (journal == null) return false;

        foreach (var cover in journal.covers.Where(c => File.Exists(saveLocation + c))) File.Delete(saveLocation + cover);

        int restored = 0, skipped = 0;
        foreach (var s in journal.moves)
        {
            if (File.Exists(saveLocation + s.from)) continue; // never moved, or already back
            if (!File.Exists(saveLocation + s.to))
            {
                Console.WriteLine("  not found, cannot move back: " + s.to);
                skipped++;
                continue;
            }

            var folder = FolderOf(s.from);
            if (folder.Length > 0) Directory.CreateDirectory(saveLocation + folder);
            File.Move(saveLocation + s.to, saveLocation + s.from);
            Lyrics.MoveSidecars(saveLocation + s.to, saveLocation + s.from);
            Library.Moved(s.to, s.from);
            RemoveEmptyFolders(saveLocation, s.to);
            restored++;
        }

        if (skipped == 0) File.Move(journalPath, journalPath + ".undone");
        Console.WriteLine("Moved {0} song(s) back{1}", restored, skipped > 0 ? $", {skipped} could not be found" : "");
        return skipped == 0;
    }
}
