using System.Text.Json;
namespace Ezra.Tests;
public static class CatalogTests
{
    public static void NullSpecialNumbersDoNotDiscardFollowingEpisodes()
    {
        using var json = JsonDocument.Parse("[{\"season\":1,\"number\":null,\"name\":\"Special\"},{\"season\":1,\"number\":2,\"name\":\"Real title\"},{\"season\":1,\"number\":3,\"name\":\"Episode #\"}]");
        var entry = new CatalogEntry(); Catalog.AddEpisodeTitles(entry, json.RootElement);
        Check.Equal(1, entry.Episodes.Count); Check.Equal("Real title", entry.Episodes["S01E02"]);
    }
    public static void OfflineMetadataKeepsLocalEpisodeNames()
    {
        var entries = new List<CatalogEntry> { new() { Kind = MediaKind.Tv, Title = "Silo", Year = 2023, Episodes = new() { ["S01E01"] = "Local name" } } };
        Catalog.MergeCatalog(entries, [new() { Kind = MediaKind.Tv, Title = "Silo", Year = 2023, Episodes = new() { ["S01E01"] = "Remote name", ["S02E01"] = "The Engineer" } }]);
        Check.Equal(1, entries.Count); Check.Equal("Local name", entries[0].Episodes["S01E01"]); Check.Equal("The Engineer", entries[0].Episodes["S02E01"]);
    }
    public static void LibraryKeepsExactNamesAndEpisodeTitles()
    {
        var root = Path.Combine(Path.GetTempPath(), "ezcat-" + Guid.NewGuid().ToString("N")[..8]);
        try {
            var season = Path.Combine(root, "shows", "Silo (2023)", "Season 01");
            Directory.CreateDirectory(season);
            File.WriteAllText(Path.Combine(season, "Silo - S1E1 - Freedom Day.mkv"), "media");
            var entries = Catalog.ReadLibrary(root, ["Silo"]);
            var item = entries.Single();
            Check.Equal("Silo", item.Title); Check.Equal<int?>(2023, item.Year);
            Check.Equal(MediaKind.Tv, item.Kind); Check.Equal("Freedom Day", item.Episodes["S01E01"]);
        } finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    public static void OnlineAmbiguousNamesAreNotAutomaticallyChosen()
    {
        using var json = JsonDocument.Parse("[{\"show\":{\"id\":1,\"name\":\"Ghosts\",\"premiered\":\"2019-01-01\"}},{\"show\":{\"id\":2,\"name\":\"Ghosts\",\"premiered\":\"2021-01-01\"}}]");
        Check.True(Catalog.ChooseShow(json.RootElement, "Ghosts", null) == null);
        Check.Equal(2, Catalog.ChooseShow(json.RootElement, "Ghosts", 2021)!.Value.GetProperty("id").GetInt32());
        Check.True(Catalog.ChooseShow(json.RootElement, "Ghost", null) == null);
    }
    public static void LibraryMoviesAreNotConfusedWithShows()
    {
        var root = Path.Combine(Path.GetTempPath(), "ezcat-" + Guid.NewGuid().ToString("N")[..8]);
        try {
            Directory.CreateDirectory(Path.Combine(root, "movies", "Alien (1979)"));
            Directory.CreateDirectory(Path.Combine(root, "anime-shows", "Alien Earth (2025)"));
            var entries = Catalog.ReadLibrary(root, []);
            Check.Equal(MediaKind.Movie, entries.Single(e => e.Title == "Alien").Kind);
            Check.Equal(MediaKind.Tv, entries.Single(e => e.Title == "Alien Earth").Kind);
        } finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
