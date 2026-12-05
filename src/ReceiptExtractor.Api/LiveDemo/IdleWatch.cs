using Microsoft.Extensions.Options;

namespace ReceiptExtractor.Api.LiveDemo;

public enum IdleState { Fine, Warn, Stop }

/// <summary>
/// When nobody has sent a photo or a question for <see cref="LiveDemoOptions.IdleStop"/>, the live demo stops, so a
/// forgotten one doesn't stay open to the internet. Counted from the last arrival, or from the start.
/// </summary>
public sealed class IdleWatch(IOptions<LiveDemoOptions> options, TimeProvider time)
{
    public static readonly TimeSpan WarnBefore = LiveControlProtocol.IdleWarning;

    private readonly Lock _lock = new();
    private DateTimeOffset _last = time.GetUtcNow();
    private bool _warned;

    private TimeSpan Quiet => options.Value.IdleStop;

    /// <summary>A photo or question arrived (refused ones too).</summary>
    public void Touch()
    {
        lock (_lock)
        {
            _last = time.GetUtcNow();
            _warned = false;
        }
    }

    /// <summary>When it stops if nobody comes; null when idle stop is off.</summary>
    public DateTimeOffset? StopAt
    {
        get
        {
            if (Quiet <= TimeSpan.Zero)
                return null;
            lock (_lock)
                return (_last + Quiet).ToOffset(time.GetLocalNow().Offset);
        }
    }

    /// <summary><see cref="IdleState.Warn"/> once per quiet spell, <see cref="WarnBefore"/> ahead of the stop.</summary>
    public IdleState Check()
    {
        if (Quiet <= TimeSpan.Zero)
            return IdleState.Fine;
        lock (_lock)
        {
            var left = _last + Quiet - time.GetUtcNow();
            if (left <= TimeSpan.Zero)
                return IdleState.Stop;
            if (left <= WarnBefore && !_warned)
            {
                _warned = true;
                return IdleState.Warn;
            }
            return IdleState.Fine;
        }
    }
}

/// <summary>Checks the <see cref="IdleWatch"/> and stops the service; also writes a status line every minute.</summary>
public sealed class LiveIdleStop(IdleWatch idle, LiveStatusReporter status, IOptions<LiveDemoOptions> options,
    IHostApplicationLifetime lifetime, ILogger<LiveIdleStop> log) : BackgroundService
{
    private static readonly TimeSpan StatusEvery = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var quiet = options.Value.IdleStop;
        var every = quiet > TimeSpan.Zero && quiet / 4 < TimeSpan.FromSeconds(30) ? quiet / 4 : TimeSpan.FromSeconds(30);
        using var timer = new PeriodicTimer(every);
        var sinceStatus = TimeSpan.Zero;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                switch (idle.Check())
                {
                    case IdleState.Warn:
                        log.LogWarning("The live demo stops in 5 minutes if nobody uses it");
                        break;
                    case IdleState.Stop:
                        log.LogWarning("Nobody has used the live demo for {Minutes} minutes; stopping.",
                            Math.Round(quiet.TotalMinutes, 1));
                        lifetime.StopApplication();
                        return;
                }
                sinceStatus += every;
                if (sinceStatus >= StatusEvery)
                {
                    sinceStatus = TimeSpan.Zero;
                    status.Write();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }
}
