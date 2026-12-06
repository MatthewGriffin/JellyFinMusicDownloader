using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace JFSI_MissingMusic_Downloader;

/// <summary>
///     Which file holds each track's audio. Rules:
///     - Files are named after the song only. Different songs can share a name, so which file belongs to which Spotify
///       entry is recorded (never guessed from the name).
///     - One copy per YouTube video: if two Spotify entries resolve to the same video, both playlist lines point at the
///       same file (the second entry becomes an alias; nothing is downloaded twice).
///     - Windows-safe names: paths are compared ignoring case, over-long names are shortened, and a second song with
///       the same name in one folder gets " (2)".
///     - Entries that are genuinely different recordings stay separate files with their own playlist lines.
///     The mapping is saved in MissingJsons/file_map.json.
/// </summary>
internal static class Library
{
    private const int MaxNameBytes = 200; // Linux allows 255 bytes per name, Windows 255 characters: stay well inside both

    private static readonly object Gate = new();
    private static string _dir = "";
    private static string _mapPath = "";

    private static readonly Dictionary<string, string> Files = new(StringComparer.Ordinal);             // exact file name -> video key ("" = unknown)
    private static readonly Dictionary<string, string> Owners = new(StringComparer.OrdinalIgnoreCase);  // track key -> file holding its audio
    private static readonly Dictionary<string, string> Reserved = new(StringComparer.OrdinalIgnoreCase); // path of a download in progress -> track key
    private static readonly Dictionary<string, string> OnDisk = new(StringComparer.OrdinalIgnoreCase);  // path ignoring case -> exact relative path on disk
    private static readonly Dictionary<string, string> Tagged = new(StringComparer.Ordinal);            // file name -> what it was tagged with (see Tagger)

    private sealed class MapFile
    {
        public Dictionary<string, string> files { get; set; } = new();
        public Dictionary<string, string> aliases { get; set; } = new();
        public Dictionary<string, string> tagged { get; set; } = new();
    }

    public static int MergedThisRun { get; private set; }

    public static int SharedEntries
    {
        get { lock (Gate) return Owners.Values.GroupBy(v => v, StringComparer.OrdinalIgnoreCase).Sum(g => g.Count() - 1); }
    }

    // ---------------------------------------------------------------- naming

    /// <summary>The key identifying one video, or one trimmed range of it.</summary>
    public static string VideoKey(string videoId, double? start, double? end) =>
        start.HasValue && end.HasValue
            ? string.Format(CultureInfo.InvariantCulture, "{0}@{1:0.###}-{2:0.###}", videoId, start, end)
            : videoId;

    private static readonly HashSet<string> DeviceNames = new(
        new[] { "CON", "PRN", "AUX", "NUL" }.Concat(Enumerable.Range(0, 10).SelectMany(i => new[] { "COM" + i, "LPT" + i })),
        StringComparer.OrdinalIgnoreCase);

