using System.Globalization;
using System.IO;
using System.Text;

namespace RedHexLauncher.Services;

/// <summary>
/// Samples the two peaks the log cannot give on its own while a run is in
/// flight: the highest Windows commit the whole machine reached, and the lowest
/// commit headroom it fell to. The runtime's own log gives peak VRAM.
///
/// Sampling is cheap (one <c>GlobalMemoryStatusEx</c> per interval) and runs on
/// the launcher's side, so it never touches the runtime's threads or its
/// numbers. The result goes to <c>peaks.txt</c> beside the run card.
/// </summary>
public sealed class RunPeakSampler : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private long _peakCommitBytes;
    private long _lowestHeadroomBytes = long.MaxValue;

    public TimeSpan Interval { get; }

    /// <summary>Highest commit charge seen, in bytes, including the launcher.</summary>
    public long PeakCommitBytes => Interlocked.Read(ref _peakCommitBytes);

    /// <summary>Lowest commit headroom seen, in bytes.</summary>
    public long LowestHeadroomBytes =>
        Interlocked.Read(ref _lowestHeadroomBytes) == long.MaxValue ? 0 : Interlocked.Read(ref _lowestHeadroomBytes);

    public RunPeakSampler(TimeSpan? interval = null)
    {
        Interval = interval ?? TimeSpan.FromSeconds(2);
        // One immediate sample so a very short run still has a figure.
        Sample();
        _loop = Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(Interval, _stop.Token);
                Sample();
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping is the normal end of a run.
        }
    }

    /// <summary>One reading of commit limit and availability.</summary>
    public void Sample()
    {
        var (limit, available) = Preflight.ReadCommit();
        if (limit == 0) return;

        long committed = (long)(limit - available);
        InterlockedMax(ref _peakCommitBytes, committed);
        InterlockedMin(ref _lowestHeadroomBytes, (long)available);
    }

    private static void InterlockedMax(ref long target, long value)
    {
        long seen;
        do
        {
            seen = Interlocked.Read(ref target);
            if (value <= seen) return;
        } while (Interlocked.CompareExchange(ref target, value, seen) != seen);
    }

    private static void InterlockedMin(ref long target, long value)
    {
        long seen;
        do
        {
            seen = Interlocked.Read(ref target);
            if (value >= seen) return;
        } while (Interlocked.CompareExchange(ref target, value, seen) != seen);
    }

    /// <summary>Writes <c>peaks.txt</c> into the run folder.</summary>
    public string Write(string runFolder)
    {
        var path = Path.Combine(runFolder, "peaks.txt");
        var content =
            $"peak_commit_mb={PeakCommitBytes / (1024 * 1024)}\n" +
            $"lowest_commit_headroom_mb={LowestHeadroomBytes / (1024 * 1024)}\n" +
            $"interval_ms={(int)Interval.TotalMilliseconds}\n" +
            $"sampled_utc={DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)}\n";
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
        try { _stop.Dispose(); } catch { }
    }

    private bool _disposed;
}
