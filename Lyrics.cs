using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace JFSI_MissingMusic_Downloader;

/// <summary>
///     Makes sure every song has lyrics Jellyfin can show.
///     1. LrcLib, asked the way Jellyfin's LrcLib plugin asks (title, main artist, album, length). A hit means Jellyfin
///        will fetch it itself, so nothing is written.
///     2. LrcLib again with a looser question (no album, then a search by title + artist, length within 2.5s). Those
///        lyrics are saved as a sidecar next to the mp3 (Song.lrc, or Song.txt when LrcLib only has unsynced text).
///     3. The YouTube video's own captions (uploader-made only, unless --lyrics-auto-captions), saved as Song.lrc.
///     Results are remembered in MissingJsons/lyrics_state.json, so each file is only looked up once (until it is
///     re-tagged or you run with --retry-lyrics). Songs with no lyrics anywhere are listed in lyrics_missing.txt.
/// </summary>
internal static class Lyrics
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly string[] Sidecars = [".lrc", ".txt"];
    private const double RelaxedSeconds = 2.5;

    private record Entry(string Key, string Status, string Source);
    private record Tags(string Title, string Artist, string Album, double Duration, string Url);
    private record Found(string? Synced, string? Plain, bool Instrumental);

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("JFSI-MissingMusic-Downloader/1.0 (lyrics check)");
        return c;
    }

    /// <summary>Move a song's lyric files along with it.</summary>
    public static void MoveSidecars(string fromMp3, string toMp3)
    {
        foreach (var ext in Sidecars)
        {
            var from = Path.ChangeExtension(fromMp3, ext);
            if (!File.Exists(from)) continue;
            try
            {
                var to = Path.ChangeExtension(toMp3, ext);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to, true);
            }
            catch { /* the lyrics are re-fetched next run if this fails */ }
        }
    }

    /// <summary>The lyrics section of the run report, for these songs, plus the ones with no lyrics anywhere.</summary>
    public static (List<string> Lines, List<string> Missing) Summary(IEnumerable<string> files)
    {
        var state = Load(Program.DataDir + "lyrics_state.json");
        var all = files.Distinct(StringComparer.Ordinal).ToList();
        var status = all.GroupBy(f => state.TryGetValue(f, out var e) ? e.Status : "unchecked")
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x, StringComparer.Ordinal).ToList());
        int C(string s) => status.TryGetValue(s, out var l) ? l.Count : 0;

        var saved = C("relaxed") + C("youtube") + C("existing");
        var lines = new List<string>
        {
            $"  on LrcLib (Jellyfin fetches these itself) : {C("lrclib")}",
            $"  saved next to the song (.lrc / .txt)      : {saved}  ({C("youtube")} from YouTube captions, " +
            $"{C("relaxed")} from a looser LrcLib match, {C("existing")} already there)",
            $"  instrumental (no lyrics to have)          : {C("instrumental")}"
        };
        if (C("unchecked") > 0)
            lines.Add($"  not checked yet                           : {C("unchecked")}  (skipped or LrcLib unreachable; checked next run)");
        lines.Add($"  no lyrics found anywhere                  : {C("none")}");
        return (lines, status.GetValueOrDefault("none") ?? []);
    }

    public static void Run(string saveLocation, bool retry, bool autoCaptions)
    {
        var statePath = Program.DataDir + "lyrics_state.json";
        var state = Load(statePath);
        var files = Layout.Mp3s(saveLocation);

        // Lyric files whose song is gone (orphaned, merged away) are removed.
        foreach (var gone in state.Keys.Where(k => !File.Exists(saveLocation + k)).ToList())
        {
            foreach (var ext in Sidecars) TryDelete(Path.ChangeExtension(saveLocation + gone, ext), state[gone]);
            state.Remove(gone);
        }

        string KeyOf(string f)
        {
            var i = new FileInfo(saveLocation + f);
            return i.Length + "|" + new DateTimeOffset(i.LastWriteTimeUtc).ToUnixTimeSeconds();
        }

        var todo = new List<string>();
        foreach (var f in files)
        {
            var key = KeyOf(f);
            if (state.TryGetValue(f, out var e) && e.Key == key && (e.Status != "none" || !retry)) continue;
            if (!state.ContainsKey(f) && Sidecars.Any(x => File.Exists(saveLocation + Path.ChangeExtension(f, x))))
            {
                state[f] = new Entry(key, "existing", "");   // lyrics already beside it (moved or put there by hand)
                continue;
            }
            todo.Add(f);
        }

        if (todo.Count == 0)
        {
            Save(statePath, state);
            Console.WriteLine("Lyrics: all {0} songs already checked", files.Count);
            return;
        }

        Console.WriteLine();
        Console.WriteLine("Checking lyrics for {0} song(s) on LrcLib...", todo.Count);

        var results = new Dictionary<string, Entry>();
        var needYoutube = new List<(string File, Tags Tags)>();
        var unreachable = 0;
        var done = 0;
        var gate = new object();

        Parallel.ForEach(todo, new ParallelOptions { MaxDegreeOfParallelism = 2 }, f =>
        {
            var tags = ReadTags(saveLocation + f);
            Entry? entry = null;
            bool? yt = null;
            if (tags == null) entry = new Entry(KeyOf(f), "none", "unreadable");
            else
            {
                var main = tags.Artist.Split(';')[0].Trim();
                var strict = Get(tags.Title, main, tags.Album, tags.Duration);
                if (strict.Error) Interlocked.Increment(ref unreachable);
                else if (strict.Found is { Instrumental: true }) entry = new Entry(KeyOf(f), "instrumental", "");
                else if (strict.Found != null && Has(strict.Found)) entry = new Entry(KeyOf(f), "lrclib", "");
                else
                {
                    var loose = Relaxed(tags, main);
                    if (loose.Error) Interlocked.Increment(ref unreachable);
                    else if (loose.Found != null && Has(loose.Found))
                    {
                        Write(saveLocation + f, loose.Found.Synced, loose.Found.Plain);
                        entry = new Entry(KeyOf(f), "relaxed", loose.Found.Synced != null ? "lrc" : "txt");
                    }
                    else yt = true;
                }
            }

            lock (gate)
            {
                if (entry != null) results[f] = entry;
                if (yt == true) needYoutube.Add((f, tags!));
                var n = ++done;
                if (n % 100 == 0 || n == todo.Count) Console.WriteLine("  checked {0}/{1}", n, todo.Count);
            }
        });

        // YouTube captions for what LrcLib doesn't have.
        var fromYt = 0;
        if (needYoutube.Count > 0)
        {
            Console.WriteLine("{0} song(s) not on LrcLib; looking for YouTube captions...", needYoutube.Count);
            var tmp = Path.Combine(Program.DataDir, "lyrics_tmp");
            foreach (var (f, tags) in needYoutube)
            {
                var lrc = YoutubeLyrics(saveLocation, f, tags, tmp, autoCaptions);
                if (lrc != null)
                {
                    File.WriteAllText(saveLocation + Path.ChangeExtension(f, ".lrc"), lrc, new UTF8Encoding(false));
                    results[f] = new Entry(KeyOf(f), "youtube", "lrc");
                    fromYt++;
                }
                else results[f] = new Entry(KeyOf(f), "none", "");
            }

            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { /* best effort */ }
        }

        foreach (var (f, e) in results) state[f] = e;
        Save(statePath, state);

        var counts = results.Values.GroupBy(e => e.Status).ToDictionary(g => g.Key, g => g.Count());
        int C(string s) => counts.GetValueOrDefault(s);
        Console.WriteLine("Lyrics: {0} found on LrcLib (Jellyfin fetches them itself), {1} saved from a looser LrcLib match, " +
                          "{2} saved from YouTube captions, {3} instrumental, {4} with none anywhere",
            C("lrclib"), C("relaxed"), fromYt, C("instrumental"), C("none"));
        if (unreachable > 0)
            Console.WriteLine("  {0} song(s) could not be checked (LrcLib unreachable); they are retried next run", unreachable);

        var missing = state.Where(kv => kv.Value.Status == "none").Select(kv => kv.Key).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var missingPath = Program.DataDir + "lyrics_missing.txt";
        if (missing.Count > 0) File.WriteAllLines(missingPath, missing);
        else if (File.Exists(missingPath)) File.Delete(missingPath);
        if (missing.Count > 0) Console.WriteLine("  songs with no lyrics are listed in {0}", missingPath);
    }

    private static bool Has(Found f) => !string.IsNullOrWhiteSpace(f.Synced) || !string.IsNullOrWhiteSpace(f.Plain);

    private static void Write(string mp3, string? synced, string? plain)
    {
        if (!string.IsNullOrWhiteSpace(synced)) File.WriteAllText(Path.ChangeExtension(mp3, ".lrc"), synced, new UTF8Encoding(false));
        else File.WriteAllText(Path.ChangeExtension(mp3, ".txt"), plain!, new UTF8Encoding(false));
    }

    private static void TryDelete(string path, Entry e)
    {
        // only lyric files this step wrote
        if (e.Status is not ("relaxed" or "youtube")) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    // ---------------------------------------------------------------- LrcLib

    private record Reply(bool Error, Found? Found);

    private static Reply Relaxed(Tags t, string main)
    {
        var a = Get(t.Title, main, null, t.Duration);
        if (a.Error || (a.Found != null && Has(a.Found))) return a;

        var baseTitle = BaseTitle(t.Title);
        var wanted = new HashSet<string> { Norm(t.Title), Norm(baseTitle) };
        foreach (var query in new[] { t.Title, baseTitle }.Distinct())
        {
            var (ok, json) = GetJson("https://lrclib.net/api/search?track_name=" + Uri.EscapeDataString(query) +
                                     "&artist_name=" + Uri.EscapeDataString(main));
            if (!ok) return new Reply(true, null);
            if (json is not JArray list) continue;
            var best = list.OfType<JObject>()
                .Where(o => wanted.Contains(Norm((string?)o["trackName"] ?? "")))
                .Where(o => ArtistFits((string?)o["artistName"] ?? "", main))
                .Where(o => o["duration"] != null && Math.Abs((double)o["duration"]! - t.Duration) <= RelaxedSeconds)
                .Where(o => !string.IsNullOrWhiteSpace((string?)o["syncedLyrics"]) || !string.IsNullOrWhiteSpace((string?)o["plainLyrics"]))
                .OrderByDescending(o => !string.IsNullOrWhiteSpace((string?)o["syncedLyrics"]))
                .ThenBy(o => Math.Abs((double)o["duration"]! - t.Duration))
                .FirstOrDefault();
            if (best != null) return new Reply(false, ToFound(best));
        }

        return new Reply(false, null);
    }

    private static Reply Get(string title, string artist, string? album, double duration)
    {
        var url = "https://lrclib.net/api/get?track_name=" + Uri.EscapeDataString(title) +
                  "&artist_name=" + Uri.EscapeDataString(artist) +
                  (string.IsNullOrWhiteSpace(album) ? "" : "&album_name=" + Uri.EscapeDataString(album)) +
                  "&duration=" + Math.Round(duration).ToString(CultureInfo.InvariantCulture);
        var (ok, json) = GetJson(url);
        if (!ok) return new Reply(true, null);
        return new Reply(false, json is JObject o ? ToFound(o) : null);
    }

    private static Found ToFound(JObject o) =>
        new((string?)o["syncedLyrics"], (string?)o["plainLyrics"], (bool?)o["instrumental"] ?? false);

    /// <summary>ok=false means the service could not be reached (not "no lyrics"). A 404 is ok with no data.</summary>
    private static (bool Ok, JToken? Json) GetJson(string url)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                Thread.Sleep(250);
                using var r = Http.GetAsync(url).GetAwaiter().GetResult();
                if (r.StatusCode == HttpStatusCode.NotFound) return (true, null);
                if (r.IsSuccessStatusCode) return (true, JToken.Parse(r.Content.ReadAsStringAsync().GetAwaiter().GetResult()));
            }
            catch { /* retry */ }

            Thread.Sleep(2000 * (attempt + 1));
        }

        return (false, null);
    }

    private static string BaseTitle(string title) =>
        Regex.Replace(title, @"\s*(\([^)]*\)|\[[^\]]*\]|\s-\s.*)\s*$", "").Trim();

    private static string Norm(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static bool ArtistFits(string found, string main)
    {
        var a = Norm(found);
        var b = Norm(main);
        return a.Length > 0 && b.Length > 0 && (a.Contains(b) || b.Contains(a));
    }

    // ---------------------------------------------------------------- YouTube captions

    private static string? YoutubeLyrics(string saveLocation, string file, Tags tags, string tmp, bool autoCaptions)
    {
        var m = Regex.Match(tags.Url, @"v=([\w-]{11})");
        if (!m.Success) return null;
        var id = m.Groups[1].Value;

        // A trimmed range of a longer video: the captions would be for the whole video, so they'd be out of step.
        foreach (var key in Library.TrackKeys(file).Append(Path.GetFileNameWithoutExtension(file)))
            if (Trims.Get(key) is { Skip: false } e && e.End > e.Start) return null;

        try
        {
            Directory.CreateDirectory(tmp);
            foreach (var old in Directory.GetFiles(tmp)) File.Delete(old);

            var psi = new ProcessStartInfo { FileName = "yt-dlp", RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[]
                     {
                         "https://www.youtube.com/watch?v=" + id, "--skip-download", "--ignore-no-formats-error", autoCaptions ? "--write-auto-subs" : "--write-subs",
                         "--sub-langs", "all,-live_chat", "--sub-format", "vtt", "-q", "--no-warnings",
                         "--sleep-interval", "1", "--max-sleep-interval", "3", "-o", "%(id)s.%(ext)s", "-P", tmp,
                         "--cookies-from-browser", "firefox", "--js-runtimes", "node", "--remote-components", "ejs:github"
                     })
                psi.ArgumentList.Add(a);
            if (autoCaptions) psi.ArgumentList.Add("--write-subs");

            using var p = Process.Start(psi);
            if (p == null) return null;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(120_000))
            {
                try { p.Kill(true); } catch { /* gone */ }
                return null;
            }

            stdout.GetAwaiter().GetResult();
            stderr.GetAwaiter().GetResult();

            var vtts = Directory.GetFiles(tmp, id + ".*.vtt");
            // English first, then a plain language code over a regional/translated one.
            var pick = vtts.OrderBy(v => Lang(v).StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(v => Lang(v).Contains('-') ? 1 : 0)
                .FirstOrDefault();
            return pick == null ? null : VttToLrc(File.ReadAllText(pick), tags);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>"ID.en.vtt" -> "en".</summary>
    private static string Lang(string vttPath) => Path.GetExtension(Path.GetFileNameWithoutExtension(vttPath)).TrimStart('.');

    /// <summary>Convert captions to LRC; null when they don't look like lyrics for this song.</summary>
    private static string? VttToLrc(string vtt, Tags tags)
    {
        var timing = new Regex(@"^(?:(\d+):)?(\d{1,2}):(\d{2})[\.,](\d{3})\s+-->");
        var lines = new List<(double T, string Text)>();
        var raw = vtt.Replace("\r", "").Split('\n');
        for (var i = 0; i < raw.Length; i++)
        {
            var m = timing.Match(raw[i]);
            if (!m.Success) continue;
            var t = (m.Groups[1].Success ? int.Parse(m.Groups[1].Value) * 3600 : 0) + int.Parse(m.Groups[2].Value) * 60 +
                    int.Parse(m.Groups[3].Value) + int.Parse(m.Groups[4].Value) / 1000.0;
            for (var j = i + 1; j < raw.Length && raw[j].Trim().Length > 0; j++)
            {
                var text = WebUtility.HtmlDecode(Regex.Replace(raw[j], "<[^>]+>", "")).Trim().Trim('♪', ' ');
                if (text.Length == 0 || Regex.IsMatch(text, @"^[\[\(].*[\]\)]$")) continue; // [Music], (applause)
                if (lines.Count > 0 && lines[^1].Text == text && t - lines[^1].T < 1.0) continue;
                lines.Add((t, text));
            }
        }

        if (lines.Count < 6) return null;
        if (lines[^1].T > tags.Duration + 3) return null;          // captions for a different cut of the video
        if (lines[^1].T - lines[0].T < tags.Duration * 0.3) return null; // credits or a few lines, not the song

        var sb = new StringBuilder();
        sb.Append("[ti:").Append(tags.Title).Append("]\n[ar:").Append(tags.Artist.Split(';')[0].Trim()).Append("]\n");
        if (!string.IsNullOrWhiteSpace(tags.Album)) sb.Append("[al:").Append(tags.Album).Append("]\n");
        sb.Append("[re:YouTube captions]\n");
        foreach (var (t, text) in lines)
        {
            var cs = (int)Math.Round(t * 100);
            sb.AppendFormat(CultureInfo.InvariantCulture, "[{0:00}:{1:00}.{2:00}]{3}\n", cs / 6000, cs / 100 % 60, cs % 100, text);
        }

        return sb.ToString();
    }

    // ---------------------------------------------------------------- helpers

    private static Tags? ReadTags(string path)
    {
        try
        {
            var psi = new ProcessStartInfo { FileName = "ffprobe", RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "-v", "error", "-show_entries", "format=duration:format_tags=title,artist,album,purl", "-of", "json", path })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return null;
            var output = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            var format = JObject.Parse(output)["format"];
            if (format == null) return null;
            // ffprobe reports tag names in whatever case the file has
            var tags = (format["tags"] as JObject)?.Properties().ToDictionary(x => x.Name.ToLowerInvariant(), x => (string?)x.Value) ?? [];
            string T(string k) => tags.GetValueOrDefault(k) ?? "";
            var duration = (double?)format["duration"] ?? 0;
            return T("title").Length == 0 || duration <= 0 ? null : new Tags(T("title"), T("artist"), T("album"), duration, T("purl"));
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, Entry> Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonConvert.DeserializeObject<Dictionary<string, Entry>>(File.ReadAllText(path)) ?? [];
        }
        catch { /* unreadable: start again, the checks are cheap */ }

        return [];
    }

    private static void Save(string path, Dictionary<string, Entry> state)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonConvert.SerializeObject(state, Formatting.Indented));
        File.Move(tmp, path, true);
    }
}
