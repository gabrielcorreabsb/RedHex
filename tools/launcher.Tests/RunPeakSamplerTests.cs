using System.Globalization;
using System.IO;
using RedHexLauncher.Services;
using Xunit;

namespace RedHexLauncher.Tests;

/// <summary>
/// The commit sampler that runs beside a measured run, and the peaks file it
/// leaves. Nothing here starts a game: the sampler only reads Windows' own
/// memory counters.
/// </summary>
public class RunPeakSamplerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "redhex-peaks-" + Guid.NewGuid().ToString("n"));

    public RunPeakSamplerTests()
    {
        Directory.CreateDirectory(_root);
        CultureInfo.CurrentUICulture = new CultureInfo("en");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void A_sample_records_a_peak_that_is_at_least_what_is_committed_now()
    {
        var (limit, available) = Preflight.ReadCommit();
        Assert.True(limit > 0, "GlobalMemoryStatusEx must report a commit limit");

        using var sampler = new RunPeakSampler();
        sampler.Sample();

        Assert.True(sampler.PeakCommitBytes >= (long)(limit - available) - (16L << 20),
            "the peak commit must cover what the machine already had committed");
        Assert.True(sampler.LowestHeadroomBytes <= (long)available + (16L << 20),
            "the lowest headroom must be at most what is available now");
    }

    [Fact]
    public void The_peaks_file_is_written_in_the_shape_the_parser_reads()
    {
        using var sampler = new RunPeakSampler();
        sampler.Sample();
        var path = sampler.Write(_root);

        Assert.True(File.Exists(path));
        var (commitPeak, headroomLow) = MeasureParser.ParseSamplerPeaks(_root);
        Assert.NotNull(commitPeak);
        Assert.NotNull(headroomLow);
        Assert.True(commitPeak > 0);
    }

    [Fact]
    public void The_peaks_file_is_utf8_without_bom_and_has_no_personal_path()
    {
        using var sampler = new RunPeakSampler();
        var path = sampler.Write(_root);

        var bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);

        var text = File.ReadAllText(path);
        Assert.DoesNotContain(@"C:\Users\", text);
        Assert.DoesNotContain(Environment.UserName, text);
        Assert.Contains("peak_commit_mb=", text);
        Assert.Contains("lowest_commit_headroom_mb=", text);
    }

    [Fact]
    public void Disposing_twice_is_safe()
    {
        var sampler = new RunPeakSampler(TimeSpan.FromMilliseconds(20));
        sampler.Dispose();
        var again = Record.Exception(() => sampler.Dispose());
        Assert.Null(again);
    }
}
