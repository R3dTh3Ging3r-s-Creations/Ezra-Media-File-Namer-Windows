using System.Text.Json;
using System.Diagnostics;

namespace Ezra.Tests;

public static class TransferTests
{
    public static async Task CopyVerifiesContentAndPreservesOriginal()
    {
        using var f = new Files();
        var plan = f.Plan("one.mkv", "Shows/Example/Season 01/Example - S01E01.mkv", "video payload");
        var result = await Transfer.RunAsync(plan, TransferMode.Copy, f.Journals);
        Check.True(result.Errors.Count == 0, string.Join("; ", result.Errors));
        Check.Equal(1, result.Completed);
        Check.Equal("video payload", File.ReadAllText(plan.Items[0].SourcePath));
        Check.Equal("video payload", File.ReadAllText(f.Destination(plan)));
        Check.True(File.Exists(result.JournalPath));
        var lines = File.ReadAllLines(result.JournalPath);
        Check.True(lines.Length >= 3, "Journal must include session, intent, and completion.");
        foreach (var line in lines) using (JsonDocument.Parse(line)) { }
        Check.True(!Directory.EnumerateFiles(f.Output, "*.partial", SearchOption.AllDirectories).Any());
    }

    public static async Task MoveAndUndoRestoreOriginalAndKeepEmptyDirectories()
    {
        using var f = new Files();
        var plan = f.Plan("nested/one.mkv", "Shows/Example/Example - S01E01.mkv", "move payload");
        var result = await Transfer.RunAsync(plan, TransferMode.Move, f.Journals);
        Check.True(result.Errors.Count == 0, string.Join("; ", result.Errors));
        Check.Equal(1, result.Completed);
        Check.True(!File.Exists(plan.Items[0].SourcePath));
        Check.True(Directory.Exists(Path.GetDirectoryName(plan.Items[0].SourcePath)));
        var undo = await Transfer.UndoAsync(result.JournalPath);
        Check.True(undo.Errors.Count == 0, string.Join("; ", undo.Errors));
        Check.Equal(1, undo.Completed);
        Check.Equal("move payload", File.ReadAllText(plan.Items[0].SourcePath));
        Check.True(!File.Exists(f.Destination(plan)));
        Check.True(Directory.Exists(Path.GetDirectoryName(f.Destination(plan))));
        var repeated = await Transfer.UndoAsync(result.JournalPath);
        Check.Equal(0, repeated.Completed);
        Check.True(File.Exists(plan.Items[0].SourcePath));
    }

    public static async Task EntireBatchPreflightRejectsCollisionWithoutChanges()
    {
        using var f = new Files();
        var plan = f.Plan("one.mkv", "one.mkv", "original one");
        f.Add(plan, "two.mkv", "two.mkv", "original two");
        Directory.CreateDirectory(f.Output);
        File.WriteAllText(Path.Combine(f.Output, "two.mkv"), "existing output");
        var result = await Transfer.RunAsync(plan, TransferMode.Move, f.Journals);
        Check.True(result.Errors.Count > 0);
        Check.Equal(0, result.Completed);
        Check.Equal("original one", File.ReadAllText(plan.Items[0].SourcePath));
        Check.Equal("original two", File.ReadAllText(plan.Items[1].SourcePath));
        Check.Equal("existing output", File.ReadAllText(Path.Combine(f.Output, "two.mkv")));
        Check.True(!File.Exists(Path.Combine(f.Output, "one.mkv")));
        Check.True(!Directory.Exists(f.Journals));
    }

    public static async Task StalePlanPreservesChangedSource()
    {
        using var f = new Files();
        var plan = f.Plan("one.mkv", "one.mkv", "old");
        File.WriteAllText(plan.Items[0].SourcePath, "updated content");
        var result = await Transfer.RunAsync(plan, TransferMode.Move, f.Journals);
        Check.True(result.Errors.Count > 0);
        Check.Equal("updated content", File.ReadAllText(plan.Items[0].SourcePath));
        Check.True(!Directory.Exists(f.Output));
    }

