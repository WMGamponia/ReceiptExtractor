using System.Net;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReceiptExtractor.Api.LiveDemo;

namespace ReceiptExtractor.Tests;

/// <summary>
/// The live demo window's control channel: commands on the service's stdin, status lines on its stdout
/// (docs/superpowers/specs/2026-12-05-live-demo-window-design.md). Part of <see cref="LiveDemoTests"/> for its helpers.
/// </summary>
public sealed partial class LiveDemoTests
{
    private readonly LineFeed _input = new();
    private readonly StringWriter _output = new();
    private TextWriter? _syncOutput;
    private readonly CapturingLogs _logs = new();

    private async Task StartControlled(params string[] settings)
    {
        _configure += b =>
        {
            b.Services.AddSingleton(new LiveControlIo(_input, _syncOutput = TextWriter.Synchronized(_output)));
            b.Logging.AddProvider(_logs);
        };
        await Start(["--LiveDemo:Control=true", .. settings]);
    }

    private bool Logged(string text) => _logs.Entries.Any(e => e.Message.Contains(text, StringComparison.Ordinal));

    /// <summary>Every line written to stdout so far.</summary>
    private string[] Output()
    {
        lock (_syncOutput ?? _output) // SyncTextWriter locks on itself
            return _output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private LiveStatusLine[] Statuses() => [.. Output().Select(LiveControlProtocol.TryParse).OfType<LiveStatusLine>()];

    private bool Stopping => _app!.Lifetime.ApplicationStopping.IsCancellationRequested;

    [Fact]
    public async Task Reset_run_command_refills_the_budget()
    {
        await StartControlled("--LiveDemo:Budget=1");
        Assert.Equal(HttpStatusCode.OK, (await Send()).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(visitor: "198.51.100.9")).StatusCode);

        _input.Write(LiveControlProtocol.ResetRun);
        await WaitFor(() => Logged("Run limits reset from the window"));

        Assert.Equal(HttpStatusCode.OK, (await Send(visitor: "198.51.100.9")).StatusCode);
    }

    [Fact]
    public async Task Commands_ignore_case_and_unknown_lines()
    {
        await StartControlled();

        _input.Write("hello");
        _input.Write("RESET-RUN");
        await WaitFor(() => Logged("Run limits reset from the window"));

        Assert.True(Logged("Unknown command"));
        Assert.False(Stopping);
    }

    [Fact]
    public async Task Stop_command_stops_the_app()
    {
        await StartControlled();

        _input.Write("stop");

        await WaitFor(() => Stopping);
    }

    [Fact]
    public async Task End_of_input_stops_the_app()
    {
        await StartControlled();

        _input.End(); // the window closed or crashed

        await WaitFor(() => Stopping);
    }

    [Fact]
    public async Task Without_control_stdin_is_never_read()
    {
        var input = new ThrowingReader();
        _configure += b => b.Services.AddSingleton(new LiveControlIo(input, TextWriter.Null));
        await Start();

        Assert.Equal(HttpStatusCode.OK, (await Send()).StatusCode);
        await Task.Delay(200);

        Assert.False(input.WasRead);
        Assert.False(Stopping);
    }

    [Fact]
    public async Task Reset_visitors_command_clears_the_limits()
    {
        await StartControlled("--LiveDemo:PerVisitorPerHour=1");
        Assert.Equal(HttpStatusCode.OK, (await Send()).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send()).StatusCode);

        _input.Write(LiveControlProtocol.ResetVisitors);
        await WaitFor(() => Logged("Visitor limits reset from the window"));

