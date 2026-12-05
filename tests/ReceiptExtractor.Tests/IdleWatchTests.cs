using Microsoft.Extensions.Options;
using ReceiptExtractor.Api.LiveDemo;

namespace ReceiptExtractor.Tests;

/// <summary>The live demo stops when nobody has used it for an hour (2026-12-05-live-demo-window-design.md).</summary>
public sealed class IdleWatchTests
{
    private readonly ManualTime _time = new();

    private IdleWatch Watch(TimeSpan? idleStop = null) =>
        new(Options.Create(new LiveDemoOptions { IdleStop = idleStop ?? TimeSpan.FromHours(1) }), _time);

    [Fact]
    public void Stops_after_the_quiet_time()
    {
        var watch = Watch();
        Assert.Equal(_time.Now + TimeSpan.FromHours(1), watch.StopAt);

        _time.Advance(TimeSpan.FromMinutes(59));
        Assert.NotEqual(IdleState.Stop, watch.Check());

        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(IdleState.Stop, watch.Check());
    }

    [Fact]
    public void Touch_restarts_the_wait()
    {
        var watch = Watch();
        _time.Advance(TimeSpan.FromMinutes(50));

        watch.Touch();
        _time.Advance(TimeSpan.FromMinutes(50));

        Assert.Equal(IdleState.Fine, watch.Check());
        Assert.Equal(_time.Now + TimeSpan.FromMinutes(10), watch.StopAt);
    }

    [Fact]
    public void Warns_once_five_minutes_before()
    {
        var watch = Watch();
        _time.Advance(TimeSpan.FromMinutes(54));
        Assert.Equal(IdleState.Fine, watch.Check());

        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(IdleState.Warn, watch.Check());
        Assert.Equal(IdleState.Fine, watch.Check()); // once

        watch.Touch(); // someone came back: a new quiet spell warns again
        _time.Advance(TimeSpan.FromMinutes(56));
        Assert.Equal(IdleState.Warn, watch.Check());
    }

    [Fact]
    public void Zero_never_stops()
    {
        var watch = Watch(TimeSpan.Zero);

        _time.Advance(TimeSpan.FromDays(3));

        Assert.Null(watch.StopAt);
        Assert.Equal(IdleState.Fine, watch.Check());
    }
}
