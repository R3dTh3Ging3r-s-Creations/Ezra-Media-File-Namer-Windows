using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Ezra;

/// <summary>No-overwrite transfers. A stopped batch keeps its durable journal and completed files.</summary>
public static class Transfer
{
    private const int MaximumPathLength = 240;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = false };

    public static List<string> Validate(RenamePlan plan)
    {
        var errors = new List<string>();
        try
        {
            var input = Root(plan.InputRoot);
            var output = Root(plan.OutputRoot);
            if (Paths.Equals(input, output)) throw new IOException("Input and output folders must be different.");
            if (!Directory.Exists(input)) throw new IOException($"Input folder does not exist: {input}");
            RejectReparseAncestors(input);
            RejectReparseAncestors(output);
            var destinations = new HashSet<string>(Paths);
            var sources = new HashSet<string>(Paths);
            foreach (var item in plan.Items.Where(i => i.Selected))
            {
                try
                {
                    var source = Source(item.SourcePath, input);
                    var destination = Destination(item.RelativeDestination, output);
                    if (!sources.Add(source)) throw new IOException("The same source is selected more than once.");
                    if (!destinations.Add(destination)) throw new IOException("Two selected files have the same destination (ignoring case).");
                    CheckCompanion(item, plan, input, output);
                    CheckSource(source, item.Size, item.LastWriteUtcTicks);
                    CheckDestination(destination);
                    if (Paths.Equals(source, destination)) throw new IOException("Source and destination are the same file.");
                }
                catch (Exception e) when (Expected(e)) { errors.Add($"{item.SourcePath}: {e.Message}"); }
            }
            foreach (var path in destinations)
            {
                var ancestor = Path.GetDirectoryName(path);
                while (ancestor != null && Within(ancestor, output))
                {
                    if (destinations.Contains(ancestor)) errors.Add($"A destination file is also a required folder: {ancestor}");
                    ancestor = Path.GetDirectoryName(ancestor);
                }
            }
        }
        catch (Exception e) when (Expected(e)) { errors.Add(e.Message); }
        return errors;
    }

    public static async Task<TransferResult> RunAsync(RenamePlan plan, TransferMode mode, string journalDirectory,
        IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var result = new TransferResult();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Enum.IsDefined(mode)) throw new IOException("Unknown transfer mode.");
            var snapshot = new RenamePlan
            {
                InputRoot = plan.InputRoot, OutputRoot = plan.OutputRoot,
                Items = plan.Items.Where(i => i.Selected).Select(i => new PlanItem
                {
                    SourcePath = i.SourcePath, RelativeDestination = i.RelativeDestination, CompanionSourcePath = i.CompanionSourcePath,
                    Size = i.Size, LastWriteUtcTicks = i.LastWriteUtcTicks
                }).ToList()
            };
            result.Errors.AddRange(Validate(snapshot));
            if (result.Errors.Count > 0 || snapshot.Items.Count == 0) return result;
            var input = Root(snapshot.InputRoot);
            var output = Root(snapshot.OutputRoot);
            var logs = Root(journalDirectory);
            RejectReparseAncestors(logs);
            var operations = snapshot.Items.Select((item, index) => new Entry
            {
                Id = index + 1, Source = Source(item.SourcePath, input), Destination = Destination(item.RelativeDestination, output),
                Size = item.Size, LastWriteUtcTicks = item.LastWriteUtcTicks,
                Atomic = mode == TransferMode.Move && SameVolume(item.SourcePath, output)
            }).ToList();
            EnsureSpace(output, operations.Where(e => !e.Atomic).Aggregate(0L, (total, e) => checked(total + e.Size)));
            cancellationToken.ThrowIfCancellationRequested();
            CreateDirectoryChecked(logs);
            var journalPath = Path.Combine(logs, $"transfer-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.jsonl");
            using var journal = new FileStream(journalPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
            result.JournalPath = journalPath;
            Append(journal, new Entry { Kind = "session", Version = 1, Mode = mode, InputRoot = input, OutputRoot = output });
            foreach (var operation in operations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CheckSource(operation.Source, operation.Size, operation.LastWriteUtcTicks);
                CheckDestination(operation.Destination);
                await Execute(operation, mode, journal, cancellationToken).ConfigureAwait(false);
                result.Completed++;
                progress?.Report(new TransferProgress(result.Completed, operations.Count, operation.Destination));
            }
        }
        catch (OperationCanceledException) { result.Cancelled = true; }
        catch (Exception e) when (Expected(e)) { result.Errors.Add(e.Message); }
        return result;
    }

    public static async Task<TransferResult> UndoAsync(string journalPath, IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var result = new TransferResult();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            journalPath = Absolute(journalPath);
            RejectReparseAncestors(journalPath);
            // Active transfers and other undo writers deny concurrent write access.
            using var journal = new FileStream(journalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.WriteThrough);
            result.JournalPath = journalPath;
            var entries = ReadJournal(journal);
            var session = entries[0];
            if (session.Kind != "session" || session.Version != 1 || !Enum.IsDefined(session.Mode))
                throw new IOException("This is not a supported transfer journal.");
            if (session.Mode != TransferMode.Move) throw new IOException("Undo is available for move journals only. Copy outputs and originals are kept.");
            var input = Root(session.InputRoot);
            var output = Root(session.OutputRoot);
            if (Paths.Equals(input, output)) throw new IOException("Journal input and output folders are identical.");
            RejectReparseAncestors(input);
            RejectReparseAncestors(output);
            var operations = ReadOperations(entries, input, output);
            var pending = new List<Entry>();
            var recovered = new List<Entry>();
            foreach (var operation in operations.AsEnumerable().Reverse())
            {
                if (operation.Undone) continue;
                var originalExists = Exists(operation.Source);
                var destinationExists = Exists(operation.Destination);
                if (operation.UndoStarted && originalExists && !destinationExists)
                {
                    await CheckFingerprint(operation.Source, operation, operation.UndoIdentity, cancellationToken).ConfigureAwait(false);
                    recovered.Add(operation);
                    continue;
                }
                if (!operation.Finished && originalExists && !destinationExists) continue;
                if (originalExists) throw new IOException($"Cannot undo because the original path is occupied: {operation.Source}");
                if (!destinationExists) throw new IOException($"Cannot undo because the transferred file is missing: {operation.Destination}");
                if (string.IsNullOrEmpty(operation.TargetIdentity) && !operation.Atomic)
                    throw new IOException($"Incomplete move has no verified output identity; review the journal manually: {operation.Destination}");
                CheckDestination(operation.Source);
                await CheckFingerprint(operation.Destination, operation, operation.Atomic ? operation.Identity : operation.TargetIdentity, cancellationToken).ConfigureAwait(false);
                pending.Add(operation);
            }
            EnsureSpace(input, pending.Where(e => !SameVolume(e.Destination, input)).Aggregate(0L, (total, e) => checked(total + e.Size)));
            foreach (var operation in recovered)
            {
                var record = Reverse(operation);
                record.Kind = "undo-complete";
                record.TargetIdentity = operation.UndoIdentity;
                Append(journal, record);
            }
            foreach (var operation in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Execute(Reverse(operation), TransferMode.Move, journal, cancellationToken, undo: true).ConfigureAwait(false);
                result.Completed++;
                progress?.Report(new TransferProgress(result.Completed, pending.Count, operation.Source));
            }
        }
        catch (OperationCanceledException) { result.Cancelled = true; }
        catch (Exception e) when (Expected(e)) { result.Errors.Add(e.Message); }
        return result;
    }

    private static Entry Reverse(Entry operation) => new()
    {
        Id = operation.Id, Source = operation.Destination, Destination = operation.Source,
        Size = operation.Size, LastWriteUtcTicks = operation.LastWriteUtcTicks, Sha256 = operation.Sha256,
        Identity = operation.Atomic ? operation.Identity : operation.TargetIdentity,
        Atomic = SameVolume(operation.Destination, operation.Source)
    };

    private static async Task Execute(Entry operation, TransferMode mode, FileStream journal, CancellationToken cancellation, bool undo = false)
    {
        string? temporary = null;
        string temporaryIdentity = "";
        bool published = false;
        // Cross-volume move handles exclude source writes and path deletion, then delete by that exact handle.
        using var source = OpenSource(operation.Source, mode == TransferMode.Move, false);
        var before = Fingerprint(source, operation.Source);
        if (before.Size != operation.Size || before.Ticks != operation.LastWriteUtcTicks)
            throw new IOException($"Source changed since preview: {operation.Source}");
        if (!string.IsNullOrEmpty(operation.Identity) && before.Identity != operation.Identity)
            throw new IOException($"File identity changed: {operation.Source}");
        var sha = Convert.ToHexString(await SHA256.HashDataAsync(source, cancellation).ConfigureAwait(false));
        if (!string.IsNullOrEmpty(operation.Sha256) && sha != operation.Sha256)
            throw new IOException($"File content changed: {operation.Source}");
        operation.Identity = before.Identity;
        operation.Sha256 = sha;
        operation.Kind = undo ? "undo-intent" : "intent";
        Append(journal, operation);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            CheckOpenSource(source, operation);
            CheckDestination(operation.Destination);
            CreateDirectoryChecked(Path.GetDirectoryName(operation.Destination)!);
            CheckDestination(operation.Destination);
            if (operation.Atomic)
            {
                // Complete the rename and its durable record before observing subsequent cancellation.
                RenameLocked(source, operation.Source, operation.Destination);
                published = true;
                var after = Fingerprint(source, operation.Destination);
                operation.TargetIdentity = after.Identity;
                if (after.Size != operation.Size || after.Ticks != operation.LastWriteUtcTicks || after.Identity != operation.Identity)
                    throw new IOException($"Moved file changed during transfer; inspect the journal: {operation.Destination}");
                using var destination = OpenSource(operation.Destination, false, true);
                if (Fingerprint(destination, operation.Destination).Identity != operation.Identity)
                    throw new IOException($"Destination identity differs after rename: {operation.Destination}");
            }
            else
            {
                temporary = Path.Combine(Path.GetDirectoryName(operation.Destination)!, $".ezra-{Guid.NewGuid():N}.partial");
                CheckDestination(temporary);
                using (var target = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1024 * 1024, FileOptions.SequentialScan))
                {
                    temporaryIdentity = Fingerprint(target, temporary).Identity;
                    source.Position = 0;
                    using var copiedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[1024 * 1024];
                    int count;
                    while ((count = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false)) != 0)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
                        copiedHash.AppendData(buffer, 0, count);
                    }
                    target.Flush(true);
                    if (Convert.ToHexString(copiedHash.GetHashAndReset()) != operation.Sha256)
                        throw new IOException($"Source content changed while copying: {operation.Source}");
                    target.Position = 0;
                    var targetHash = Convert.ToHexString(await SHA256.HashDataAsync(target, cancellation).ConfigureAwait(false));
                    if (target.Length != operation.Size || targetHash != operation.Sha256)
                        throw new IOException($"Copied file failed SHA-256 verification: {operation.Destination}");
                    CheckOpenSource(source, operation);
                }
                File.SetLastWriteTimeUtc(temporary, new DateTime(operation.LastWriteUtcTicks, DateTimeKind.Utc));
                operation.Temporary = temporary;
                operation.TargetIdentity = temporaryIdentity;
                operation.Kind = undo ? "undo-prepared" : "prepared";
                Append(journal, operation);
                cancellation.ThrowIfCancellationRequested();
                CheckOpenSource(source, operation);
                CheckDestination(operation.Destination);
                RejectReparseAncestors(temporary);
                using var verified = OpenSource(temporary, true, false);
                var verifiedInfo = Fingerprint(verified, temporary);
                if (verifiedInfo.Identity != temporaryIdentity || verifiedInfo.Size != operation.Size || verifiedInfo.Ticks != operation.LastWriteUtcTicks)
                    throw new IOException("Verified temporary file changed before publication.");
                var finalHash = Convert.ToHexString(await SHA256.HashDataAsync(verified, cancellation).ConfigureAwait(false));
                if (finalHash != operation.Sha256) throw new IOException("Verified temporary file content changed before publication.");
                RenameLocked(verified, temporary, operation.Destination);
                published = true;
                using var destination = OpenSource(operation.Destination, false, true);
                if (Fingerprint(destination, operation.Destination).Identity != temporaryIdentity)
                    throw new IOException($"Destination identity differs after publication: {operation.Destination}");
                operation.Kind = undo ? "undo-published" : "published";
                Append(journal, operation);
                if (mode == TransferMode.Move)
                {
                    CheckOpenSource(source, operation);
                    DeleteLockedSource(source, operation.Source);
                }
            }
            operation.Kind = undo ? "undo-complete" : "complete";
            Append(journal, operation);
        }
        finally
        {
            if (temporary != null && !published)
            {
                try
                {
                    RejectReparseAncestors(temporary);
                    if (File.Exists(temporary))
                    {
                        using var temp = OpenSource(temporary, true, false);
                        if (Fingerprint(temp, temporary).Identity == temporaryIdentity) DeleteLockedSource(temp, temporary);
                    }
                }
                catch (Exception e) when (Expected(e)) { /* Keep uncertain partial files rather than deleting them. */ }
            }
        }
    }

    private static List<Entry> ReadJournal(FileStream journal)
    {
        if (journal.Length > 64 * 1024 * 1024) throw new IOException("Journal is too large to safely read.");
        using var reader = new StreamReader(journal, new UTF8Encoding(false, true), false, 4096, leaveOpen: true);
        var content = reader.ReadToEnd();
        var lastNewline = content.LastIndexOf('\n');
        if (lastNewline < 0) throw new IOException("Journal has no complete records.");
        if (lastNewline + 1 != content.Length)
            throw new IOException("Journal ends with an incomplete record. Keep it for manual recovery; undo changed no files.");
        var entries = content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<Entry>(line, Json) ?? throw new IOException("Invalid journal record.")).ToList();
        if (entries.Count == 0) throw new IOException("Journal is empty.");
        journal.Position = journal.Length;
        return entries;
    }

    private static List<Entry> ReadOperations(List<Entry> entries, string input, string output)
    {
        var operations = new Dictionary<int, Entry>();
        var sources = new HashSet<string>(Paths);
        var destinations = new HashSet<string>(Paths);
        foreach (var entry in entries.Skip(1))
        {
            if (entry.Kind == "intent")
            {
                if (entry.Id < 1 || operations.ContainsKey(entry.Id)) throw new IOException("Journal contains duplicate operation IDs.");
                entry.Source = Source(entry.Source, input);
                var destination = Absolute(entry.Destination);
                if (!Within(destination, output)) throw new IOException("Journal destination is outside its output folder.");
                entry.Destination = Destination(Path.GetRelativePath(output, destination), output);
                if (!sources.Add(entry.Source) || !destinations.Add(entry.Destination)) throw new IOException("Journal contains duplicate file paths.");
                if (entry.Size < 0 || entry.LastWriteUtcTicks <= 0 || entry.LastWriteUtcTicks > DateTime.MaxValue.Ticks ||
                    entry.Sha256.Length != 64 || !entry.Sha256.All(Uri.IsHexDigit) || string.IsNullOrEmpty(entry.Identity))
                    throw new IOException("Journal contains an invalid fingerprint.");
                if (entry.Atomic && !SameVolume(entry.Source, entry.Destination)) throw new IOException("Journal contains an invalid atomic move.");
                operations.Add(entry.Id, entry);
                continue;
            }
            if (!operations.TryGetValue(entry.Id, out var operation)) throw new IOException("Journal record has no matching intent.");
            bool undo = entry.Kind.StartsWith("undo-", StringComparison.Ordinal);
            if (!Paths.Equals(entry.Source, undo ? operation.Destination : operation.Source) ||
                !Paths.Equals(entry.Destination, undo ? operation.Source : operation.Destination) ||
                entry.Size != operation.Size || entry.LastWriteUtcTicks != operation.LastWriteUtcTicks || entry.Sha256 != operation.Sha256)
                throw new IOException("Journal records disagree about an operation.");
            switch (entry.Kind)
            {
                case "prepared":
                case "published":
                case "complete":
                    if (operation.UndoStarted || operation.Undone) throw new IOException("Journal has a transfer after undo started.");
                    if (string.IsNullOrEmpty(entry.TargetIdentity) || (operation.Atomic && entry.TargetIdentity != operation.Identity))
                        throw new IOException("Journal output identity is missing or inconsistent.");
                    if (!string.IsNullOrEmpty(operation.TargetIdentity) && operation.TargetIdentity != entry.TargetIdentity)
                        throw new IOException("Journal output identities disagree.");
                    operation.TargetIdentity = entry.TargetIdentity;
                    if (entry.Kind == "complete") operation.Finished = true;
                    break;
                case "undo-intent":
                    operation.UndoStarted = true;
                    operation.UndoIdentity = entry.Atomic ? entry.Identity : "";
                    break;
                case "undo-prepared":
                case "undo-published":
                    if (!operation.UndoStarted || string.IsNullOrEmpty(entry.TargetIdentity)) throw new IOException("Journal undo preparation is invalid.");
                    operation.UndoIdentity = entry.TargetIdentity;
                    break;
                case "undo-complete":
                    if (!operation.UndoStarted) throw new IOException("Journal undo completion has no intent.");
                    operation.Undone = true;
                    break;
                default: throw new IOException($"Unsupported journal record: {entry.Kind}");
            }
        }
        return operations.Values.ToList();
    }

    private static async Task CheckFingerprint(string path, Entry operation, string identity, CancellationToken cancellation)
    {
        CheckSource(path, operation.Size, operation.LastWriteUtcTicks);
        using var stream = OpenSource(path, false, false);
        var file = Fingerprint(stream, path);
        if (string.IsNullOrEmpty(identity) || file.Identity != identity) throw new IOException($"File identity changed; undo stopped: {path}");
        if (Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false)) != operation.Sha256)
            throw new IOException($"File content changed; undo stopped: {path}");
    }

    private static void Append(FileStream journal, Entry entry)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, Json) + "\n");
        journal.Write(bytes);
        journal.Flush(true);
    }

    private static string Root(string path)
    {
        var full = Absolute(path);
        if (File.Exists(full)) throw new IOException($"A folder path refers to a file: {full}");
        return Path.TrimEndingDirectorySeparator(full);
    }

    private static string Absolute(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new IOException("Folder and source paths must be absolute.");
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new IOException("Device and extended-length paths are not supported.");
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        foreach (var part in full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            ValidateComponent(part);
        return full;
    }

    private static string Source(string path, string root)
    {
        var full = Absolute(path);
        if (!Within(full, root)) throw new IOException("Source is outside the input folder.");
        if (full.Length > MaximumPathLength) throw new IOException($"Source path exceeds {MaximumPathLength} characters.");
        return full;
    }

    private static string Destination(string relative, string root)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.StartsWith('\\') || relative.StartsWith('/'))
            throw new IOException("Destination must be a relative file path.");
        var parts = relative.Split(['/', '\\']);
        foreach (var part in parts) ValidateComponent(part);
        var full = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
        if (!Within(full, root)) throw new IOException("Destination is outside the output folder.");
        if (full.Length > MaximumPathLength) throw new IOException($"Destination exceeds {MaximumPathLength} characters.");
        return full;
    }

    private static void ValidateComponent(string component)
    {
        if (string.IsNullOrWhiteSpace(component) || component is "." or ".." || component.EndsWith('.') || component.EndsWith(' ') ||
            component.Any(c => c < 32 || "<>:\"/\\|?*".Contains(c)))
            throw new IOException($"Invalid Windows path component: '{component}'.");
        var stem = component.Split('.')[0].TrimEnd(' ');
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                "123456789¹²³".Contains(stem[3])))
            throw new IOException($"Reserved Windows file name: '{component}'.");
    }

    private static bool Within(string path, string root) => path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static bool SameVolume(string first, string second) => Paths.Equals(Path.GetPathRoot(Absolute(first)), Path.GetPathRoot(Absolute(second)));
    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static void RejectReparseAncestors(string path)
    {
        string? current = Absolute(path);
        bool leaf = true;
        while (current != null)
        {
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException($"Reparse points, junctions, and symbolic links are not allowed: {current}");
                if (!leaf && (attributes & FileAttributes.Directory) == 0) throw new IOException($"A required parent folder is a file: {current}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            leaf = false;
            current = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(current));
        }
    }

    private static void CheckSource(string path, long size, long ticks)
    {
        RejectReparseAncestors(path);
        var info = new FileInfo(path);
        if (!info.Exists || (info.Attributes & FileAttributes.Directory) != 0) throw new IOException($"Source file does not exist: {path}");
        if (size < 0 || ticks <= 0 || info.Length != size || info.LastWriteTimeUtc.Ticks != ticks)
            throw new IOException($"Source changed since preview: {path}");
    }

    private static void CheckDestination(string path)
    {
        RejectReparseAncestors(path);
        if (Exists(path)) throw new IOException($"Destination already exists; files are never overwritten: {path}");
    }

    private static void CreateDirectoryChecked(string directory)
    {
        RejectReparseAncestors(directory);
        if (Directory.Exists(directory)) return;
        var parent = Path.GetDirectoryName(directory) ?? throw new IOException("Cannot create a drive root.");
        if (!Directory.Exists(parent)) CreateDirectoryChecked(parent);
        RejectReparseAncestors(parent);
        Directory.CreateDirectory(directory);
        RejectReparseAncestors(directory);
    }

    private static void EnsureSpace(string output, long required)
    {
        if (required <= 0) return;
        var ancestor = output;
        while (!Directory.Exists(ancestor)) ancestor = Path.GetDirectoryName(ancestor) ?? throw new IOException("No existing output volume was found.");
        RejectReparseAncestors(ancestor);
        long available;
        if (OperatingSystem.IsWindows())
        {
            if (!GetDiskFreeSpaceExW(ancestor, out var free, out _, out _)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot check available output space.");
            available = free > long.MaxValue ? long.MaxValue : (long)free;
        }
        else available = new DriveInfo(Path.GetPathRoot(ancestor)!).AvailableFreeSpace;
        if (available < required) throw new IOException($"Insufficient output space: need {required:N0} bytes, available {available:N0} bytes.");
    }

    private static FileStream OpenSource(string path, bool allowHandleDelete, bool allowRename)
    {
        RejectReparseAncestors(path);
        if (OperatingSystem.IsWindows() && allowHandleDelete)
        {
            var handle = CreateFileW(path, 0x80000000 | 0x00010000, 1, IntPtr.Zero, 3, 0x08000000 | 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error, $"Cannot lock source: {path}"); }
            try { return new FileStream(handle, FileAccess.Read); }
            catch { handle.Dispose(); throw; }
        }
        return new FileStream(path, FileMode.Open, FileAccess.Read, allowRename ? FileShare.Read | FileShare.Delete : FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
    }

    private static (long Size, long Ticks, string Identity) Fingerprint(FileStream stream, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetFileInformationByHandle(stream.SafeFileHandle, out var info)) throw new Win32Exception(Marshal.GetLastWin32Error());
            if ((info.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) throw new IOException($"Expected a regular media file: {path}");
            var fileTime = ((long)info.WriteTimeHigh << 32) | info.WriteTimeLow;
            var size = ((long)info.SizeHigh << 32) | info.SizeLow;
            return (size, DateTime.FromFileTimeUtc(fileTime).Ticks, $"{info.VolumeSerial:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}");
        }
        return (stream.Length, File.GetLastWriteTimeUtc(path).Ticks, "portable:" + File.GetCreationTimeUtc(path).Ticks);
    }

    private static void CheckOpenSource(FileStream source, Entry operation)
    {
        RejectReparseAncestors(operation.Source);
        var current = Fingerprint(source, operation.Source);
        if (current.Size != operation.Size || current.Ticks != operation.LastWriteUtcTicks || current.Identity != operation.Identity)
            throw new IOException($"Source changed during transfer: {operation.Source}");
        using var path = OpenSource(operation.Source, false, true);
        if (Fingerprint(path, operation.Source).Identity != operation.Identity)
            throw new IOException($"Source path was replaced during transfer: {operation.Source}");
    }

    private static void DeleteLockedSource(FileStream source, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var disposition = new FileDisposition { DeleteFile = true };
            if (!SetFileInformationByHandle(source.SafeFileHandle, 4, ref disposition, 1))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Verified output was kept, but the source could not be removed: {path}");
        }
        else File.Delete(path);
    }

    private static void CheckCompanion(PlanItem companion, RenamePlan plan, string input, string output)
    {
        if (string.IsNullOrEmpty(companion.CompanionSourcePath)) return;
        var videoPath = Source(companion.CompanionSourcePath, input);
        var video = plan.Items.FirstOrDefault(i => i.Selected && Paths.Equals(Absolute(i.SourcePath), videoPath));
        if (video == null || !string.IsNullOrEmpty(video.CompanionSourcePath))
            throw new IOException("A selected companion file requires its selected source video.");
        var videoStem = Path.ChangeExtension(videoPath, null);
        var companionStem = Path.ChangeExtension(Absolute(companion.SourcePath), null);
        if (!Paths.Equals(videoStem, companionStem) && !companionStem.StartsWith(videoStem + ".", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Companion source name does not match its associated video.");
        var suffix = companionStem[videoStem.Length..];
        var expected = Path.ChangeExtension(Destination(video.RelativeDestination, output), null) + suffix + Path.GetExtension(companion.SourcePath);
        if (!Paths.Equals(Destination(companion.RelativeDestination, output), expected))
            throw new IOException("Companion destination must follow its video's destination and keep its original language/forced suffix and extension.");
    }

    private static void RenameLocked(FileStream source, string original, string destination)
    {
        if (!OperatingSystem.IsWindows()) { File.Move(original, destination, false); return; }
        var name = Encoding.Unicode.GetBytes(destination);
        // FILE_RENAME_INFO: DWORD flags, aligned HANDLE root, DWORD byte length, UTF-16 filename.
        var rootOffset = IntPtr.Size == 8 ? 8 : 4;
        var lengthOffset = rootOffset + IntPtr.Size;
        var nameOffset = lengthOffset + 4;
        var size = checked(nameOffset + name.Length + 2);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            for (int i = 0; i < nameOffset; i++) Marshal.WriteByte(buffer, i, 0);
            Marshal.WriteIntPtr(buffer, rootOffset, IntPtr.Zero);
            Marshal.WriteInt32(buffer, lengthOffset, name.Length);
            Marshal.Copy(name, 0, IntPtr.Add(buffer, nameOffset), name.Length);
            Marshal.WriteInt16(buffer, nameOffset + name.Length, 0);
            // Flags = 0 means ReplaceIfExists is false. The open source denies rename/delete by other processes.
            if (!SetFileInformationByHandleBuffer(source.SafeFileHandle, 3, buffer, (uint)size))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot move without overwrite (Windows error {Marshal.GetLastWin32Error()}): {original} -> {destination}");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    private static bool Expected(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException or
        NotSupportedException or Win32Exception or JsonException or OverflowException or InvalidOperationException;

    private sealed class Entry
    {
        public string Kind { get; set; } = "";
        public int Version { get; set; }
        public TransferMode Mode { get; set; }
        public string InputRoot { get; set; } = "";
        public string OutputRoot { get; set; } = "";
        public int Id { get; set; }
        public string Source { get; set; } = "";
        public string Destination { get; set; } = "";
        public long Size { get; set; }
        public long LastWriteUtcTicks { get; set; }
        public string Sha256 { get; set; } = "";
        public string Identity { get; set; } = "";
        public string TargetIdentity { get; set; } = "";
        public string Temporary { get; set; } = "";
        public bool Atomic { get; set; }
        [System.Text.Json.Serialization.JsonIgnore] public bool Finished { get; set; }
        [System.Text.Json.Serialization.JsonIgnore] public bool UndoStarted { get; set; }
        [System.Text.Json.Serialization.JsonIgnore] public bool Undone { get; set; }
        [System.Text.Json.Serialization.JsonIgnore] public string UndoIdentity { get; set; } = "";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileInfo
    {
        public uint Attributes;
        public uint CreationTimeLow, CreationTimeHigh, AccessTimeLow, AccessTimeHigh, WriteTimeLow, WriteTimeHigh;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileDisposition { [MarshalAs(UnmanagedType.U1)] public bool DeleteFile; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out NativeFileInfo information);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref FileDisposition information, uint size);
    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandleBuffer(SafeFileHandle handle, int informationClass, IntPtr information, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);
}