        Assert.Equal(HttpStatusCode.OK, (await Send()).StatusCode);
    }

    [Fact]
    public async Task Busy_refusal_does_not_use_the_visitor_count()
    {
        await Start("--LiveDemo:PerVisitorPerHour=1", "--LiveDemo:MaxWaiting=0"); // two uploads at a time at most
        var slow = Enumerable.Range(1, 2).Select(_ => new SlowPhoto(Jpeg)).ToList();
        var sending = slow.Select((p, i) => Send(content: p, visitor: $"203.0.113.{i + 1}")).ToList();
        try
        {
            await Task.WhenAll(slow.Select(p => p.Started)).WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);

            var busy = await Send(visitor: "203.0.113.9");

            Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
        }
        finally
        {
            slow.ForEach(p => p.Finish());
            await Task.WhenAll(sending);
        }

        Assert.Equal(HttpStatusCode.OK, (await Send(visitor: "203.0.113.9")).StatusCode);
    }

    [Fact]
    public async Task Status_command_writes_a_status_line()
    {
        await StartControlled("--LiveDemo:Budget=7", "--LiveDemo:QuestionBudget=5");
        await WaitFor(() => Statuses().Length == 1); // on start
        var expectedStop = DateTimeOffset.Now + TimeSpan.FromHours(3);

        _input.Write(LiveControlProtocol.Status);
        await WaitFor(() => Statuses().Length == 2);

        var status = Statuses()[^1];
        Assert.Equal((7, 7, 5, 5, 0, 0), (status.ReadsLeft, status.Reads, status.QuestionsLeft, status.Questions, status.AtLimit, status.InLine));
        Assert.InRange(status.StopAt, expectedStop - TimeSpan.FromMinutes(1), expectedStop + TimeSpan.FromMinutes(1));
        Assert.NotNull(status.IdleStopAt);
    }

    [Fact]
    public async Task Status_line_after_each_request_and_reset()
    {
        await StartControlled("--LiveDemo:Budget=3");
        await WaitFor(() => Statuses().Length == 1);

        Assert.Equal(HttpStatusCode.OK, (await Send()).StatusCode);
        await WaitFor(() => Statuses()[^1].ReadsLeft == 2);

        _input.Write(LiveControlProtocol.ResetRun);
        await WaitFor(() => Statuses()[^1].ReadsLeft == 3);
    }

    [Fact]
    public async Task Status_line_has_counts_only()
    {
        await StartControlled();

        Assert.Equal(HttpStatusCode.OK, (await Send(visitor: "203.0.113.7")).StatusCode);
        await WaitFor(() => Statuses().Length >= 2);

        var code = _logs.Entries.Single(e => e.Message.StartsWith("Read a")).Values["Visitor"]!.ToString()!;
        var statusLines = Output().Where(l => l.StartsWith(LiveControlProtocol.StatusPrefix)).ToList();
        Assert.NotEmpty(statusLines);
        Assert.DoesNotContain(statusLines, l => l.Contains("203.0.113.7") || l.Contains(code) || l.Contains("Bayanihan")
            || l.Contains("1124.46"));
    }

    [Fact]
    public async Task No_status_lines_without_control()
    {
        _configure += b => b.Services.AddSingleton(new LiveControlIo(new ThrowingReader(), _output));
        await Start();

        Assert.Equal(HttpStatusCode.OK, (await Send()).StatusCode);
        await Task.Delay(200);

        Assert.Empty(_output.ToString());
    }

    [Fact]
    public async Task Stops_itself_when_nobody_uses_it()
    {
        await Start("--LiveDemo:IdleStop=00:00:00.4");

        await WaitFor(() => Stopping);
    }

    [Fact]
    public async Task A_refused_request_counts_as_use_and_live_does_not()
    {
        await Start("--LiveDemo:IdleStop=00:01:00", "--LiveDemo:PerVisitorPerHour=1");
        var idle = _app!.Services.GetRequiredService<IdleWatch>();
        Assert.Equal(HttpStatusCode.OK, (await Send()).StatusCode);
        var afterRead = idle.StopAt!.Value;

        await Task.Delay(50);
        (await _http.GetAsync("/api/live")).EnsureSuccessStatusCode();
        Assert.Equal(afterRead, idle.StopAt);

        await Task.Delay(50);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send()).StatusCode);
        Assert.True(idle.StopAt > afterRead);
    }

    [Fact]
    public async Task A_blocked_stdin_read_does_not_hold_up_stopping()
    {
        // The real Console.In reads synchronously and ignores cancellation: an idle stop must not wait for a line.
        using var blocked = new BlockingReader();
        _configure += b => b.Services.AddSingleton(new LiveControlIo(blocked, TextWriter.Null));
        await Start("--LiveDemo:Control=true");
        await blocked.Reading.WaitAsync(TimeSpan.FromSeconds(5));

        var stopping = System.Diagnostics.Stopwatch.StartNew();
        await _app!.StopAsync();

        Assert.True(stopping.Elapsed < TimeSpan.FromSeconds(5), $"Stopping took {stopping.Elapsed.TotalSeconds:0.0} s");
    }

    [Fact]
    public void Protocol_round_trips()
    {
        var status = new LiveStatusLine(83, 100, 91, 100, 1, 0,
            new DateTimeOffset(2026, 12, 5, 15, 42, 0, TimeSpan.FromHours(8)),
            new DateTimeOffset(2026, 12, 5, 17, 10, 0, TimeSpan.FromHours(8)));

        var line = LiveControlProtocol.Format(status);

        Assert.StartsWith("@live-status {", line);
        Assert.Contains("\"readsLeft\":83", line);
        Assert.Equal(status, LiveControlProtocol.TryParse(line));
        Assert.Equal(status with { IdleStopAt = null }, LiveControlProtocol.TryParse(LiveControlProtocol.Format(status with { IdleStopAt = null })));
        Assert.Null(LiveControlProtocol.TryParse("12:00:01 info: LiveDemo[0] Read a 4 KB photo"));
        Assert.Null(LiveControlProtocol.TryParse("@live-status not json"));
    }

    /// <summary>The service's stdin in tests: lines written here are read by the service; End() is end of input.</summary>
    private sealed class LineFeed : TextReader
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

        public void Write(string line) => _lines.Writer.TryWrite(line);

        public void End() => _lines.Writer.TryComplete();

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await _lines.Reader.ReadAsync(cancellationToken);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }

        public override string? ReadLine() => ReadLineAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    private sealed class ThrowingReader : TextReader
    {
        public bool WasRead { get; private set; }

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            WasRead = true;
            throw new InvalidOperationException("stdin must not be read without Control");
        }

        public override string? ReadLine()
        {
            WasRead = true;
            throw new InvalidOperationException("stdin must not be read without Control");
        }
    }

    /// <summary>Like Console.In with stdin piped and nothing sent: reads block, whatever the token says.</summary>
    private sealed class BlockingReader : TextReader
    {
        private readonly ManualResetEventSlim _release = new();
        private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reading => _reading.Task;

        public override string? ReadLine()
        {
            _reading.TrySetResult();
            _release.Wait();
            return null;
        }

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) => new(ReadLine());

        protected override void Dispose(bool disposing)
        {
            _release.Set();
            base.Dispose(disposing);
        }
    }
}