    public static void ValidationRejectsWindowsEscapesAndInvalidNames()
    {
        using var f = new Files();
        var plan = f.Plan("one.mkv", "one.mkv", "payload");
        foreach (var destination in new[] { "../escape.mkv", "folder/../../escape.mkv", "/root.mkv", @"\root.mkv", @"C:\root.mkv", "C:relative.mkv", "one.mkv:stream", "NUL.mkv", "folder/COM1.txt", "LPT9", "folder./one.mkv", "folder /one.mkv", "bad?.mkv", "bad|.mkv", "bad\u0001.mkv", "./one.mkv", "folder//one.mkv", "folder/" })
        {
            plan.Items[0].RelativeDestination = destination;
            Check.True(Transfer.Validate(plan).Count > 0, $"Must reject '{destination}'.");
        }
        plan.Items[0].RelativeDestination = new string('x', 241) + ".mkv";
        Check.True(Transfer.Validate(plan).Count > 0);
        Check.True(!Directory.Exists(f.Output), "Validation must be read-only.");
    }

    public static void ValidationChecksContainmentDuplicatesAndOnlySelectedItems()
    {
        using var f = new Files();
        var plan = f.Plan("one.mkv", "Show/one.mkv", "one");
        var second = f.Add(plan, "two.mkv", "show/ONE.mkv", "two");
        Check.True(Transfer.Validate(plan).Count > 0, "Windows case-insensitive collisions must fail.");
        second.Selected = false;
        second.SourcePath = "missing";
        second.RelativeDestination = "../escape";
        Check.Equal(0, Transfer.Validate(plan).Count);
        plan.Items[0].SourcePath = f.Write("outside.mkv", "outside");
        Check.True(Transfer.Validate(plan).Count > 0);
    }

    public static async Task CancellationBeforeRunMakesNoChanges()
    {
        using var f = new Files();
        var plan = f.Plan("one.mkv", "one.mkv", "payload");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var result = await Transfer.RunAsync(plan, TransferMode.Move, f.Journals, cancellationToken: cancellation.Token);
        Check.True(result.Cancelled);
        Check.Equal(0, result.Completed);
        Check.True(File.Exists(plan.Items[0].SourcePath));
        Check.True(!Directory.Exists(f.Output));
    }

    public static async Task CancelBetweenItemsCanUndoCompletedMoves()
    {
        using var f = new Files();
        var plan = f.Plan("one.mkv", "one.mkv", "one");
        f.Add(plan, "two.mkv", "two.mkv", "two");
        using var cancellation = new CancellationTokenSource();
        var result = await Transfer.RunAsync(plan, TransferMode.Move, f.Journals,
            new InlineProgress(p => { if (p.Completed == 1) cancellation.Cancel(); }), cancellation.Token);
        Check.True(result.Cancelled);
        Check.Equal(1, result.Completed);
        Check.True(File.Exists(plan.Items[1].SourcePath));
        var undo = await Transfer.UndoAsync(result.JournalPath);
        Check.Equal(1, undo.Completed);
        Check.True(undo.Errors.Count == 0, string.Join("; ", undo.Errors));
        Check.Equal("one", File.ReadAllText(plan.Items[0].SourcePath));
        Check.Equal("two", File.ReadAllText(plan.Items[1].SourcePath));
    }

