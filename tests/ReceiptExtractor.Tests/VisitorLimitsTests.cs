using Microsoft.Extensions.Options;
using ReceiptExtractor.Api.LiveDemo;
using Work = ReceiptExtractor.Api.LiveDemo.ReadGate.Work;

namespace ReceiptExtractor.Tests;

/// <summary>The live demo's hourly limits per visitor, which the window can reset (2026-12-05-live-demo-window-design.md).</summary>
public sealed class VisitorLimitsTests
{
    private readonly ManualTime _time = new();

    private VisitorLimits Limits(int reads = 2, int questions = 1) =>
        new(Options.Create(new LiveDemoOptions { PerVisitorPerHour = reads, QuestionsPerVisitorPerHour = questions }), _time);

    [Fact]
    public void Counts_per_visitor_and_kind()
    {
        var limits = Limits(reads: 2, questions: 1);

        Assert.True(limits.TryTake("a", Work.Photo));
        Assert.True(limits.TryTake("a", Work.Photo));
        Assert.False(limits.TryTake("a", Work.Photo));
        Assert.True(limits.TryTake("a", Work.Question)); // its own count
        Assert.False(limits.TryTake("a", Work.Question));
        Assert.True(limits.TryTake("b", Work.Photo)); // someone else
    }

    [Fact]
    public void New_window_after_an_hour()
    {
        var limits = Limits(reads: 1);
        Assert.True(limits.TryTake("a", Work.Photo));
        _time.Advance(TimeSpan.FromMinutes(59));
        Assert.False(limits.TryTake("a", Work.Photo));

        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.True(limits.TryTake("a", Work.Photo));
    }

    [Fact]
    public void Reset_clears_everyone()
    {
        var limits = Limits(reads: 1, questions: 1);
        limits.TryTake("a", Work.Photo);
        limits.TryTake("b", Work.Question);

        limits.Reset();

        Assert.True(limits.TryTake("a", Work.Photo));
        Assert.True(limits.TryTake("b", Work.Question));
    }

    [Fact]
    public void At_limit_counts_visitors()
    {
        var limits = Limits(reads: 2, questions: 1);
        limits.TryTake("reads", Work.Photo);
        limits.TryTake("reads", Work.Photo);
        limits.TryTake("questions", Work.Question);
        limits.TryTake("under", Work.Photo);

        Assert.Equal(2, limits.AtLimit);

        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, limits.AtLimit);
    }

    [Fact]
    public void Zero_turns_a_kind_off()
    {
        var limits = Limits(reads: 0, questions: 1);

        for (var i = 0; i < 50; i++)
            Assert.True(limits.TryTake("a", Work.Photo));
        Assert.Equal(0, limits.AtLimit);
    }
}
