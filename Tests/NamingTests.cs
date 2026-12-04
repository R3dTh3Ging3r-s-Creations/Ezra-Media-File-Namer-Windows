namespace Ezra.Tests;

public static class NamingTests
{
    public static void ParsesExplicitTelevisionNumbersAndHumanTitles()
    {
        foreach (var name in new[] { "Show.Name.S01E02.The.Long.Road.1080p.WEB-DL.x265-GROUP.mkv", "Show_Name.s1e2_The_Long_Road_720p.mkv", "Show.Name.1x02.The.Long.Road.mkv" })
        {
            var media = Naming.Parse(name)!;
            Check.True(media is not null, name);
            Check.Equal(MediaKind.Tv, media!.Kind);
            Check.Equal("Show Name", media.Title);
            Check.Equal(1, media.Season);
            Check.Equal(2, media.Episode);
            Check.Equal("The Long Road", media.EpisodeTitle);
        }
    }

    public static void PreservesCombinedEpisodesAndReleaseGroup()
    {
        foreach (var name in new[] { "[Team] Show Name (2020) S01E01-E02 1080p HEVC.mkv", "[Team] Show Name (2020) S01E01E02 1080p HEVC.mkv" })
        {
            var media = Naming.Parse(name)!;
            Check.Equal("Show Name", media.Title);
            Check.Equal(2020, media.Year);
            Check.Equal(2, media.EndEpisode);
            Check.True(media.Version.Contains("HEVC", StringComparison.OrdinalIgnoreCase));
            Check.True(media.Version.Contains("Team", StringComparison.OrdinalIgnoreCase));
        }
    }

    public static void MoviesRequireYearInAutoAndPreservePartsAndEditions()
    {
        Check.True(Naming.Parse("Unknown Movie.mkv") is null);
        Check.True(Naming.Parse("[Team] Anime - 012 [1080p].mkv") is null);
        var movie = Naming.Parse("Movie.Title.2021.Extended.Cut.cd1.1080p.x265.mkv")!;
        Check.Equal(MediaKind.Movie, movie.Kind);
        Check.Equal("Movie Title", movie.Title);
        Check.Equal(2021, movie.Year);
        Check.Equal("cd1", movie.Part);
        Check.True(movie.Version.Contains("Extended Cut"));
        Check.Equal("Human Movie", Naming.Parse("Human.Movie.mkv", MediaKind.Movie)!.Title);
        Check.True(Naming.Parse("Movie.Title.2021.mkv", MediaKind.Tv) is null);
    }

    public static void NormalizesExactTitlesWithLeadingArticleAndPunctuation()
    {
        Check.Equal("legendofvoxmachina", Naming.NormalizeTitle("The Legend of Vox Machina"));
        Check.Equal("legendofvoxmachina", Naming.NormalizeTitle("Legend.of.Vox_Machina"));
        Check.True(Naming.NormalizeTitle("Legend of Vox Machina") != Naming.NormalizeTitle("Vox Machina"));
    }

    public static void CatalogSuppliesCanonicalTitleYearAndEpisodeName()
    {
        WithFiles(["legend.of.vox.machina.S01E02.1080p.mkv"], (input, output) =>
        {
            var entry = new CatalogEntry { Kind = MediaKind.Tv, Title = "The Legend of Vox Machina", Year = 2022, Episodes = { ["S01E02"] = "The Terror of Tal'Dorei - Part 2" } };
            var item = Naming.BuildPlan(input, output, catalog: [entry]).Items.Single();
            Check.Equal(Path.Combine("Shows", "The Legend of Vox Machina (2022)", "Season 01", "The Legend of Vox Machina - S01E02 - The Terror of Tal'Dorei - Part 2.mkv"), item.RelativeDestination);
            Check.True(item.Selected);
            Check.Equal(4L, item.Size);
            Check.True(item.LastWriteUtcTicks > 0);
            Check.Equal("test", File.ReadAllText(item.SourcePath));
            Check.True(!Directory.Exists(output));
        });
    }

    public static void CatalogYearDisambiguatesButAmbiguousMatchesRequireReview()
    {
        WithFiles(["Show.S01E01.mkv", "Show.2020.S01E02.mkv"], (input, output) =>
        {
            var entries = new[] { new CatalogEntry { Kind = MediaKind.Tv, Title = "Show", Year = 1990 }, new CatalogEntry { Kind = MediaKind.Tv, Title = "Show", Year = 2020 } };
            var plan = Naming.BuildPlan(input, output, catalog: entries);
            var ambiguous = plan.Items.Single(x => Path.GetFileName(x.SourcePath) == "Show.S01E01.mkv");
            Check.True(!ambiguous.Selected);
            Check.Equal("Review", ambiguous.Status);
            Check.True(ambiguous.Media!.Year is null);
            Check.Equal(2020, plan.Items.Single(x => x != ambiguous).Media!.Year);
        });
    }

