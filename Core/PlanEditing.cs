namespace Ezra;

public static class PlanEditing
{
    public static void SetSelected(RenamePlan plan, PlanItem item, bool selected)
    {
        if (selected && item.CompanionSourcePath.Length > 0 && !plan.Items.Any(p => p.SourcePath.Equals(item.CompanionSourcePath, StringComparison.OrdinalIgnoreCase) && p.Selected)) selected = false;
        item.Selected = selected;
        foreach (var companion in plan.Items.Where(i => i.CompanionSourcePath.Equals(item.SourcePath, StringComparison.OrdinalIgnoreCase)))
            companion.Selected = selected && companion.Status is "Ready" or "Version";
    }

    public static void ChangeDestination(RenamePlan plan, PlanItem item, string destination)
    {
        item.RelativeDestination = destination;
        foreach (var companion in plan.Items.Where(i => i.CompanionSourcePath.Equals(item.SourcePath, StringComparison.OrdinalIgnoreCase)))
        {
            var sourceStem = Path.GetFileNameWithoutExtension(item.SourcePath);
            var companionName = Path.GetFileName(companion.SourcePath);
            if (!companionName.StartsWith(sourceStem + ".", StringComparison.OrdinalIgnoreCase)) continue;
            // Keep language and disposition tags with the exact video version the subtitle came from.
            var suffix = companionName[sourceStem.Length..];
            var extension = Path.GetExtension(destination);
            companion.RelativeDestination = destination[..(destination.Length - extension.Length)] + suffix;
        }
    }
}
