using Microsoft.Extensions.Options;

namespace ReceiptExtractor.Api.LiveDemo;

/// <summary>
/// Writes a <see cref="LiveControlProtocol"/> status line to stdout for LiveDemo.exe; nothing without
/// <c>--LiveDemo:Control=true</c>. Counts only: never an address, a visitor code or anything a visitor sent.
/// </summary>
public sealed class LiveStatusReporter(IOptions<LiveDemoOptions> options, LiveControlIo io, ReadGate gate,
    VisitorLimits visitors, IdleWatch idle, TimeProvider time)
{
    private readonly DateTimeOffset _stopAt = time.GetLocalNow() + options.Value.StopAfter;

    public void Write()
    {
        var o = options.Value;
        if (!o.Control)
            return;
        var line = LiveControlProtocol.Format(new LiveStatusLine(
            gate.Left(ReadGate.Work.Photo), o.Budget,
            gate.Left(ReadGate.Work.Question), o.QuestionBudget,
            visitors.AtLimit, gate.InLine, idle.StopAt, _stopAt));
        lock (io.Output)
        {
            io.Output.WriteLine(line);
            io.Output.Flush();
        }
    }
}
