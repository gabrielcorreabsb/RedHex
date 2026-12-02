using System.IO;
using System.Text;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

public class WarmProgressTests : IDisposable
{
    private readonly string _cacheDir = Path.Combine(Path.GetTempPath(), "redhex-warm-" + Guid.NewGuid().ToString("n"));

    public WarmProgressTests() => Directory.CreateDirectory(Path.Combine(_cacheDir, "pipelines"));

    public void Dispose()
    {
        try { Directory.Delete(_cacheDir, recursive: true); } catch { }
    }

    [Fact]
    public void Header_and_milestones_compute_exact_percentage_and_eta()
    {
        var tracker = new WarmProgressTracker();
        var s = tracker.ParseLine("4200 pipelines known, 1200 made before (abc123), 3 bad; 3000 to make, 6 processes");

        Assert.Equal(4200, s.Known);
        Assert.Equal(1200, s.MadeBefore);
        Assert.Equal(3000, s.ToMake);
        Assert.Equal("abc123", s.Fingerprint);
        Assert.Equal(0.0, s.Percent);
        Assert.False(s.Completed);

        s = tracker.ParseLine("1500 of 3000, 30 s");
        Assert.Equal(1500, s.DoneThisRun);
        Assert.Equal(50.0, s.Percent, 2);
        Assert.NotNull(s.EstimatedRemainingSeconds);
        Assert.Equal(30.0, s.EstimatedRemainingSeconds!.Value, 1);

        s = tracker.ParseLine("pipeline 42 pso_deadbeef: compiler timeout");
        Assert.Equal(1, s.BadThisRun);

        s = tracker.ParseLine("2999 made in 60 s (12 have no host pipeline, 1 ended their process); ms each: median 45.0, p90 90.0, p99 120.0, most 300, sum 180 s");
        Assert.True(s.Completed);
        Assert.Equal(100.0, s.Percent, 2);
    }

    [Fact]
    public void Zero_to_make_with_known_pipelines_reads_100_percent()
    {
        var tracker = new WarmProgressTracker();
        var s = tracker.ParseLine("2400 pipelines known, 2400 made before (fp99), 0 bad; 0 to make, 6 processes");

        Assert.True(s.Completed);
        Assert.False(s.NoPipelinesRecorded);
        Assert.Equal(100.0, s.Percent);
    }

    [Fact]
    public void Empty_pipeline_book_marks_no_pipelines_recorded()
    {
        var tracker = new WarmProgressTracker();
        var s = tracker.ParseLine("0 pipelines known, 0 made before (fp0), 0 bad; 0 to make, 6 processes");

        Assert.False(s.Completed);
        Assert.True(s.NoPipelinesRecorded);
        Assert.Equal(0.0, s.Percent);
    }

    [Fact]
    public void PollDoneFile_advances_percentage_between_stdout_milestones()
    {
        var tracker = new WarmProgressTracker();
        tracker.ParseLine("500 pipelines known, 2 made before (fp7), 0 bad; 100 to make, 6 processes");

        var doneFile = Path.Combine(_cacheDir, "pipelines", "warm-done.txt");
        var lines = new StringBuilder();
        // 2 prior lines from MadeBefore + 25 newly compiled in this run, plus 1 from another fingerprint
        lines.AppendLine("otherfp old_key");
        for (int i = 0; i < 27; i++)
            lines.AppendLine($"fp7 key_{i}");
        File.WriteAllText(doneFile, lines.ToString(), new UTF8Encoding(false));

        var s = tracker.PollDoneFile(_cacheDir, DateTimeOffset.UtcNow.AddSeconds(-10));
        Assert.Equal(25, s.DoneThisRun);
        Assert.Equal(25.0, s.Percent, 2);
    }
}