    private static string Shorten(string stem)
    {
        if (Encoding.UTF8.GetByteCount(stem) <= MaxNameBytes) return stem;
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(stem)))[..6];
        var cut = stem;
        while (Encoding.UTF8.GetByteCount(cut) > MaxNameBytes - 8) cut = cut[..^1];
        return cut.TrimEnd() + "~" + hash;
    }

    /// <summary>The name a NEW download gets: the cleaned song title only (the artist is in the tags).</summary>
    public static string DefaultFileName(TrackObj t)
    {
        var stem = Shorten(t.name.RemoveChars());
        if (stem.Length == 0) stem = "Unknown";
        if (DeviceNames.Contains(stem)) stem = "_" + stem;
        return stem + ".mp3";
    }

    /// <summary>"Song-Artist.mp3": how files used to be named, and still how orphaned/ tells songs apart.</summary>
    public static string KeyFileName(string trackKey) => Shorten(trackKey) + ".mp3";

    /// <summary>True if the file is already named after the song ("Song.mp3", or "Song (2).mp3").</summary>
    public static bool IsSongName(string fileName, TrackObj t)
    {
        var stem = Regex.Escape(DefaultFileName(t)[..^4]);
        return Regex.IsMatch(Path.GetFileName(fileName), "^" + stem + @"( \(\d+\))?\.mp3$", RegexOptions.IgnoreCase);
    }

    /// <summary>The file that holds this track's audio, or where a new download of it would go.</summary>
    public static string FileNameFor(TrackObj t)
    {
        var key = Program.TrackKey(t);
        lock (Gate)
        {
            if (Owners.TryGetValue(key, out var owned))
            {
                if (OnDisk.TryGetValue(owned, out var actual)) return actual;
                Owners.Remove(key); // the file is gone
            }

            // A file under the old "Song-Artist.mp3" naming can only be this song: record that it is.
            var old = KeyFileName(key);
            var legacy = OnDisk.Values.Where(f => Path.GetFileName(f).Equals(old, StringComparison.OrdinalIgnoreCase) && !IsNamedAfterOwner(f))
                .OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
            if (legacy != null)
            {
                Owners[key] = legacy;
                Save();
                return legacy;
            }

            return FreePath(key, Layout.AlbumFolder(t), DefaultFileName(t), OnDisk.ContainsKey);
        }
    }

    /// <summary>
    ///     True if the file already carries a song-only name for one of its owners ("X-Y.mp3" for the song "X-Y"), so it
    ///     must not be mistaken for the old-style file of artist Y's song X. Keys are "Song-Artist".
    /// </summary>
    private static bool IsNamedAfterOwner(string fileName)
    {
        var stem = Regex.Replace(Path.GetFileNameWithoutExtension(fileName), @" \(\d+\)$", "");
        return KeysOf(fileName).Any(k => k.StartsWith(stem + "-", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>folder/Song.mp3, or "Song (2).mp3" and so on while that path belongs to something else.</summary>
    public static string FreePath(string key, string folder, string name, Func<string, bool> taken)
    {
        lock (Gate)
            for (var i = 1; ; i++)
            {
                var path = Layout.Join(folder, i == 1 ? name : $"{name[..^4]} ({i}).mp3");
                if (!taken(path) && (!Reserved.TryGetValue(path, out var by) || by.Equals(key, StringComparison.OrdinalIgnoreCase)))
                    return path;
            }
    }

    /// <summary>Claim a path for a download, so a same-named song downloading at the same time picks another.</summary>
    public static string Reserve(TrackObj t)
    {
        lock (Gate)
        {
            var path = FileNameFor(t);
            Reserved[path] = Program.TrackKey(t);
            return path;
        }
    }

    public static void Release(string path)
    {
        lock (Gate) Reserved.Remove(path);
    }

    public static bool Exists(TrackObj t) => File.Exists(_dir + FileNameFor(t));

    // ---------------------------------------------------------------- video <-> file

    /// <summary>A file already in the library that holds exactly this video (or trimmed range), or null.</summary>
    public static string? FileForVideo(string videoKey)
    {
        lock (Gate)
            foreach (var kv in Files)
                if (kv.Value == videoKey && File.Exists(_dir + kv.Key))
                    return kv.Key;
        return null;
    }

    public static void Register(TrackObj t, string fileName, string videoKey)
    {
        lock (Gate)
        {
            Files[fileName] = videoKey;
            OnDisk[fileName] = fileName;
            Owners[Program.TrackKey(t)] = fileName;
            Tagged.Remove(fileName); // a fresh download has YouTube's tags until Tagger rewrites them
            Save();
        }
    }

    /// <summary>This Spotify entry's audio is the existing file (same YouTube video): point it there.</summary>
    public static void Alias(TrackObj t, string fileName)
    {
        lock (Gate)
        {
            Owners[Program.TrackKey(t)] = fileName;
            Save();
        }
    }

    /// <summary>A file was moved within the library: carry everything we know about it to the new path.</summary>
    public static void Moved(string from, string to)
    {
        lock (Gate)
        {
            if (Files.Remove(from, out var video)) Files[to] = video;
            if (Tagged.Remove(from, out var tag)) Tagged[to] = tag;
            foreach (var k in KeysOf(from)) Owners[k] = to;
            OnDisk.Remove(from);
            OnDisk[to] = to;
            Save();
        }
    }

    private static List<string> KeysOf(string fileName) =>
        Owners.Where(kv => kv.Value.Equals(fileName, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList();

    /// <summary>The track keys whose audio is this file.</summary>
    public static List<string> TrackKeys(string fileName)
    {
        lock (Gate) return KeysOf(fileName);
    }

    /// <summary>Which song a file is, from the tags this app wrote (used when the map has no record of it).</summary>
    private static string? KeyFromTags(string path)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo { FileName = "ffprobe", RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var a in new[] { "-v", "error", "-show_entries", "format_tags=title,artist,yt_title", "-of", "json", path })
                psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi);
            if (p == null) return null;
            var json = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            var tags = Newtonsoft.Json.Linq.JObject.Parse(json)["format"]?["tags"];
            var title = (string?)tags?["title"];
            var artist = (string?)tags?["artist"];
            // yt_title is only present once Tagger has written Spotify's title and artist
            if (tags?["yt_title"] == null || string.IsNullOrEmpty(title) || string.IsNullOrEmpty(artist)) return null;
            return title.RemoveChars() + "-" + artist.Replace("; ", ", ").RemoveChars();
        }
        catch
        {
            return null;
        }
    }

    private static string VideoKeyOf(string fileName, IEnumerable<string> trackKeys)
    {
        var info = Verifier.Probe(_dir + fileName);
        var m = Regex.Match(info?.Url ?? "", @"v=([\w-]{11})");
        var key = m.Success ? m.Groups[1].Value : "";
        if (key.Length == 0) return key;
        // A range you trimmed yourself is its own thing: never treat it as "the whole video".
        foreach (var track in trackKeys.Append(Path.GetFileNameWithoutExtension(fileName)))
            if (Trims.Get(track) is { Skip: false } e && e.End > e.Start && e.VideoId == key)
                return VideoKey(key, e.Start, e.End);
        return key;
    }

    // ---------------------------------------------------------------- startup

    public static void Init(string saveLocation)
    {
        _dir = saveLocation;
        _mapPath = Path.GetFullPath(Path.Combine(saveLocation, "..", "file_map.json"));
        Layout.Init(saveLocation);

        List<string> toProbe;
        lock (Gate)
        {
            Files.Clear();
            Owners.Clear();
            Reserved.Clear();
            OnDisk.Clear();
            Tagged.Clear();
            try
            {
                if (File.Exists(_mapPath))
                {
                    var map = JsonConvert.DeserializeObject<MapFile>(File.ReadAllText(_mapPath));
                    if (map != null)
                    {
                        foreach (var kv in map.files) Files[kv.Key] = kv.Value;
                        foreach (var kv in map.aliases) Owners[kv.Key] = kv.Value;
                        foreach (var kv in map.tagged) Tagged[kv.Key] = kv.Value;
                    }
                }
            }
            catch
            {
                // a damaged map is rebuilt from the files themselves
            }

            var disk = Layout.Mp3s(saveLocation);
            foreach (var f in disk.OrderBy(f => f, StringComparer.Ordinal)) OnDisk.TryAdd(f, f);

            var onDisk = disk.ToHashSet(StringComparer.Ordinal);
            foreach (var gone in Files.Keys.Where(f => !onDisk.Contains(f)).ToList()) Files.Remove(gone);
            foreach (var gone in Tagged.Keys.Where(f => !onDisk.Contains(f)).ToList()) Tagged.Remove(gone);
            foreach (var stale in Owners.Where(kv => !OnDisk.ContainsKey(kv.Value)).Select(kv => kv.Key).ToList()) Owners.Remove(stale);

            toProbe = disk.Where(f => !Files.ContainsKey(f)).ToList();
        }

        if (toProbe.Count > 0)
        {
            UI.WriteLine("Indexing {0} new file(s) in the library (reading which YouTube video each came from)...", toProbe.Count);
            // First recover which song each unrecorded file is, so its trim (if any) can be found.
            var songs = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
            Parallel.ForEach(toProbe.Where(f => TrackKeys(f).Count == 0), new ParallelOptions { MaxDegreeOfParallelism = 8 }, f =>
            {
                if (KeyFromTags(saveLocation + f) is { } key) songs[f] = key;
            });
            lock (Gate)
                foreach (var kv in songs.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    Owners.TryAdd(kv.Value, kv.Key);

            var found = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
            Parallel.ForEach(toProbe, new ParallelOptions { MaxDegreeOfParallelism = 8 }, f => found[f] = VideoKeyOf(f, TrackKeys(f)));
            lock (Gate)
            {
                foreach (var kv in found) Files[kv.Key] = kv.Value;
                Save();
            }
        }
    }

    // ---------------------------------------------------------------- merging existing duplicates

    /// <summary>
    ///     Files that came from the same YouTube video AND are byte-identical are one recording stored twice. Keep one,
    ///     point every Spotify entry that used the other at it, and move the redundant copy to merged_duplicates/
    ///     (outside the library, so Jellyfin never sees it and nothing is lost).
    /// </summary>
    public static List<string> MergeDuplicates(IEnumerable<TrackObj> tracks)
    {
        var trackList = tracks.ToList();
        foreach (var t in trackList) FileNameFor(t); // records which file each entry uses before any is moved
        var moved = new List<string>();
        var manifest = new List<string>();
        var holding = Path.GetFullPath(Path.Combine(_dir, "..", "merged_duplicates"));

        lock (Gate)
        {
            var sameVideo = Files.Where(kv => kv.Value.Length > 0 && File.Exists(_dir + kv.Key)).GroupBy(kv => kv.Value)
                .Where(g => g.Count() > 1).ToList();

            foreach (var group in sameVideo)
            {
                var identical = group.Select(kv => kv.Key)
                    .GroupBy(f => new FileInfo(_dir + f).Length)
                    .Where(g => g.Count() > 1)
                    .SelectMany(g => g.GroupBy(f => Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(_dir + f)))))
                    .Where(g => g.Count() > 1);

                foreach (var set in identical)
                {
                    var keep = set.OrderByDescending(f => KeysOf(f).Count > 0) // a file a Spotify entry actually uses
                        .ThenBy(f => f.Length)
                        .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(f => f, StringComparer.Ordinal)
                        .First();

                    foreach (var other in set.Where(f => f != keep))
                    {
                        var keys = KeysOf(other);
                        foreach (var k in keys) Owners[k] = keep;
                        var otherName = keys.Count > 0 ? KeyFileName(keys[0]) : Path.GetFileName(other);

                        Directory.CreateDirectory(holding);
                        var dest = Path.Combine(holding, otherName);
                        for (var i = 2; File.Exists(dest); i++) dest = Path.Combine(holding, $"{Path.GetFileNameWithoutExtension(otherName)} ({i}).mp3");
                        File.Move(_dir + other, dest);
                        Lyrics.MoveSidecars(_dir + other, dest);
                        Layout.RemoveEmptyFolders(_dir, other);

                        Files.Remove(other);
                        OnDisk.Remove(other);
                        moved.Add(other);
                        manifest.Add($"{other}  ->  same audio as  {keep}  (YouTube video {group.Key}, byte-identical)");
                    }
                }
            }

            if (moved.Count > 0) Save();
        }

        if (manifest.Count > 0)
            File.AppendAllLines(Path.Combine(holding, "MERGED.txt"), manifest.Select(l => $"{DateTime.Now:yyyy-MM-dd HH:mm}  {l}"));
        MergedThisRun = moved.Count;
        return moved;
    }

    /// <summary>A file left the library (moved to orphaned/): drop everything we knew about it.</summary>
    public static void Forget(string fileName)
    {
        lock (Gate)
        {
            Files.Remove(fileName);
            Tagged.Remove(fileName);
            OnDisk.Remove(fileName);
            foreach (var k in KeysOf(fileName)) Owners.Remove(k);
            Save();
        }
    }

    /// <summary>A file appeared in the library from outside a download (restored from orphaned/): index it.</summary>
    public static void Adopt(TrackObj t, string fileName)
    {
        var videoKey = VideoKeyOf(fileName, [Program.TrackKey(t)]);
        lock (Gate)
        {
            Files[fileName] = videoKey;
            OnDisk[fileName] = fileName;
            Owners[Program.TrackKey(t)] = fileName;
            Tagged.Remove(fileName); // re-tagged at the end of the run against the current Spotify data
            Save();
        }
    }

    // ---------------------------------------------------------------- tagging state

    public static string? TaggedWith(string fileName)
    {
        lock (Gate) return Tagged.GetValueOrDefault(fileName);
    }

    public static void MarkTagged(string fileName, string what)
    {
        lock (Gate)
        {
            Tagged[fileName] = what;
            Save();
        }
    }

    public static int TaggedCount(IEnumerable<string> fileNames)
    {
        lock (Gate) return fileNames.Count(f => Tagged.ContainsKey(f));
    }

    // ---------------------------------------------------------------- persistence

    private static void Save()
    {
        try
        {
            File.WriteAllText(_mapPath, JsonConvert.SerializeObject(new MapFile
            {
                files = new Dictionary<string, string>(Files),
                aliases = new Dictionary<string, string>(Owners), // name kept so older maps still load
                tagged = new Dictionary<string, string>(Tagged)
            }, Formatting.Indented));
        }
        catch
        {
            // the map is a cache: it is rebuilt from the files if it can't be written
        }
    }
}