    public static async Task UndoRefusesChangedDestinationAndOccupiedOriginal()
    {
        using var f = new Files();
        var plan = f.Plan("one.mkv", "one.mkv", "before");
        var result = await Transfer.RunAsync(plan, TransferMode.Move, f.Journals);
        var path = f.Destination(plan);
        var originalWrite = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, "edited"); // Same length and restored timestamp defeats size-only checks.
        File.SetLastWriteTimeUtc(path, originalWrite);
        var undo = await Transfer.UndoAsync(result.JournalPath);
        Check.True(undo.Errors.Count > 0);
        Check.Equal("edited", File.ReadAllText(path));
        Check.True(!File.Exists(plan.Items[0].SourcePath));
        File.WriteAllText(path, "before");
        File.SetLastWriteTimeUtc(path, originalWrite);
        File.WriteAllText(plan.Items[0].SourcePath, "new original");
        undo = await Transfer.UndoAsync(result.JournalPath);
        Check.True(undo.Errors.Count > 0);
        Check.Equal("new original", File.ReadAllText(plan.Items[0].SourcePath));
        Check.Equal("before", File.ReadAllText(path));
    }

    public static async Task CopyUndoDoesNotDeleteAnyFile()
    {
        using var f = new Files();
        var plan = f.Plan("one.mkv", "one.mkv", "payload");
        var result = await Transfer.RunAsync(plan, TransferMode.Copy, f.Journals);
        var undo = await Transfer.UndoAsync(result.JournalPath);
        Check.True(undo.Errors.Count > 0);
        Check.Equal("payload", File.ReadAllText(plan.Items[0].SourcePath));
        Check.Equal("payload", File.ReadAllText(f.Destination(plan)));
    }

    public static async Task ReparseOutputIsRejected()
    {
        using var f = new Files();
        var plan = f.Plan("one.mkv", "linked/one.mkv", "payload");
        var elsewhere = Path.Combine(f.Root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateDirectory(f.Output);
        var link = Path.Combine(f.Output, "linked");
        if (OperatingSystem.IsWindows())
        {
            var info = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add("mklink");
            info.ArgumentList.Add("/J");
            info.ArgumentList.Add(link);
            info.ArgumentList.Add(elsewhere);
            using var process = Process.Start(info)!;
            await process.WaitForExitAsync();
            Check.Equal(0, process.ExitCode);
        }
        else Directory.CreateSymbolicLink(link, elsewhere);
        Check.True(Transfer.Validate(plan).Count > 0);
        var result = await Transfer.RunAsync(plan, TransferMode.Move, f.Journals);
        Check.True(result.Errors.Count > 0);
        Check.True(File.Exists(plan.Items[0].SourcePath));
        Check.True(!Directory.EnumerateFiles(elsewhere).Any());
        Directory.Delete(link);
    }

    public static async Task CompanionRequiresSelectedVideoAndMatchingEditedDestination()
    {
        using var f = new Files();
        var plan = f.Plan("one.mkv", "Shows/Renamed.mkv", "video");
        var sidecar = f.Add(plan, "one.eng.forced.srt", "Shows/Renamed.eng.forced.srt", "subtitle");
        sidecar.CompanionSourcePath = plan.Items[0].SourcePath;
        Check.Equal(0, Transfer.Validate(plan).Count);
        plan.Items[0].Selected = false;
        Check.True(Transfer.Validate(plan).Count > 0, "A selected sidecar requires its selected video.");
        plan.Items[0].Selected = true;
        sidecar.RelativeDestination = "Shows/Wrong.eng.forced.srt";
        var result = await Transfer.RunAsync(plan, TransferMode.Move, f.Journals);
        Check.True(result.Errors.Count > 0, "Edits must preserve the companion/video stem relationship.");
        Check.True(File.Exists(sidecar.SourcePath));
        Check.True(File.Exists(plan.Items[0].SourcePath));
        sidecar.RelativeDestination = "Shows/Renamed.eng.forced.srt";
        result = await Transfer.RunAsync(plan, TransferMode.Copy, f.Journals);
        Check.True(result.Errors.Count == 0, string.Join("; ", result.Errors));
        Check.Equal(2, result.Completed);
        Check.Equal("subtitle", File.ReadAllText(Path.Combine(f.Output, "Shows/Renamed.eng.forced.srt")));
    }

    public static async Task CrossVolumeMoveAndUndoVerifyBeforeDeletingSources()
    {
        using var f = new Files();
        using var destinationFiles = new Files(AppContext.BaseDirectory);
        if (Path.GetPathRoot(f.Root) == Path.GetPathRoot(destinationFiles.Root))
        {
            Console.WriteLine("SKIP cross-volume fixture: temp and build directory are on the same volume.");
            return;
        }
        var plan = f.Plan("one.mkv", "Shows/Example.mkv", "cross-volume payload");
        plan.OutputRoot = destinationFiles.Output;
        var result = await Transfer.RunAsync(plan, TransferMode.Move, f.Journals);
        Check.True(result.Errors.Count == 0, string.Join("; ", result.Errors));
        Check.Equal(1, result.Completed);
        Check.True(!File.Exists(plan.Items[0].SourcePath));
        var destination = Path.Combine(destinationFiles.Output, "Shows/Example.mkv");
        Check.Equal("cross-volume payload", File.ReadAllText(destination));
        var undo = await Transfer.UndoAsync(result.JournalPath);
        Check.True(undo.Errors.Count == 0, string.Join("; ", undo.Errors));
        Check.Equal(1, undo.Completed);
        Check.Equal("cross-volume payload", File.ReadAllText(plan.Items[0].SourcePath));
        Check.True(!File.Exists(destination));
    }

    public static async Task MidCopyCancellationRemovesOnlyTemporaryFileAndKeepsLockedOriginal()
    {
        using var f = new Files();
        var plan = f.Plan("large.mkv", "large.mkv", "");
        using (var source = new FileStream(plan.Items[0].SourcePath, FileMode.Open, FileAccess.Write)) source.SetLength(128L * 1024 * 1024);
        var file = new FileInfo(plan.Items[0].SourcePath);
        plan.Items[0].Size = file.Length;
        plan.Items[0].LastWriteUtcTicks = file.LastWriteTimeUtc.Ticks;
        using var cancellation = new CancellationTokenSource();
        var running = Transfer.RunAsync(plan, TransferMode.Copy, f.Journals, cancellationToken: cancellation.Token);
        bool partialSeen = false;
        for (var attempt = 0; attempt < 1000 && !running.IsCompleted; attempt++)
        {
            if (Directory.Exists(f.Output) && Directory.EnumerateFiles(f.Output, "*.partial").Any())
            {
                partialSeen = true;
                Check.Throws<IOException>(() => { using var writer = new FileStream(file.FullName, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); });
                cancellation.Cancel();
                break;
            }
            await Task.Delay(2);
        }
        var result = await running;
        Check.True(partialSeen, "Fixture must cancel during a real temporary-file copy.");
        Check.True(result.Cancelled);
        Check.Equal(0, result.Completed);
        Check.Equal(128L * 1024 * 1024, new FileInfo(file.FullName).Length);
        Check.True(!File.Exists(f.Destination(plan)));
        Check.True(!Directory.EnumerateFiles(f.Output, "*.partial").Any(), "Only the operation's partial should be removed.");
    }

    public static async Task ChangedSecondFileStopsPartialBatchAndFirstMoveRemainsUndoable()
    {
        using var f = new Files();
        var plan = f.Plan("one.mkv", "one.mkv", "one");
        var second = f.Add(plan, "two.mkv", "two.mkv", "two");
        var result = await Transfer.RunAsync(plan, TransferMode.Move, f.Journals,
            new InlineProgress(p => { if (p.Completed == 1) File.WriteAllText(second.SourcePath, "changed after preflight"); }));
        Check.Equal(1, result.Completed);
        Check.True(result.Errors.Count > 0);
        Check.Equal("changed after preflight", File.ReadAllText(second.SourcePath));
        Check.True(!File.Exists(Path.Combine(f.Output, "two.mkv")));
        var undo = await Transfer.UndoAsync(result.JournalPath);
        Check.True(undo.Errors.Count == 0, string.Join("; ", undo.Errors));
        Check.Equal(1, undo.Completed);
        Check.Equal("one", File.ReadAllText(plan.Items[0].SourcePath));
    }

    public static async Task MissingCompletionRecordCanRecoverAtomicMoveAndInterruptedUndo()
    {
        using var f = new Files();
        var plan = f.Plan("one.mkv", "one.mkv", "recover");
        var move = await Transfer.RunAsync(plan, TransferMode.Move, f.Journals);
        var lines = File.ReadAllLines(move.JournalPath);
        File.WriteAllLines(move.JournalPath, lines.Take(lines.Length - 1));
        var undo = await Transfer.UndoAsync(move.JournalPath);
        Check.True(undo.Errors.Count == 0, string.Join("; ", undo.Errors));
        Check.Equal(1, undo.Completed);
        Check.Equal("recover", File.ReadAllText(plan.Items[0].SourcePath));
        lines = File.ReadAllLines(move.JournalPath);
        File.WriteAllLines(move.JournalPath, lines.Take(lines.Length - 1));
        var recovery = await Transfer.UndoAsync(move.JournalPath);
        Check.Equal(0, recovery.Errors.Count);
        Check.Equal(0, recovery.Completed);
        var repeated = await Transfer.UndoAsync(move.JournalPath);
        Check.Equal(0, repeated.Errors.Count);
        Check.Equal(0, repeated.Completed);
        Check.Equal("recover", File.ReadAllText(plan.Items[0].SourcePath));
    }

    public static async Task UndoPreflightsAllItemsAndRejectsTornJournal()
    {
        using var f = new Files();
        var plan = f.Plan("one.mkv", "one.mkv", "one");
        f.Add(plan, "two.mkv", "two.mkv", "two");
        var move = await Transfer.RunAsync(plan, TransferMode.Move, f.Journals);
        File.WriteAllText(f.Destination(plan), "changed");
        var undo = await Transfer.UndoAsync(move.JournalPath);
        Check.True(undo.Errors.Count > 0);
        Check.Equal(0, undo.Completed);
        Check.True(File.Exists(Path.Combine(f.Output, "two.mkv")));
        Check.True(!File.Exists(plan.Items[1].SourcePath));
        File.AppendAllText(move.JournalPath, "{\"Kind\":\"torn");
        undo = await Transfer.UndoAsync(move.JournalPath);
        Check.True(undo.Errors.Count > 0);
        Check.Equal(0, undo.Completed);
        Check.True(File.Exists(Path.Combine(f.Output, "two.mkv")));
    }
    public static async Task AtomicMoveLocksSourceAgainstPathReplacementWhileHashing()
    {
        using var f = new Files();
        var plan = f.Plan("large.mkv", "large.mkv", "");
        using (var source = new FileStream(plan.Items[0].SourcePath, FileMode.Open, FileAccess.Write)) source.SetLength(128L * 1024 * 1024);
        var file = new FileInfo(plan.Items[0].SourcePath);
        plan.Items[0].Size = file.Length;
        plan.Items[0].LastWriteUtcTicks = file.LastWriteTimeUtc.Ticks;
        using var cancellation = new CancellationTokenSource();
        var running = Transfer.RunAsync(plan, TransferMode.Move, f.Journals, cancellationToken: cancellation.Token);
        var denied = false;
        try { File.Move(file.FullName, file.FullName + ".swapped", false); }
        catch (IOException) { denied = true; }
        cancellation.Cancel();
        await running;
        Check.True(denied, "The verified source must deny path replacement throughout move hashing.");
        Check.True(File.Exists(file.FullName));
    }
    private sealed class InlineProgress(Action<TransferProgress> action) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => action(value);
    }

    private sealed class Files : IDisposable
    {
        public string Root { get; }
        private readonly string cleanupParent;
        public string Input => Path.Combine(Root, "input");
        public string Output => Path.Combine(Root, "output");
        public string Journals => Path.Combine(Root, "journals");
        public Files(string? parent = null) { cleanupParent = Path.GetFullPath(parent ?? Path.GetTempPath()); Root = Path.Combine(cleanupParent, "ezra-tests-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(Input); }
        public string Write(string relative, string content)
        {
            var path = Path.Combine(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }
        public RenamePlan Plan(string source, string destination, string content)
        {
            var plan = new RenamePlan { InputRoot = Input, OutputRoot = Output };
            Add(plan, source, destination, content);
            return plan;
        }
        public PlanItem Add(RenamePlan plan, string source, string destination, string content)
        {
            var path = Write("input/" + source, content);
            var file = new FileInfo(path);
            var item = new PlanItem { SourcePath = path, RelativeDestination = destination, Size = file.Length, LastWriteUtcTicks = file.LastWriteTimeUtc.Ticks };
            plan.Items.Add(item);
            return item;
        }
        public string Destination(RenamePlan plan) => Path.Combine(Output, plan.Items[0].RelativeDestination.Replace('/', Path.DirectorySeparatorChar));
        public void Dispose()
        {
            // Only this fixture's unique temp directory is eligible for cleanup.
            var full = Path.GetFullPath(Root);
            var temp = cleanupParent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(full).StartsWith("ezra-tests-", StringComparison.Ordinal))
                throw new InvalidOperationException("Unsafe test cleanup path.");
            if (Directory.Exists(full)) Directory.Delete(full, true);
        }
    }
}