    public static void DuplicateEpisodesKeepDistinctVersionsAcrossExtensionsAndTitles()
    {
        WithFiles(["Show.S01E01.First.Title.1080p.x264-ONE.mkv", "Show.S01E01.Different.Title.1080p.x265-TWO.mp4", "Show.S01E01.First.Title.1080p.x264-ONE.copy.mkv"], (input, output) =>
        {
            var first = Naming.BuildPlan(input, output);
            Check.Equal(3, first.Items.Count);
            Check.True(first.Items.All(x => x.Selected));
            Check.Equal(3, first.Items.Select(x => x.RelativeDestination).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Check.True(first.Items.All(x => Path.GetFileName(x.RelativeDestination).Contains(" - ")), "Every duplicate version needs a visible version suffix");
            Check.True(first.Items.Any(x => x.RelativeDestination.Contains("x265", StringComparison.OrdinalIgnoreCase)));
            var second = Naming.BuildPlan(input, output);
            Check.Equal(string.Join("\n", first.Items.Select(x => x.RelativeDestination)), string.Join("\n", second.Items.Select(x => x.RelativeDestination)));
            var review = Naming.BuildPlan(input, output, keepVersions: false);
            Check.True(review.Items.All(x => !x.Selected && x.Status == "Review"));
        });
    }

    public static void MatchingSubtitlesFollowVideoVersionsAndKeepLanguageFlags()
    {
        WithFiles(["Show.S01E01.1080p.x265-Team.mkv", "Show.S01E01.1080p.x265-Team.en.forced.srt", "Show.S01E01.1080p.x265-Team.nfo", "Show.S01E01.720p.x264-Other.mkv", "Show.S01E01.720p.x264-Other.eng.sdh.ass", "readme.txt", "unrelated.srt"], (input, output) =>
        {
            var plan = Naming.BuildPlan(input, output);
            var video = plan.Items.Single(x => Path.GetFileName(x.SourcePath) == "Show.S01E01.1080p.x265-Team.mkv");
            var subtitle = plan.Items.Single(x => x.SourcePath.EndsWith(".srt") && !x.SourcePath.EndsWith("unrelated.srt"));
            Check.Equal(Path.ChangeExtension(video.RelativeDestination, null) + ".en.forced.srt", subtitle.RelativeDestination);
            Check.True(subtitle.Selected);
            Check.Equal(video.SourcePath, subtitle.CompanionSourcePath);
            Check.True(plan.Items.Single(x => x.SourcePath.EndsWith(".nfo")).Selected);
            Check.True(plan.Items.Where(x => x.SourcePath.EndsWith("readme.txt") || x.SourcePath.EndsWith("unrelated.srt")).All(x => !x.Selected));
            Check.True(plan.Items.Single(x => x.SourcePath.EndsWith(".ass")).RelativeDestination.EndsWith(".eng.sdh.ass"));
        });
    }

    public static void SamplesExtrasAndUnidentifiedFilesAreNeverPreselected()
    {
        WithFiles(["Show.S01E01.sample.mkv", "extras/Show.S01E02.mkv", "unknown.mkv"], (input, output) =>
        {
            var plan = Naming.BuildPlan(input, output);
            Check.Equal(3, plan.Items.Count);
            Check.True(plan.Items.All(x => !x.Selected && x.Status == "Review"));
        });
    }

    public static void ExcludesNestedOutputAndRejectsEqualRoots()
    {
        WithFiles(["Show.S01E01.mkv", "out/Show.S01E02.mkv"], (input, _) =>
        {
            Check.Equal(1, Naming.BuildPlan(input, Path.Combine(input, "out")).Items.Count);
            Check.Throws<ArgumentException>(() => Naming.BuildPlan(input, input));
        });
    }

    public static void ExistingDestinationsAndOverlongNamesRequireReview()
    {
        WithFiles(["Show.S01E01.mkv"], (input, output) =>
        {
            var initial = Naming.BuildPlan(input, output);
            var target = Path.Combine(output, initial.Items[0].RelativeDestination);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, "existing");
            var conflict = Naming.BuildPlan(input, output).Items[0];
            Check.True(!conflict.Selected);
            Check.True(conflict.Note.Contains("exist", StringComparison.OrdinalIgnoreCase));
            Check.Equal("existing", File.ReadAllText(target));
            var catalog = new[] { new CatalogEntry { Kind = MediaKind.Tv, Title = "Show", Year = 2020, Episodes = { ["S01E01"] = new string('x', 230) } } };
            var tooLong = Naming.BuildPlan(input, output, catalog: catalog).Items[0];
            Check.True(!tooLong.Selected);
            Check.True(tooLong.Note.Contains("240"));
        });
    }

