namespace ReceiptExtractor.Api.LiveDemo;

/// <summary>The "LiveDemo" settings (scripts/live-demo.ps1). Defaults are the spec's; the script only sets Enabled.</summary>
public sealed class LiveDemoOptions
{
    public bool Enabled { get; set; }

    /// <summary>The only site whose pages may read the answers (CORS).</summary>
    public string AllowedOrigin { get; set; } = "https://receipt-tracker-demo.pages.dev";

    /// <summary>Reads per visitor (IP address) per hour; 0 turns it off (if the tunnel doesn't pass the visitor's address).</summary>
    public int PerVisitorPerHour { get; set; } = 20;

    /// <summary>Reads per run, for everyone together.</summary>
    public int Budget { get; set; } = 100;

    /// <summary>Questions per visitor (IP address) per hour; 0 turns it off.</summary>
    public int QuestionsPerVisitorPerHour { get; set; } = 10;

    /// <summary>Questions answered per run, for everyone together (counted apart from <see cref="Budget"/>).</summary>
    public int QuestionBudget { get; set; } = 100;

    /// <summary>Photos or questions that may wait while the GPU is busy; more are told the PC is busy.</summary>
    public int MaxWaiting { get; set; } = 3;

    public TimeSpan ReadTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long a question may hold the GPU, from when it gets its turn.</summary>
    public TimeSpan AskTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>The service shuts itself down after this long.</summary>
    public TimeSpan StopAfter { get; set; } = TimeSpan.FromHours(3);

    /// <summary>
    /// The service shuts itself down after this long with no photo or question arriving; 0 turns it off.
    /// </summary>
    public TimeSpan IdleStop { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Started by LiveDemo.exe (live-demo.ps1 -Controlled): take commands on stdin and write status lines to stdout.
    /// </summary>
    public bool Control { get; set; }
}
