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
    private readonly CapturingLogs _logs = new();

    private async Task StartControlled(params string[] settings)
    {
        _configure += b =>
        {
            b.Services.AddSingleton(new LiveControlIo(_input, TextWriter.Synchronized(_output)));
            b.Logging.AddProvider(_logs);
        };
        await Start(["--LiveDemo:Control=true", .. settings]);
    }

    private bool Logged(string text) => _logs.Entries.Any(e => e.Message.Contains(text, StringComparison.Ordinal));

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
}
