using System.Threading.Channels;

namespace ReceiptExtractor.Api.LiveDemo;

/// <summary>Where control commands come from and status lines go: the process's stdin and stdout (tests swap them).</summary>
public sealed class LiveControlIo(TextReader input, TextWriter output)
{
    public TextReader Input { get; } = input;
    public TextWriter Output { get; } = output;
}

/// <summary>
/// Reads <see cref="LiveControlProtocol"/> commands from stdin, sent by LiveDemo.exe. Registered only with
/// <c>--LiveDemo:Control=true</c>: a plain live-demo.ps1 run never reads stdin. End of input (the window closed or
/// crashed) stops the service, so the script turns Funnel off. There is no HTTP way in: Funnel delivers visitors from
/// this PC's loopback, so a "local only" endpoint would be public.
/// </summary>
public sealed class LiveControl(LiveControlIo io, ReadGate gate, VisitorLimits visitors, LiveStatusReporter status, IHostApplicationLifetime lifetime, ILogger<LiveControl> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Console.In reads synchronously and ignores cancellation, so the reading happens on a thread of its own and
        // lines come over a channel: an idle stop or the 3-hour cap never waits for a line that won't come (the thread
        // is a background one and ends with the process).
        var lines = Channel.CreateUnbounded<string?>();
        new Thread(() =>
        {
            try
            {
                string? line;
                do
                {
                    line = io.Input.ReadLine();
                    lines.Writer.TryWrite(line);
                } while (line is not null);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                lines.Writer.TryWrite(null); // input broken: as good as closed
            }
        }) { IsBackground = true, Name = "Live demo control input" }.Start();

        while (!stoppingToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await lines.Reader.ReadAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (line is null)
            {
                log.LogInformation("The window is gone; stopping.");
                lifetime.StopApplication();
                return;
            }

            switch (line.Trim().ToLowerInvariant())
            {
                case LiveControlProtocol.ResetRun:
                    gate.ResetBudgets();
                    log.LogInformation("Run limits reset from the window");
                    status.Write();
                    break;
                case LiveControlProtocol.ResetVisitors:
                    visitors.Reset();
                    log.LogInformation("Visitor limits reset from the window");
                    status.Write();
                    break;
                case LiveControlProtocol.Stop:
                    log.LogInformation("Stopping, from the window.");
                    lifetime.StopApplication();
                    return;
                case LiveControlProtocol.Status:
                    status.Write();
                    break;
                case "":
                    break;
                default:
                    log.LogWarning("Unknown command from the window");
                    break;
            }
        }
    }
}
