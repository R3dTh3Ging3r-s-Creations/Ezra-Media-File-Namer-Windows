using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ezra;

public static class Catalog
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(18) };
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly EnumerationOptions SafeEnumeration = new() { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };

    public static List<CatalogEntry> ReadLibrary(string root, IReadOnlyCollection<string>? requestedTitles = null)
    {
        var result = new List<CatalogEntry>();
        if (string.IsNullOrWhiteSpace(root)) return result;
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Reference library is unavailable: {root}");
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) throw new IOException("Reference library cannot be a junction or symbolic link.");
        var requested = requestedTitles?.Select(Normalize).ToHashSet();
        var dirs = Directory.EnumerateDirectories(root, "*", SafeEnumeration).ToList();
        var categoryDirs = dirs.Where(d => Category(Path.GetFileName(d)) != MediaKind.Auto).ToList();
        var containers = categoryDirs.Count > 0 ? categoryDirs : [root];
        foreach (var container in containers)
        foreach (var directory in Directory.EnumerateDirectories(container, "*", SafeEnumeration))
        {
            var name = Path.GetFileName(directory);
            if (Regex.IsMatch(name, @"^(season\s*\d+|extras|specials)$", RegexOptions.IgnoreCase)) continue;
            var match = Regex.Match(name, @"^(.*?)\s*\((\d{4})\)(?:\s*[\[{].*)?$");
            var kind = Category(Path.GetFileName(Path.TrimEndingDirectorySeparator(container)));
            if (kind == MediaKind.Auto)
                kind = Directory.EnumerateDirectories(directory, "*", SafeEnumeration).Any(d => Regex.IsMatch(Path.GetFileName(d), @"^Season\s*\d+", RegexOptions.IgnoreCase)) ? MediaKind.Tv : MediaKind.Movie;
            var entry = new CatalogEntry { Title = match.Success ? match.Groups[1].Value.Trim() : name, Year = match.Success ? int.Parse(match.Groups[2].Value) : null, Kind = kind, FolderPath = directory };
            if (kind == MediaKind.Tv && (requested == null || requested.Contains(Normalize(entry.Title))))
            {
                var seasonDirs = Directory.EnumerateDirectories(directory, "*", SafeEnumeration).Where(d => Regex.IsMatch(Path.GetFileName(d), @"^(Season\s*\d+|Specials)$", RegexOptions.IgnoreCase));
                foreach (var season in seasonDirs.Prepend(directory))
                foreach (var file in Directory.EnumerateFiles(season, "*", SafeEnumeration))
                {
                    if (!new[] { ".mkv", ".mp4", ".avi", ".m4v", ".ts" }.Contains(Path.GetExtension(file).ToLowerInvariant())) continue;
                    var ep = Regex.Match(Path.GetFileNameWithoutExtension(file), @"\b(S\d{1,2}E\d{1,3})\s*-\s*(.+)$", RegexOptions.IgnoreCase);
                    if (ep.Success)
                    {
                        var numbers = Regex.Match(ep.Groups[1].Value, @"S(\d+)E(\d+)", RegexOptions.IgnoreCase);
                        entry.Episodes.TryAdd($"S{int.Parse(numbers.Groups[1].Value):00}E{int.Parse(numbers.Groups[2].Value):00}", ep.Groups[2].Value.Trim());
                    }
                }
            }
            result.Add(entry);
        }
        return result;
    }

    // Only exact, unique name/year matches may enrich a plan. Search ranking is not identity.
    public static JsonElement? ChooseShow(JsonElement searchResults, string title, int? year)
    {
        var matches = searchResults.EnumerateArray().Select(r => r.GetProperty("show"))
            .Where(show => Normalize(show.GetProperty("name").GetString() ?? "") == Normalize(title))
            .Where(show => year == null || PremiereYear(show) == year).ToList();
        return matches.Count == 1 ? matches[0].Clone() : null;
    }

    public static async Task<List<string>> EnrichOnlineAsync(List<CatalogEntry> entries, IEnumerable<MediaInfo> media,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var notes = new List<string>();
        var shows = media.Where(m => m.Kind == MediaKind.Tv).GroupBy(m => (Normalize(m.Title), m.Year)).Select(g => g.First()).ToList();
        foreach (var item in shows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"Looking up {item.Title} on TVmaze…");
            try
            {
                var localMatches = entries.Where(e => e.Kind == MediaKind.Tv && Normalize(e.Title) == Normalize(item.Title) && (item.Year == null || e.Year == item.Year)).ToList();
                if (localMatches.Count > 1) { notes.Add($"{item.Title}: multiple library matches; review identity."); continue; }
                var local = localMatches.SingleOrDefault();
                var queryTitle = local?.Title ?? item.Title;
                using var response = await Client.GetAsync("https://api.tvmaze.com/search/shows?q=" + Uri.EscapeDataString(queryTitle), cancellationToken);
                response.EnsureSuccessStatusCode();
                using var search = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                var chosen = ChooseShow(search.RootElement, queryTitle, local?.Year ?? item.Year);
                if (chosen == null) { notes.Add($"{item.Title}: no unique exact TVmaze match; kept filename/library metadata."); continue; }
                var show = chosen.Value;
                var id = show.GetProperty("id").GetInt32();
                var entry = local ?? new CatalogEntry { Kind = MediaKind.Tv, Title = show.GetProperty("name").GetString()!, Year = PremiereYear(show) };
                using var episodesResponse = await Client.GetAsync($"https://api.tvmaze.com/shows/{id}/episodes?specials=1", cancellationToken);
                episodesResponse.EnsureSuccessStatusCode();
                using var episodes = JsonDocument.Parse(await episodesResponse.Content.ReadAsStringAsync(cancellationToken));
                AddEpisodeTitles(entry, episodes.RootElement);
                if (local == null) entries.Add(entry);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException)
            { notes.Add($"{item.Title}: lookup unavailable ({e.Message}); kept filename/library metadata."); }
            await Task.Delay(150, cancellationToken);
        }
        return notes;
    }

    public static async Task<RenamePlan> CreatePlanAsync(string input, string output, MediaKind kind, string reference,
        bool online, bool keepVersions, IProgress<string>? progress = null, CancellationToken cancellationToken = default, string? catalogPath = null)
    {
        progress?.Report("Reading filenames…");
        var initial = Naming.BuildPlan(input, output, kind, null, keepVersions);
        var media = initial.Items.Select(i => i.Media).OfType<MediaInfo>().ToList();
        progress?.Report("Reading naming examples from the reference library…");
        List<CatalogEntry> entries = [];
        var warnings = new List<string>();
        if (!string.IsNullOrWhiteSpace(reference))
            try { entries = ReadLibrary(reference, media.Select(m => m.Title).Distinct().ToList()); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { warnings.Add($"Reference library unavailable: {e.Message}"); }
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(catalogPath))
            MergeCatalog(entries, JsonSerializer.Deserialize<List<CatalogEntry>>(File.ReadAllText(catalogPath)) ?? []);
        if (online) warnings.AddRange(await EnrichOnlineAsync(entries, media, progress, cancellationToken));
        var plan = Naming.BuildPlan(input, output, kind, entries, keepVersions);
        plan.Warnings.AddRange(warnings);
        return plan;
    }

    public static void AddEpisodeTitles(CatalogEntry entry, JsonElement episodes)
    {
        foreach (var ep in episodes.EnumerateArray())
        {
            if (!ep.TryGetProperty("season", out var s) || s.ValueKind != JsonValueKind.Number || !s.TryGetInt32(out int season) ||
                !ep.TryGetProperty("number", out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out int number)) continue;
            string title = ep.GetProperty("name").GetString() ?? "";
            if (!string.IsNullOrWhiteSpace(title) && !Regex.IsMatch(title, @"^(TBA|TBD|Episode\s*(?:#\s*)?\d*)$", RegexOptions.IgnoreCase))
                entry.Episodes.TryAdd($"S{season:00}E{number:00}", title);
        }
    }

    public static void MergeCatalog(List<CatalogEntry> entries, IEnumerable<CatalogEntry> additions)
    {
        foreach (var added in additions)
        {
            var matches = entries.Where(e => e.Kind == added.Kind && Normalize(e.Title) == Normalize(added.Title) && e.Year == added.Year).ToList();
            if (matches.Count == 0) entries.Add(added);
            else if (matches.Count == 1)
                foreach (var pair in added.Episodes) matches[0].Episodes.TryAdd(pair.Key, pair.Value);
        }
    }

    public static void SavePlan(RenamePlan plan, string path) => File.WriteAllText(path, JsonSerializer.Serialize(plan, JsonOptions));
    public static RenamePlan LoadPlan(string path) => JsonSerializer.Deserialize<RenamePlan>(File.ReadAllText(path)) ?? throw new InvalidDataException("Invalid plan.");
    public static void ExportCsv(RenamePlan plan, string path)
    {
        static string Csv(string value) => "\"" + (value.Length > 0 && "=+-@\t\r".Contains(value[0]) ? "'" : "") + value.Replace("\"", "\"\"") + "\"";
        File.WriteAllLines(path, new[] { "Selected,Status,Source,Destination,Bytes,Notes" }.Concat(plan.Items.Select(i =>
            string.Join(",", i.Selected, Csv(i.Status), Csv(i.SourcePath), Csv(i.RelativeDestination), i.Size, Csv(i.Note)))), new System.Text.UTF8Encoding(true));
    }
    private static string Normalize(string title) => Regex.Replace(Regex.Replace(title.ToLowerInvariant(), @"^the\s+", ""), @"[^\p{L}\p{N}]", "");
    private static int? PremiereYear(JsonElement show) => show.TryGetProperty("premiered", out var p) && DateTime.TryParse(p.GetString(), out var date) ? date.Year : null;
    private static MediaKind Category(string name) => Regex.IsMatch(name, @"(^|[-_ ])(shows|tv|series)$", RegexOptions.IgnoreCase) ? MediaKind.Tv : Regex.IsMatch(name, @"(^|[-_ ])movies$", RegexOptions.IgnoreCase) ? MediaKind.Movie : MediaKind.Auto;
}
