using Microsoft.Extensions.Options;
using ReceiptExtractor.Api.LiveDemo;
using Work = ReceiptExtractor.Api.LiveDemo.ReadGate.Work;

namespace ReceiptExtractor.Tests;

public sealed class ReadGateTests
{
    private static ReadGate Gate(int maxWaiting = 3, int budget = 100, int questionBudget = 100) =>
        new(Options.Create(new LiveDemoOptions { MaxWaiting = maxWaiting, Budget = budget, QuestionBudget = questionBudget }));

    [Fact]
    public async Task One_read_at_a_time()
    {
        var gate = Gate();
        var first = await gate.WaitTurnAsync(Work.Photo, CancellationToken.None);
        var second = gate.WaitTurnAsync(Work.Photo, CancellationToken.None);

        await Task.Delay(50);
        Assert.False(second.IsCompleted);

        first.Turn!.Dispose();
        Assert.NotNull((await second.WaitAsync(TimeSpan.FromSeconds(5))).Turn);
    }

    [Fact]
    public async Task Too_many_waiting_is_busy()
    {
        var gate = Gate(maxWaiting: 1);
        var reading = await gate.WaitTurnAsync(Work.Photo, CancellationToken.None);
        var waiting = gate.WaitTurnAsync(Work.Photo, CancellationToken.None);

        var third = await gate.WaitTurnAsync(Work.Photo, CancellationToken.None);

        Assert.Equal(ReadGate.Refusal.Busy, third.Refused);
        Assert.Null(third.Turn);
        Assert.Equal(2, gate.InLine);
        reading.Turn!.Dispose();
        (await waiting).Turn!.Dispose();
        Assert.Equal(0, gate.InLine);
    }

    [Fact]
    public async Task The_budget_runs_out()
    {
        var gate = Gate(budget: 2);
        (await gate.WaitTurnAsync(Work.Photo, CancellationToken.None)).Turn!.Dispose();
        (await gate.WaitTurnAsync(Work.Photo, CancellationToken.None)).Turn!.Dispose();

        Assert.Equal(ReadGate.Refusal.BudgetUsed, (await gate.WaitTurnAsync(Work.Photo, CancellationToken.None)).Refused);
        Assert.Equal(0, gate.Left(Work.Photo));
    }

    [Fact]
    public async Task A_budget_that_runs_out_while_waiting_frees_the_line()
    {
        var gate = Gate(budget: 1);
        var reading = await gate.WaitTurnAsync(Work.Photo, CancellationToken.None);
        var waiting = gate.WaitTurnAsync(Work.Photo, CancellationToken.None);

        reading.Turn!.Dispose();

        Assert.Equal(ReadGate.Refusal.BudgetUsed, (await waiting).Refused);
        Assert.Equal(0, gate.InLine);
        Assert.Equal(1, gate.Used(Work.Photo));
    }

    [Fact]
    public async Task Leaving_while_waiting_frees_the_place_and_costs_nothing()
    {
        var gate = Gate(maxWaiting: 1, budget: 5);
        var reading = await gate.WaitTurnAsync(Work.Photo, CancellationToken.None);
        using var leave = new CancellationTokenSource();
        var waiting = gate.WaitTurnAsync(Work.Photo, leave.Token);

        leave.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(1, gate.InLine); // only the one being read
        Assert.Equal(1, gate.Used(Work.Photo));
        reading.Turn!.Dispose();
    }

    [Fact]
    public async Task Ending_a_turn_twice_releases_once()
    {
        var gate = Gate();
        var turn = (await gate.WaitTurnAsync(Work.Photo, CancellationToken.None)).Turn!;
        turn.Dispose();
        turn.Dispose();

        var a = await gate.WaitTurnAsync(Work.Photo, CancellationToken.None);
        var b = gate.WaitTurnAsync(Work.Photo, CancellationToken.None);
        await Task.Delay(50);

        Assert.False(b.IsCompleted); // still one at a time
        a.Turn!.Dispose();
        (await b).Turn!.Dispose();
    }

    [Fact]
    public async Task Questions_and_photos_share_one_line()
    {
        var gate = Gate();
        var photo = await gate.WaitTurnAsync(Work.Photo, CancellationToken.None);
        var question = gate.WaitTurnAsync(Work.Question, CancellationToken.None);

        await Task.Delay(50);
        Assert.False(question.IsCompleted);

        photo.Turn!.Dispose();
        (await question.WaitAsync(TimeSpan.FromSeconds(5))).Turn!.Dispose();
    }

    [Fact]
    public async Task Each_kind_has_its_own_budget()
    {
        var gate = Gate(budget: 1, questionBudget: 1);
        (await gate.WaitTurnAsync(Work.Photo, CancellationToken.None)).Turn!.Dispose();

        Assert.Equal(ReadGate.Refusal.BudgetUsed, (await gate.WaitTurnAsync(Work.Photo, CancellationToken.None)).Refused);
        var question = await gate.WaitTurnAsync(Work.Question, CancellationToken.None);
        Assert.NotNull(question.Turn);
        question.Turn!.Dispose();
        Assert.Equal(0, gate.Left(Work.Photo));
        Assert.Equal(0, gate.Left(Work.Question));
        Assert.Equal(ReadGate.Refusal.BudgetUsed, (await gate.WaitTurnAsync(Work.Question, CancellationToken.None)).Refused);
    }

    [Theory]
    [InlineData(Work.Photo)]
    [InlineData(Work.Question)]
    public async Task Waiting_counts_both_kinds(Work third)
    {
        var gate = Gate(maxWaiting: 1);
        var photo = await gate.WaitTurnAsync(Work.Photo, CancellationToken.None);
        var question = gate.WaitTurnAsync(Work.Question, CancellationToken.None);

        Assert.Equal(ReadGate.Refusal.Busy, (await gate.WaitTurnAsync(third, CancellationToken.None)).Refused);

        photo.Turn!.Dispose();
        (await question).Turn!.Dispose();
        Assert.Equal(0, gate.InLine);
    }

    [Fact]
    public async Task Reset_gives_the_budget_back()
    {
        var gate = Gate(budget: 1);
        (await gate.WaitTurnAsync(Work.Photo, CancellationToken.None)).Turn!.Dispose();
        Assert.Equal(ReadGate.Refusal.BudgetUsed, (await gate.WaitTurnAsync(Work.Photo, CancellationToken.None)).Refused);

        gate.ResetBudgets();

        Assert.Equal(1, gate.Left(Work.Photo));
        Assert.NotNull((await gate.WaitTurnAsync(Work.Photo, CancellationToken.None)).Turn);
    }

    [Fact]
    public async Task Reset_while_reading_keeps_the_line_right()
    {
        var gate = Gate(budget: 2);
        var reading = await gate.WaitTurnAsync(Work.Photo, CancellationToken.None);
        var waiting = gate.WaitTurnAsync(Work.Photo, CancellationToken.None);

        gate.ResetBudgets();
        reading.Turn!.Dispose();
        var next = await waiting.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(next.Turn);
        Assert.Equal(1, gate.Used(Work.Photo));
        next.Turn!.Dispose();
        Assert.Equal(0, gate.InLine);
        Assert.Equal(1, gate.Left(Work.Photo));
    }
}
