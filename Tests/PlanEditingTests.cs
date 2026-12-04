namespace Ezra.Tests;
public static class PlanEditingTests
{
    public static void EditingOneVersionUpdatesOnlyItsOwnSubtitle()
    {
        var video = new PlanItem { SourcePath = @"C:\in\A.mkv", RelativeDestination = @"Shows\A.mkv" };
        var sub = new PlanItem { SourcePath = @"C:\in\A.eng.forced.srt", CompanionSourcePath = video.SourcePath };
        var other = new PlanItem { SourcePath = @"C:\in\B.eng.srt", CompanionSourcePath = @"C:\in\B.mkv", RelativeDestination = "untouched" };
        var plan = new RenamePlan { Items = [video, sub, other] };
        PlanEditing.ChangeDestination(plan, video, @"Shows\Correct Name - S01E01.mkv");
        Check.Equal(@"Shows\Correct Name - S01E01.eng.forced.srt", sub.RelativeDestination);
        Check.Equal("untouched", other.RelativeDestination);
        PlanEditing.SetSelected(plan, video, false); Check.True(!sub.Selected);
        PlanEditing.SetSelected(plan, sub, true); Check.True(!sub.Selected);
    }
}