    public static void CatalogNamesCannotEscapeOutputAndMoviePartsStayDistinct()
    {
        WithFiles(["Movie.2021.cd1.mkv", "Movie.2021.cd2.mkv", "Show.S01E01.mkv"], (input, output) =>
        {
            var catalog = new[] { new CatalogEntry { Kind = MediaKind.Tv, Title = "Show", Episodes = { ["S01E01"] = "../../outside:bad?" } } };
            var plan = Naming.BuildPlan(input, output, catalog: catalog);
            Check.Equal(3, plan.Items.Count);
            Check.True(plan.Items.All(x => Path.GetFullPath(Path.Combine(output, x.RelativeDestination)).StartsWith(output + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
            var movies = plan.Items.Where(x => x.Media!.Kind == MediaKind.Movie).ToList();
            Check.True(movies[0].RelativeDestination.Contains("cd1"));
            Check.True(movies[1].RelativeDestination.Contains("cd2"));
            Check.Equal(Path.Combine("Movies", "Movie (2021)", "Movie (2021)-cd1.mkv"), movies[0].RelativeDestination);
        });
    }


    public static void RealBatchBracketMetadataNeverBecomesEpisodeTitle()
    {
        var found = Naming.Parse("[FoundYears] That Time I Got Reincarnated as a Slime - S04E15 (WEB 1080p AVC E-AC3) [Dual-Audio].mkv")!;
        Check.Equal("", found.EpisodeTitle);
        Check.True(found.Version.Contains("E-AC3"));
        var yameii = Naming.Parse("[Yameii] That Time I Got Reincarnated as a Slime - S04E14 [English Dub] [CR WEB-DL 1080p H264 AAC] [5B22228F].mkv")!;
        Check.Equal("", yameii.EpisodeTitle);
        Check.True(yameii.Version.Contains("English Dub"));
        var group = Naming.Parse("Star.Trek.Strange.New.Worlds.S04E07.1080p.HEVC.x265-MeGusta[EZTVx.to].mkv")!;
        Check.True(group.Version.Contains("MeGusta"));
    }

    public static void NumericTitlesAndYearsInsideTitlesRemainIntact()
    {
        var tv = Naming.Parse("1899.S01E01.The.Ship.1080p.mkv")!;
        Check.True(tv is not null);
        Check.Equal("1899", tv!.Title);
        Check.True(tv.Year is null);
        var movie = Naming.Parse("Blade.Runner.2049.2017.1080p.mkv")!;
        Check.Equal("Blade Runner 2049", movie.Title);
        Check.Equal(2017, movie.Year);
    }


    public static void HumanWebTitleSurvivesTechnicalMetadata()
    {
        Check.Equal("The Web", Naming.Parse("Show.S01E01.The.Web.mkv")!.EpisodeTitle);
        Check.Equal("The Web", Naming.Parse("Show.S01E01.The.Web.1080p.WEB-DL.mkv")!.EpisodeTitle);
    }

    public static void CaseVariantsUseOneDeterministicTitleFolder()
    {
        WithFiles(["lanterns.2026.s01e01.1080p.mkv", "Lanterns.2026.S01E02.1080p.mkv"], (input, output) =>
        {
            var plan = Naming.BuildPlan(input, output);
            Check.True(plan.Items.All(x => x.RelativeDestination.StartsWith(Path.Combine("Shows", "Lanterns (2026)") + Path.DirectorySeparatorChar)));
            Check.True(plan.Items.All(x => x.Media!.Title == "Lanterns"));
        });
        Check.Equal("Rick And Morty", Naming.Parse("rick.and.morty.S01E01.mkv")!.Title);
    }

    public static void VersionLabelsUseEmbyFolderPrefixAndMultipartMarker()
    {
        WithFiles(["Movie.2021.Extended.Cut.cd1.1080p.mkv", "Movie.2021.Theatrical.Cut.cd1.720p.mkv"], (input, output) =>
        {
            var plan = Naming.BuildPlan(input, output);
            Check.True(plan.Items.All(x => x.RelativeDestination.StartsWith(Path.Combine("Movies", "Movie (2021)", "Movie (2021) - "))));
            Check.True(plan.Items.All(x => Path.GetFileNameWithoutExtension(x.RelativeDestination).EndsWith("-cd1")));
            Check.True(plan.Items.All(x => !x.RelativeDestination.Contains('[')));
            Check.True(plan.Items.Any(x => x.RelativeDestination.Contains("Extended Cut")));
        });
    }

    public static void UnsupportedOrNoncontiguousEpisodeSequencesAreNotGuessed()
    {
        Check.True(Naming.Parse("Show.S01E01E02E03.mkv") is null);
        Check.True(Naming.Parse("Show.S01E01-S02E02.mkv") is null);
        Check.True(Naming.Parse("Show.S01E03-E01.mkv") is null);
        Check.True(Naming.Parse("Show.S01E01E03.mkv") is null);
    }

    private static void WithFiles(string[] files, Action<string, string> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "ezn-" + Guid.NewGuid().ToString("N")[..8]);
        var input = Path.Combine(root, "in");
        var output = Path.Combine(root, "out");
        Directory.CreateDirectory(input);
        try
        {
            foreach (var file in files)
            {
                var path = Path.Combine(input, file.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "test");
            }
            test(input, output);
        }
        finally { Directory.Delete(root, true); }
    }
}
