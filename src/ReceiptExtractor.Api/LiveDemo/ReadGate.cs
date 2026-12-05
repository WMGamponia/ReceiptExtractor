using Microsoft.Extensions.Options;

namespace ReceiptExtractor.Api.LiveDemo;

/// <summary>
/// The GPU does one thing at a time: reads a photo or answers a question. A few more may wait their turn; past that,
/// visitors are told it's busy. Each kind has its own budget per run (<see cref="LiveDemoOptions.Budget"/> photos,
/// <see cref="LiveDemoOptions.QuestionBudget"/> questions), counted in memory, so a new run starts a new budget.
/// </summary>
public sealed class ReadGate(IOptions<LiveDemoOptions> options)
{
    public enum Work { Photo, Question }

    public enum Refusal { Busy, BudgetUsed }

    /// <summary>Either a turn (dispose it when the work is done) or why there isn't one.</summary>
    public sealed record Result(IDisposable? Turn, Refusal? Refused);

    private readonly SemaphoreSlim _gpu = new(1, 1);
    private int _inLine; // being worked on + waiting, both kinds
    private readonly int[] _used = new int[2]; // per kind

    public int InLine => Volatile.Read(ref _inLine);
    public int Used(Work kind) => Volatile.Read(ref _used[(int)kind]);
    public int Left(Work kind) => Math.Max(0, Budget(kind) - Used(kind));

    /// <summary>Both budgets full again (from the window). The line and the GPU turn are untouched.</summary>
    public void ResetBudgets()
    {
        Interlocked.Exchange(ref _used[(int)Work.Photo], 0);
        Interlocked.Exchange(ref _used[(int)Work.Question], 0);
    }

    private int Budget(Work kind) => kind == Work.Question ? options.Value.QuestionBudget : options.Value.Budget;

    public async Task<Result> WaitTurnAsync(Work kind, CancellationToken ct)
    {
        var o = options.Value;
        var budget = Budget(kind);
        if (Used(kind) >= budget)
            return new(null, Refusal.BudgetUsed);

        if (Interlocked.Increment(ref _inLine) > o.MaxWaiting + 1)
        {
            Interlocked.Decrement(ref _inLine);
            return new(null, Refusal.Busy);
        }

        try
        {
            await _gpu.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Decrement(ref _inLine); // the visitor left while waiting
            throw;
        }

        if (Interlocked.Increment(ref _used[(int)kind]) > budget) // the budget ran out while this one waited
        {
            Interlocked.Decrement(ref _used[(int)kind]);
            Release();
            return new(null, Refusal.BudgetUsed);
        }

        return new(new Turn(this), null);
    }

    private void Release()
    {
        Interlocked.Decrement(ref _inLine);
        _gpu.Release();
    }

    private sealed class Turn(ReadGate gate) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
                gate.Release();
        }
    }
}
