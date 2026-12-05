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
        await Task.Yield(); // don't hold up the host's start
        while (!stoppingToken.IsCancellationRequested)
        {
            // WaitAsync: the console's reader may ignore the token, and a blocked read would hold up shutdown.
            string? line;
            try
            {
                line = await io.Input.ReadLineAsync(stoppingToken).AsTask().WaitAsync(stoppingToken);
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
