using Ezra;

try
{
    if (args.Length == 0 || args[0] is "--help" or "help")
    {
        Console.WriteLine("Ezra Media File Namer\n\npreview --input FOLDER --output FOLDER [--reference FOLDER] [--online] [--catalog FILE.json] [--kind auto|tv|movie] [--review-duplicates] --plan FILE.json\napply --plan FILE.json --mode copy|move [--logs FOLDER]\nundo --journal FILE.jsonl\n\nPreview never changes media. Apply only accepts a saved, reviewable plan. No overwrites.\nTV metadata: https://www.tvmaze.com/api (CC BY-SA)");
        return 0;
    }
    string? Option(string name) { int index = Array.IndexOf(args, name); return index >= 0 && index + 1 < args.Length ? args[index + 1] : null; }
    string Required(string name) => Option(name) ?? throw new ArgumentException("Missing " + name);
    using var cancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    var reporter = new Progress<TransferProgress>(p => Console.WriteLine($"[{p.Completed}/{p.Total}] {p.Message}"));
    switch (args[0].ToLowerInvariant())
    {
        case "preview":
            if (!Path.GetExtension(Required("--plan")).Equals(".json", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("--plan must end with .json; a separate .csv preview is created alongside it.");
            var kind = (Option("--kind") ?? "auto").ToLowerInvariant() switch { "auto" => MediaKind.Auto, "tv" => MediaKind.Tv, "movie" => MediaKind.Movie, _ => throw new ArgumentException("kind must be auto, tv or movie") };
            var plan = await Catalog.CreatePlanAsync(Required("--input"), Required("--output"), kind, Option("--reference") ?? "", args.Contains("--online"), !args.Contains("--review-duplicates"), new Progress<string>(Console.WriteLine), cancellation.Token, Option("--catalog"));
            var planPath = Path.GetFullPath(Required("--plan"));
            Directory.CreateDirectory(Path.GetDirectoryName(planPath)!);
            Catalog.SavePlan(plan, planPath); Catalog.ExportCsv(plan, Path.ChangeExtension(planPath, ".csv"));
            foreach (var item in plan.Items) Console.WriteLine($"{(item.Selected ? "USE " : "SKIP")} {item.Status}: {Path.GetFileName(item.SourcePath)} => {item.RelativeDestination} [{item.Note}]");
            foreach (var warning in plan.Warnings) Console.WriteLine("WARNING: " + warning);
            Console.WriteLine($"{plan.Items.Count(i => i.Selected)} selected / {plan.Items.Count} files. Plan: {planPath}");
            break;
        case "apply":
            var loaded = Catalog.LoadPlan(Required("--plan"));
            var mode = Required("--mode").ToLowerInvariant() switch { "copy" => TransferMode.Copy, "move" => TransferMode.Move, _ => throw new ArgumentException("mode must be copy or move") };
            var result = await Transfer.RunAsync(loaded, mode, Path.GetFullPath(Option("--logs") ?? Path.Combine(AppContext.BaseDirectory, "data", "runs")), reporter, cancellation.Token);
            Console.WriteLine($"Completed: {result.Completed}; Cancelled: {result.Cancelled}; Journal: {result.JournalPath}");
            foreach (var error in result.Errors) Console.Error.WriteLine(error);
            return result.Errors.Count > 0 ? 1 : result.Cancelled ? 2 : 0;
        case "undo":
            var restored = await Transfer.UndoAsync(Path.GetFullPath(Required("--journal")), reporter, cancellation.Token);
            Console.WriteLine($"Restored: {restored.Completed}; Cancelled: {restored.Cancelled}; Journal: {restored.JournalPath}");
            foreach (var error in restored.Errors) Console.Error.WriteLine(error);
            return restored.Errors.Count > 0 ? 1 : restored.Cancelled ? 2 : 0;
        default: throw new ArgumentException("Unknown command. Use --help.");
    }
    return 0;
}
catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); return 2; }
catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
