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
