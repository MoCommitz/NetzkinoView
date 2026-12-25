namespace Jellyfin.Plugin.NetzkinoView;

// Keep six boundaries for five complete percentage-point intervals.
public sealed class ProgressEstimate
{
    private readonly Queue<double> _times = new();
    private double _previous;
    private long _time;
    private long _total;

    public long? Observe(long bytes, long total, long milliseconds)
    {
        if (total <= 0 || bytes < 0 || bytes > total) return null;
        var percent = bytes * 100d / total;
        if (_total != total || percent < _previous || milliseconds < _time)
        {
            _times.Clear();
            if (percent == Math.Floor(percent)) _times.Enqueue(milliseconds);
        }
        else
        {
            // A fast transfer may cross multiple boundaries in a single checkpoint.
            for (int p = (int)_previous + 1; p <= percent; p++)
            {
                _times.Enqueue(_time + (milliseconds - _time) * (p - _previous) / (percent - _previous));
                if (_times.Count > 6) _times.Dequeue();
            }
        }
        _previous = percent;
        _time = milliseconds;
        _total = total;
        if (bytes == total) return 0;
        if (_times.Count < 2) return null;
        var perPoint = (_times.Last() - _times.Peek()) / (_times.Count - 1);
        if (perPoint <= 0 || milliseconds - _times.Last() > Math.Max(5000, 3 * perPoint)) return null;
        return (long)Math.Ceiling((100 - percent) * perPoint / 1000);
    }
}
