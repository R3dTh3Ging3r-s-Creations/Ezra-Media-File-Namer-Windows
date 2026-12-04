using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Ezra;

public static class Naming
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".avi", ".mov", ".m4v", ".wmv", ".mpg", ".mpeg", ".ts", ".m2ts", ".webm", ".flv", ".vob" };
    private static readonly HashSet<string> SidecarExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".srt", ".ass", ".ssa", ".sub", ".idx", ".vtt", ".nfo" };
    private static readonly Regex EpisodePattern = Rx(@"(?<![\p{L}\d])(?:S(?<season>\d{1,2})[ ._-]*E(?<episode>\d{1,3})(?:(?:[ ._]*-?[ ._]*E|[ ._]*-)[ ._]*(?<end>\d{1,3}))?|(?<season>\d{1,2})x(?<episode>\d{1,3})(?:-(?<end>\d{1,3}))?)(?!\d)");
    private static readonly Regex YearPattern = Rx(@"(?<!\d)(?<year>18[89]\d|19\d{2}|20\d{2})(?!\d)");
    private static readonly Regex TechnicalPattern = Rx(@"(?<![\p{L}\d])(?:\d{3,4}[pi]|[248]K|WEB(?:[ ._-]?(?:DL|RIP))?|BLU[ ._-]?RAY|BDRIP|BRRIP|DVD(?:RIP)?|HDTV|REMUX|H[ .]?26[45]|[xX]26[45]|HEVC|AVC|AV1|XVID|DIVX|10[ ._-]?BIT|8[ ._-]?BIT|HDR10\+?|HDR|DOLBY[ ._-]?VISION|DV|SDR|AAC(?:[ ._-]?[257](?:[ .]1)?)?|DDP?(?:[ ._-]?[257](?:[ .]1)?)?|E[ ._-]?AC3|AC3|DTS(?:[ ._-]?HD(?:[ ._-]?MA)?)?|TRUEHD|ATMOS|FLAC|OPUS|MP3|DUAL(?:[ ._-]?AUDIO)?|ENGLISH[ ._-]?DUB|MULTI|PROPER|REPACK|READNFO|INTERNAL)(?![\p{L}\d])");
    private static readonly Regex EditionPattern = Rx(@"(?<!\p{L})(?:EXTENDED(?:[ ._-]+(?:CUT|EDITION))?|DIRECTOR'?S[ ._-]+CUT|UNRATED|UNCUT|THEATRICAL(?:[ ._-]+CUT)?|REMASTERED|SPECIAL[ ._-]+EDITION|CRITERION|IMAX)(?!\p{L})");
    private static readonly Regex PartPattern = Rx(@"(?<![\p{L}\d])(?<type>cd|disc|disk|part)[ ._-]?(?<number>\d{1,2})(?!\d)");

    public static MediaInfo? Parse(string path, MediaKind kind = MediaKind.Auto)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var stem = Path.GetFileNameWithoutExtension(path);
        var episode = EpisodePattern.Match(stem);
        if (episode.Success && kind != MediaKind.Movie)
        {
            var prefix = stem[..episode.Index];
            var title = CleanTitle(RemoveYear(prefix, out var year));
            if (title.Length == 0) return null;
            int season = int.Parse(episode.Groups["season"].Value, CultureInfo.InvariantCulture);
            int number = int.Parse(episode.Groups["episode"].Value, CultureInfo.InvariantCulture);
            int? end = episode.Groups["end"].Success ? int.Parse(episode.Groups["end"].Value, CultureInfo.InvariantCulture) : null;
            if (end < number || (end is not null && !episode.Value.Contains('-') && end != number + 1)) return null;
            var tail = stem[(episode.Index + episode.Length)..];
            if (Rx(@"^[ ._+&-]*(?:S\d{1,2}[ ._-]*E\d|E\d)").IsMatch(tail) || EpisodePattern.Matches(stem).Count > 1) return null;
            var result = new MediaInfo { Kind = MediaKind.Tv, Title = title, Year = year, Season = season, Episode = number, EndEpisode = end, EpisodeTitle = CleanEpisodeTitle(tail), Version = ExtractVersion(stem) };
            if (year is null) result.Note = "Year unknown; omitted from folder name.";
            if (result.EpisodeTitle.Length == 0) result.Note = JoinNotes(result.Note, "Episode title unknown; omitted from filename.");
            return result;
        }
        if (kind == MediaKind.Tv || episode.Success) return null;
        var movieYear = YearPattern.Matches(stem).Cast<Match>().LastOrDefault(x => CleanTitle(stem[..x.Index]).Length > 0);
        if (movieYear is null && kind == MediaKind.Auto) return null;
        var movieTitle = CleanTitle(movieYear is null ? BeforeTechnical(stem) : stem[..movieYear.Index]);
        if (movieTitle.Length == 0) return null;
        var part = PartPattern.Match(movieYear is null ? stem : stem[(movieYear.Index + movieYear.Length)..]);
        return new MediaInfo
        {
            Kind = MediaKind.Movie, Title = movieTitle,
            Year = movieYear is null ? null : int.Parse(movieYear.Value, CultureInfo.InvariantCulture),
            Part = part.Success ? part.Groups["type"].Value.ToLowerInvariant() + part.Groups["number"].Value : "",
            Version = ExtractVersion(stem),
            Note = movieYear is null ? "Year unknown; omitted from folder and filename." : ""
        };
    }

    public static string NormalizeTitle(string title)
    {
        var clean = Regex.Replace(title.Normalize(NormalizationForm.FormKC), @"[._]+", " ").Trim();
        clean = Regex.Replace(clean, @"^the\s+", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return string.Concat(clean.Where(char.IsLetterOrDigit)).ToLowerInvariant();
    }

    public static RenamePlan BuildPlan(string inputRoot, string outputRoot, MediaKind kind = MediaKind.Auto, IReadOnlyList<CatalogEntry>? catalog = null, bool keepVersions = true)
    {
        inputRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(inputRoot));
        outputRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputRoot));
        if (!Directory.Exists(inputRoot)) throw new DirectoryNotFoundException($"Input folder does not exist: {inputRoot}");
        if (inputRoot.Equals(outputRoot, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Input and output folders must differ.");
        if ((File.GetAttributes(inputRoot) & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("Input root must not be a reparse point.");
        var plan = new RenamePlan { InputRoot = inputRoot, OutputRoot = outputRoot };
        var paths = Scan(inputRoot, outputRoot, plan.Warnings).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ThenBy(x => x, StringComparer.Ordinal).ToList();
        var videos = new List<PlanItem>();
        foreach (var path in paths)
        {
            try
            {
                var file = new FileInfo(path);
                var item = new PlanItem { SourcePath = path, Size = file.Length, LastWriteUtcTicks = file.LastWriteTimeUtc.Ticks };
                plan.Items.Add(item);
                if (!VideoExtensions.Contains(file.Extension))
                {
                    item.Selected = false; item.Status = "Ignored"; item.Note = "Ancillary file; no matching video has been established.";
                    continue;
                }
                item.Media = Parse(path, kind);
                if (item.Media is null) { Review(item, "Cannot identify explicit season/episode or movie year; review manually."); continue; }
                item.Note = item.Media.Note;
                ApplyCatalog(item, catalog);
                item.GroupKey = Identity(item.Media);
                item.RelativeDestination = Destination(item.Media, file.Extension.ToLowerInvariant());
                if (IsExtra(Path.GetRelativePath(inputRoot, path))) Review(item, "Sample or extra; review before including.");
                videos.Add(item);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                plan.Warnings.Add($"Could not inspect {path}: {error.Message}");
            }
        }

        foreach (var titleGroup in videos.GroupBy(x => $"{x.Media!.Kind}|{NormalizeTitle(x.Media.Title)}|{x.Media.Year}", StringComparer.OrdinalIgnoreCase))
        {
            var canonical = titleGroup.OrderByDescending(x => x.Note.StartsWith("Matched exact library title.", StringComparison.Ordinal))
                .ThenByDescending(x => x.Media!.Title.StartsWith("The ", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(x => x.Media!.Title.Split(' ').Count(word => word.Length > 0 && char.IsLower(word[0])))
                .ThenBy(x => x.Media!.Title, StringComparer.Ordinal).First().Media!.Title;
            foreach (var item in titleGroup)
            {
                item.Media!.Title = canonical;
                item.RelativeDestination = Destination(item.Media, Path.GetExtension(item.SourcePath).ToLowerInvariant());
            }
        }

        foreach (var group in videos.GroupBy(x => x.GroupKey, StringComparer.OrdinalIgnoreCase).Where(x => x.Count() > 1))
        {
            var labels = group.Select(x => SafeSegment(x.Media!.Version)).ToArray();
            var entries = group.ToArray();
            for (int i = 0; i < entries.Length; i++)
            {
                var item = entries[i];
                string label = labels[i];
                if (label.Length == 0) label = "Version";
                if (labels.Count(x => x.Equals(labels[i], StringComparison.OrdinalIgnoreCase)) > 1 || labels[i].Length == 0)
                    label += " " + ShortHash(Path.GetRelativePath(inputRoot, item.SourcePath));
                item.RelativeDestination = Destination(item.Media!, Path.GetExtension(item.SourcePath).ToLowerInvariant(), label);
                item.Note = JoinNotes(item.Note, "Multiple files for the same title/episode; version preserved.");
                if (!keepVersions) Review(item, "Duplicate versions require your selection.");
                if (item.Media!.Kind == MediaKind.Movie && item.Media.Part.Length > 0)
                    Review(item, "Multiple versions of a split movie need manual arrangement for Emby stacking.");
            }
        }

        foreach (var item in plan.Items.Where(x => SidecarExtensions.Contains(Path.GetExtension(x.SourcePath))))
        {
            var stem = Path.GetFileNameWithoutExtension(item.SourcePath);
            var candidates = videos.Where(x => Path.GetDirectoryName(x.SourcePath)!.Equals(Path.GetDirectoryName(item.SourcePath), StringComparison.OrdinalIgnoreCase))
                .Select(x => (Video: x, Stem: Path.GetFileNameWithoutExtension(x.SourcePath)))
                .Where(x => stem.Equals(x.Stem, StringComparison.OrdinalIgnoreCase) || (stem.StartsWith(x.Stem + ".", StringComparison.OrdinalIgnoreCase) && ValidSubtitleSuffix(stem[x.Stem.Length..])))
                .OrderByDescending(x => x.Stem.Length).ToList();
            if (candidates.Count == 0) continue;
            candidates = candidates.Where(x => x.Stem.Length == candidates[0].Stem.Length).ToList();
            if (candidates.Count != 1) { Review(item, "More than one matching video; choose a subtitle destination manually."); continue; }
            var match = candidates[0];
            if (Path.GetExtension(item.SourcePath).Equals(".nfo", StringComparison.OrdinalIgnoreCase) && !stem.Equals(match.Stem, StringComparison.OrdinalIgnoreCase)) continue;
            item.Media = match.Video.Media;
            item.CompanionSourcePath = match.Video.SourcePath;
            item.GroupKey = match.Video.GroupKey;
            item.RelativeDestination = Path.ChangeExtension(match.Video.RelativeDestination, null) + stem[match.Stem.Length..] + Path.GetExtension(item.SourcePath).ToLowerInvariant();
            item.Selected = match.Video.Selected;
            item.Status = match.Video.Status;
            item.Note = JoinNotes("Sidecar follows its matching video.", match.Video.Note);
        }

        foreach (var item in plan.Items.Where(x => x.RelativeDestination.Length > 0)) ValidateDestination(item, outputRoot);
        foreach (var group in plan.Items.Where(x => x.RelativeDestination.Length > 0).GroupBy(x => x.RelativeDestination, StringComparer.OrdinalIgnoreCase).Where(x => x.Count() > 1))
            foreach (var item in group) Review(item, "Destination collision with another plan row; edit destinations before applying.");
        return plan;
    }

    private static IEnumerable<string> Scan(string directory, string excluded, List<string> warnings)
    {
        if (directory.Equals(excluded, StringComparison.OrdinalIgnoreCase)) yield break;
        string[] entries;
        try { entries = Directory.GetFileSystemEntries(directory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { warnings.Add($"Could not read {directory}: {error.Message}"); yield break; }
        foreach (var entry in entries)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(entry); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { warnings.Add($"Could not inspect {entry}: {error.Message}"); continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) { warnings.Add($"Skipped reparse point: {entry}"); continue; }
            if ((attributes & FileAttributes.Directory) != 0)
            { foreach (var nested in Scan(entry, excluded, warnings)) yield return nested; }
            else yield return entry;
        }
    }

    private static void ApplyCatalog(PlanItem item, IReadOnlyList<CatalogEntry>? catalog)
    {
        if (catalog is null) return;
        var media = item.Media!;
        var matches = catalog.Where(x => x.Kind == media.Kind && NormalizeTitle(x.Title) == NormalizeTitle(media.Title)).ToList();
        if (media.Year is not null) matches = matches.Where(x => x.Year == media.Year).ToList();
        matches = matches.GroupBy(x => (x.Title, x.Year)).Select(x => x.First()).ToList();
        if (matches.Count > 1) { Review(item, "Ambiguous catalog title; more than one release year matches."); return; }
        if (matches.Count == 0) return;
        var match = matches[0];
        media.Title = match.Title;
        media.Year ??= match.Year;
        if (media.Kind == MediaKind.Tv)
        {
            var key = EpisodeCode(media);
            if (match.Episodes.TryGetValue(key, out var name)) media.EpisodeTitle = name;
            else if (media.EndEpisode is null && match.Episodes.TryGetValue($"S{media.Season:00}E{media.Episode:00}", out name)) media.EpisodeTitle = name;
        }
        item.Note = "Matched exact library title.";
        if (media.Year is null) item.Note = JoinNotes(item.Note, "Year unknown; omitted from folder name.");
        if (media.Kind == MediaKind.Tv && media.EpisodeTitle.Length == 0) item.Note = JoinNotes(item.Note, "Episode title unknown; omitted from filename.");
    }

    private static string Identity(MediaInfo media) => $"{media.Kind}|{NormalizeTitle(media.Title)}|{media.Year}|{media.Season}|{media.Episode}|{media.EndEpisode}|{media.Part}";

    private static string EpisodeCode(MediaInfo media) => $"S{media.Season:00}E{media.Episode:00}" + (media.EndEpisode is not null ? $"-E{media.EndEpisode:00}" : "");

    private static string Destination(MediaInfo media, string extension, string? version = null)
    {
        var title = SafeSegment(media.Title);
        var folder = title + (media.Year is not null ? $" ({media.Year})" : "");
        string filename;
        if (media.Kind == MediaKind.Tv)
        {
            filename = title + " - " + EpisodeCode(media);
            if (!string.IsNullOrWhiteSpace(media.EpisodeTitle)) filename += " - " + SafeSegment(media.EpisodeTitle);
        }
        else
        {
            filename = folder;
            if (version is null)
            {
                var edition = string.Join(" ", EditionPattern.Matches(media.Version).Cast<Match>().Select(x => CleanWords(x.Value)).Distinct(StringComparer.OrdinalIgnoreCase));
                if (edition.Length > 0) filename += " - " + edition;
            }
        }
        if (version is not null) filename += " - " + SafeSegment(version);
        if (media.Kind == MediaKind.Movie && media.Part.Length > 0) filename += "-" + SafeSegment(media.Part);
        return media.Kind == MediaKind.Tv
            ? Path.Combine("Shows", folder, $"Season {media.Season:00}", filename + extension)
            : Path.Combine("Movies", folder, filename + extension);
    }

    private static void ValidateDestination(PlanItem item, string outputRoot)
    {
        try
        {
            var destination = Path.GetFullPath(Path.Combine(outputRoot, item.RelativeDestination));
            if (!destination.StartsWith(Path.TrimEndingDirectorySeparator(outputRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                Review(item, "Destination escapes the output folder.");
            else if (destination.Length > 240) Review(item, $"Destination is {destination.Length} characters; limit is 240. Shorten the name or output folder.");
            else if (File.Exists(destination) || Directory.Exists(destination)) Review(item, "Destination already exists; never overwritten.");
            var directory = Path.GetDirectoryName(destination);
            while (!string.IsNullOrEmpty(directory))
            {
                if (File.Exists(directory)) { Review(item, "A file blocks a destination folder."); break; }
                if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) { Review(item, "Destination passes through a reparse point."); break; }
                directory = Path.GetDirectoryName(directory);
            }
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        { Review(item, "Invalid destination: " + error.Message); }
    }

    private static string RemoveYear(string value, out int? year)
    {
        var match = YearPattern.Matches(value).Cast<Match>().LastOrDefault(x => CleanTitle(value.Remove(x.Index, x.Length)).Length > 0);
        year = match is null ? null : int.Parse(match.Value, CultureInfo.InvariantCulture);
        return match is null ? value : value.Remove(match.Index, match.Length);
    }

    private static string CleanTitle(string title)
    {
        title = Regex.Replace(title, @"^\s*(?:\[[^\]]*\][ ._-]*)+", "");
        title = Regex.Replace(title, @"\[[^\]]*\]", " ");
        title = Regex.Replace(title, @"\(\s*\)", " ");
        var cleaned = CleanWords(title).Trim(' ', '-', '(', ')', '[', ']');
        return cleaned.Any(char.IsLetter) && !cleaned.Any(char.IsUpper) ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(cleaned) : cleaned;
    }

    private static string CleanEpisodeTitle(string tail)
    {
        tail = Regex.Replace(tail, @"\[[^\]]*\]", " ");
        tail = BeforeTechnical(tail);
        return CleanWords(tail).Trim(' ', '-', '(', ')', '[', ']');
    }

    private static string BeforeTechnical(string value)
    {
        foreach (Match match in TechnicalPattern.Matches(value))
        {
            // A standalone "Web" can be an ordinary word in an episode title.
            if (match.Value.Equals("WEB", StringComparison.OrdinalIgnoreCase) && CleanWords(value[..match.Index]).Trim(' ', '-', '(', '[').Length > 0)
                continue;
            return value[..match.Index];
        }
        return value;
    }

    private static string ExtractVersion(string value)
    {
        var pieces = new List<string>();
        foreach (Match match in EditionPattern.Matches(value)) pieces.Add(CleanWords(match.Value));
        foreach (Match match in TechnicalPattern.Matches(value)) pieces.Add(match.Value.Replace('_', ' '));
        foreach (Match match in Regex.Matches(value, @"^\s*(?:\[(?<group>[^\]]+)\][ ._-]*)+"))
            foreach (Capture capture in match.Groups["group"].Captures)
                if (!TechnicalPattern.IsMatch(capture.Value) && !YearPattern.IsMatch(capture.Value)) pieces.Add(CleanWords(capture.Value));
        if (TechnicalPattern.IsMatch(value))
        {
            var withoutTags = Regex.Replace(value, @"(?:\[[^\]]*\]\s*)+$", "");
            var group = Regex.Match(withoutTags, @"-(?<group>[\p{L}][\p{L}\d]{1,24})(?:\.copy)?$", RegexOptions.IgnoreCase);
            if (group.Success && !TechnicalPattern.IsMatch(group.Groups["group"].Value)) pieces.Add(group.Groups["group"].Value);
        }
        return string.Join(" ", pieces.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static bool ValidSubtitleSuffix(string suffix)
        => Rx(@"^(?:\.(?:[a-z]{2,3}(?:-[a-z]{2,4})?|forced|sdh|cc|default|commentary|hearing[ ._-]?impaired|hi))+$").IsMatch(suffix);

    private static bool IsExtra(string relativePath)
        => Rx(@"(?:^|[\\/ ._-])(?:sample|samples|extras?|featurettes?|trailers?|behind[ ._-]the[ ._-]scenes)(?:$|[\\/ ._-])").IsMatch(relativePath);

    private static string SafeSegment(string value)
    {
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*"));
        value = new string(value.Select(c => c < 32 || invalid.Contains(c) ? ' ' : c).ToArray());
        value = Regex.Replace(value, @"\s+", " ").Trim(' ', '.');
        if (Rx(@"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)").IsMatch(value)) value = "_" + value;
        return value;
    }

    private static string ShortHash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8].ToLowerInvariant();
    private static string CleanWords(string value) => Regex.Replace(Regex.Replace(value, @"[._]+", " "), @"\s+", " ").Trim();
    private static string JoinNotes(string left, string right) => left.Length == 0 ? right : left + " " + right;
    private static void Review(PlanItem item, string note) { item.Selected = false; item.Status = "Review"; item.Note = JoinNotes(item.Note, note); }
    private static Regex Rx(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
}
