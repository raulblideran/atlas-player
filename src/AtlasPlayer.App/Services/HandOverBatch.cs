namespace AtlasPlayer.App.Services;

/// <summary>
/// Hand-overs that arrive close together are one selection: Explorer (and some file managers)
/// start a copy of the app for each file selected, and each hands its file over on its own. They
/// are gathered while they keep coming (each within <see cref="Quiet"/> of the last, for
/// <see cref="Longest"/> at most) and passed on together, so "replace what's playing" replaces it
/// with the whole selection rather than with whichever file came last.
/// </summary>
public sealed class HandOverBatch(Action<IReadOnlyList<string>> deliver, TimeSpan? quiet = null, TimeSpan? longest = null) : IDisposable
{
    public TimeSpan Quiet { get; } = quiet ?? TimeSpan.FromMilliseconds(500);
    public TimeSpan Longest { get; } = longest ?? TimeSpan.FromMilliseconds(1500);

    private readonly Lock _gate = new();
    private readonly List<string> _args = [];
    private Timer? _timer;
    private DateTime _first;

    /// <summary>From the listener (any thread).</summary>
    public void Add(IReadOnlyList<string> args)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            if (_timer is null) _first = now;
            _args.AddRange(args);
            var due = Quiet;
            var left = _first + Longest - now;
            if (left < due) due = left < TimeSpan.Zero ? TimeSpan.Zero : left;
            _timer ??= new Timer(_ => Flush());
            _timer.Change(due, Timeout.InfiniteTimeSpan);
        }
    }

    private void Flush()
    {
        List<string> args;
        lock (_gate)
        {
            args = [.. _args];
            _args.Clear();
            _timer?.Dispose();
            _timer = null;
        }
        deliver(args);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }
}
