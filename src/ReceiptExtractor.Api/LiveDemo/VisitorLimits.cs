using Microsoft.Extensions.Options;

namespace ReceiptExtractor.Api.LiveDemo;

/// <summary>Endpoint metadata: this endpoint counts against the visitor's hourly limit for <see cref="Kind"/>.</summary>
public sealed record VisitorLimit(ReadGate.Work Kind);

/// <summary>
/// Reads and questions per visitor (IP address) per hour: a fixed one-hour window from the visitor's first request,
/// counted separately per kind; a limit of 0 is off. Our own instead of ASP.NET's rate limiter because the window can
/// reset it while the demo runs. In memory only; windows that ended are dropped as they're met.
/// </summary>
public sealed class VisitorLimits(IOptions<LiveDemoOptions> options, TimeProvider time)
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private sealed class Window(DateTimeOffset start)
    {
        public DateTimeOffset Start { get; } = start;
        public readonly int[] Used = new int[2]; // per kind
    }

    private readonly Dictionary<string, Window> _visitors = [];
    private readonly Lock _lock = new();

    /// <summary>Counts one request; false when the visitor has used their limit for this hour.</summary>
    public bool TryTake(string visitor, ReadGate.Work kind)
    {
        var limit = Limit(kind);
        if (limit <= 0)
            return true;
        lock (_lock)
        {
            var now = time.GetUtcNow();
            DropEnded(now);
            if (!_visitors.TryGetValue(visitor, out var window))
                _visitors[visitor] = window = new Window(now);
            if (window.Used[(int)kind] >= limit)
                return false;
            window.Used[(int)kind]++;
            return true;
        }
    }

    /// <summary>Every visitor's counts back to 0 (from the window).</summary>
    public void Reset()
    {
        lock (_lock)
            _visitors.Clear();
    }

    /// <summary>Visitors at either limit in their current hour.</summary>
    public int AtLimit
    {
        get
        {
            lock (_lock)
            {
                DropEnded(time.GetUtcNow());
                return _visitors.Values.Count(w => AtLimitFor(w, ReadGate.Work.Photo) || AtLimitFor(w, ReadGate.Work.Question));
            }
        }
    }

    private bool AtLimitFor(Window window, ReadGate.Work kind) => Limit(kind) > 0 && window.Used[(int)kind] >= Limit(kind);

    private void DropEnded(DateTimeOffset now)
    {
        foreach (var (visitor, window) in _visitors)
            if (now - window.Start >= Hour)
                _visitors.Remove(visitor);
    }

    private int Limit(ReadGate.Work kind) => kind == ReadGate.Work.Question
        ? options.Value.QuestionsPerVisitorPerHour
        : options.Value.PerVisitorPerHour;
}
