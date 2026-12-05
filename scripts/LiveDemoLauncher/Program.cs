// LiveDemo.exe: a window for the live demo. It runs scripts/live-demo.ps1 -Controlled hidden (which starts Ollama and
// Tailscale if needed, opens Funnel and runs the service), shows its state and log, and can reset the demo's limits or
// stop it. See docs/superpowers/specs/2026-12-05-live-demo-window-design.md.
using System.Reflection;

namespace LiveDemoLauncher;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        // One window at a time: a second live demo would fail on the port, and must never touch the first one's Funnel.
        using var single = new Mutex(true, @"Local\ReceiptTrackerLiveDemo", out var first);
        if (!first)
        {
            MessageBox.Show("The live demo window is already open (look for its icon in the tray).",
                "Receipt Tracker live demo", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var repo = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "RepoRoot").Value!;
        var script = Path.Combine(repo, "scripts", "live-demo.ps1");
        if (!File.Exists(script))
        {
            MessageBox.Show($"Can't find {script}. Build LiveDemo.exe again from the repo (see LiveDemoLauncher.csproj).",
                "Receipt Tracker live demo", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        Application.Run(new LiveDemoWindow(new ScriptProcess(repo, script)));
    }
}
