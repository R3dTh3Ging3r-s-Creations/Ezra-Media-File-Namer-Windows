namespace Ezra;

public enum MediaKind { Auto, Tv, Movie }
public enum TransferMode { Copy, Move }
public sealed class MediaInfo
{
    public MediaKind Kind { get; set; }
    public string Title { get; set; } = "";
    public int? Year { get; set; }
    public int? Season { get; set; }
    public int? Episode { get; set; }
    public int? EndEpisode { get; set; }
    public string EpisodeTitle { get; set; } = "";
    public string Version { get; set; } = "";
    public string Part { get; set; } = "";
    public string Note { get; set; } = "";
}
public sealed class CatalogEntry
{
    public MediaKind Kind { get; set; }
    public string Title { get; set; } = "";
    public int? Year { get; set; }
    public string FolderPath { get; set; } = "";
    public Dictionary<string, string> Episodes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
public sealed class PlanItem
{
    public bool Selected { get; set; } = true;
    public string SourcePath { get; set; } = "";
    public string CompanionSourcePath { get; set; } = "";
    public string RelativeDestination { get; set; } = "";
    public long Size { get; set; }
    public long LastWriteUtcTicks { get; set; }
    public string Status { get; set; } = "Ready";
    public string Note { get; set; } = "";
    public string GroupKey { get; set; } = "";
    public MediaInfo? Media { get; set; }
}
public sealed class RenamePlan
{
    public string InputRoot { get; set; } = "";
    public string OutputRoot { get; set; } = "";
    public List<PlanItem> Items { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}
public sealed record TransferProgress(int Completed, int Total, string Message);
public sealed class TransferResult
{
    public int Completed { get; set; }
    public bool Cancelled { get; set; }
    public string JournalPath { get; set; } = "";
    public List<string> Errors { get; set; } = [];
}
