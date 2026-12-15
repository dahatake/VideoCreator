using VideoCreator.App;

namespace VideoCreator.Tests;

public class CompletionTrackerTests
{
    static ActivityItem Job(string id, string project = "p1", string state = "running") => new($"job:{id}", "job", "分析", project, State: state);
    static ActivityItem Export(string id, string project = "p1") => new($"export:{id}", "export", "書き出し", project);
    static ActivityItem Other(string key, string kind, string project = "p1") => new(key, kind, kind, project);

    static Func<ActivityItem, bool?> Outcomes(params (string Key, bool? Ok)[] results) =>
        item => results.FirstOrDefault(r => r.Key == item.Key) is { Key: not null } r ? r.Ok : null;

    [Fact]
    public void An_analysis_with_short_work_around_it_is_reported_once_when_the_job_ends()
    {
        var t = new CompletionTracker();
        var done = Outcomes(("job:j1", true));
        Assert.Empty(t.Update([Other("asset:a", "asset")], done));
        Assert.Empty(t.Update([Other("asset:a", "asset"), Job("j1")], done));
        Assert.Empty(t.Update([Job("j1")], done));                                   // other work ends: not a big step
        Assert.Empty(t.Update([Job("j1"), Other("preview:x", "preview")], done));
        Assert.Empty(t.Update([Job("j1")], done));

        var reported = Assert.Single(t.Update([], done));
        Assert.Equal(("analysis", "p1", true, "#/job/j1"), reported);
        Assert.Empty(t.Update([Other("asset:b", "asset")], done));
        Assert.Empty(t.Update([], done));                                            // going idle again says nothing
    }

    [Fact]
    public void Several_analyses_of_one_video_are_one_notification_and_failures_are_kept()
    {
        var t = new CompletionTracker();
        var done = Outcomes(("job:j1", false), ("job:j2", true));
        t.Update([Job("j1"), Job("j2", state: "queued"), Job("k1", "p2")], done);
        Assert.Empty(t.Update([Job("j2"), Job("k1", "p2")], done));                 // p1 still has a generation waiting

        Assert.Equal([("analysis", "p1", false, "#/job/j2")], t.Update([Job("k1", "p2")], done));
    }

    [Fact]
    public void Paused_cancelled_or_interrupted_work_is_not_reported_and_a_paused_sibling_does_not_hold_back()
    {
        var t = new CompletionTracker();
        var done = Outcomes(("job:j2", true));                                       // j1 and the export end without an outcome (cancelled / shutdown)
        t.Update([Job("j1"), Job("j2"), Export("r1")], done);
        Assert.Empty(t.Update([Job("j1", state: "paused"), Job("j2"), Export("r1")], done));
        Assert.Equal([("analysis", "p1", true, "#/job/j2")], t.Update([Job("j1", state: "paused")], done));
        Assert.Empty(t.Update([], done));
    }

    [Fact]
    public void Exports_are_reported_separately_from_the_analysis()
    {
        var t = new CompletionTracker();
        var done = Outcomes(("export:r1", true), ("export:r2", true), ("job:j1", true));
        t.Update([Job("j1"), Export("r1"), new("export:r2", "export-queued", "書き出し待ち", "p1", State: "queued")], done);
        Assert.Equal([("analysis", "p1", true, "#/job/j1")], t.Update([Export("r1"), Export("r2")], done));
        Assert.Empty(t.Update([Export("r2")], done));
        Assert.Equal([("export", "p1", true, "#/render/r2")], t.Update([], done));
    }
}
