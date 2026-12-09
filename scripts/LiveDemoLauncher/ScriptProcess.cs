using System.Diagnostics;
using System.Globalization;
using System.Text;
using ReceiptExtractor.Api.LiveDemo;

namespace LiveDemoLauncher;

/// <summary>
/// live-demo.ps1 -Controlled, hidden. Commands go to its stdin (the service reads them); its stdout and stderr come
/// back as log lines and status lines. Events are raised on thread-pool threads.
/// </summary>
internal sealed class ScriptProcess(string repo, string script) : IDisposable
{
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(20);

    private Process? _process;
    // The script opened these apps, so they're closed again at the end.
    private volatile bool _startedTailscale;
    private volatile bool _startedOllama;
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public event Action<string>? Line;
    public event Action<LiveStatusLine>? Status;
    public event Action<int>? Exited;

    public bool HasExited => _exited.Task.IsCompleted;

    public void Start()
    {
        // Write-Host and a redirected .NET console both write in the OEM code page.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var oem = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        var process = new Process
        {
            StartInfo = new ProcessStartInfo("powershell.exe")
            {
                ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-Controlled" },
                WorkingDirectory = repo,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = oem,
                StandardErrorEncoding = oem,
            },
            EnableRaisingEvents = true,
        };
        process.OutputDataReceived += (_, e) => Received(e.Data);
        process.ErrorDataReceived += (_, e) => Received(e.Data);
        // Exited, never the end of stdout: Start-Process (Ollama, Tailscale) can hand the pipe on and keep it open.
        process.Exited += (_, _) =>
        {
            var code = process.ExitCode;
            if (_exited.TrySetResult(code))
                Exited?.Invoke(code);
        };
        process.Start();
        process.StandardInput.AutoFlush = true;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _process = process;
    }

    private void Received(string? line)
    {
        if (line is null)
            return;
        if (LiveControlProtocol.TryParse(line) is { } status)
            Status?.Invoke(status);
        else
        {
            if (line == LogLines.TailscaleStarted)
                _startedTailscale = true;
            else if (line == LogLines.OllamaStarted)
                _startedOllama = true;
            Line?.Invoke(line);
        }
    }

    public void Send(string command)
    {
        if (_process is null || HasExited)
            return;
        try
        {
            _process.StandardInput.WriteLine(command);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // the script is already on its way out
        }
    }

    /// <summary>
    /// Stops the demo and makes sure Funnel is off. When the service is running, "stop" lets the script turn Funnel off
    /// itself; if it hasn't ended after 20 s (or it isn't live yet), Funnel is turned off here and the script ended.
    /// </summary>
    public async Task StopAsync(bool live)
    {
        if (_process is null || HasExited)
            return;
        if (live)
        {
            Send(LiveControlProtocol.Stop);
            if (await Task.WhenAny(_exited.Task, Task.Delay(StopGrace)) == _exited.Task)
                return;
            Line?.Invoke($"The demo didn't stop within {StopGrace.TotalSeconds:0} s; turning Funnel off and ending it.");
        }
        // Not the whole process tree: the script may have started the Ollama and Tailscale apps, and a tree kill would
        // take them with it. Closing its input makes the service stop itself (end of input) once it's up, and killing
        // PowerShell alone keeps the script from going on to open Funnel; a build already under way just finishes.
        // The script's own cleanup won't run, so Funnel off and closing the apps it opened happen here.
        try
        {
            _process.StandardInput.Close();
        }
        catch (IOException)
        {
            // already gone
        }
        try
        {
            _process.Kill(entireProcessTree: false);
        }
        catch (InvalidOperationException)
        {
            // it ended in the meantime
        }
        await FunnelOffAsync();
        // Closing the Tailscale app disconnects this PC from the tailnet; Ollama's app first, as it would restart its
        // server, then the server and any model it has loaded. As the script's own cleanup does.
        if (_startedTailscale)
            Close("Tailscale", "tailscale-ipn");
        if (_startedOllama)
            Close("Ollama", "ollama app", "ollama");
        await Task.WhenAny(_exited.Task, Task.Delay(TimeSpan.FromSeconds(5)));
    }

    private void Close(string name, params string[] processes)
    {
        foreach (var process in processes)
        {
            foreach (var running in Process.GetProcessesByName(process))
            {
                using (running)
                {
                    try
                    {
                        running.Kill();
                    }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        // it ended in the meantime, or isn't ours to end
                    }
                }
            }
        }
        Line?.Invoke($"{name} is closed (the script opened it).");
    }

    private async Task FunnelOffAsync()
    {
        if (FindTailscale() is not { } tailscale)
        {
            Line?.Invoke("Couldn't find tailscale.exe to turn Funnel off; run: tailscale funnel --https=443 off");
            return;
        }
        using var off = Process.Start(new ProcessStartInfo(tailscale)
        {
            ArgumentList = { "funnel", "--https=443", "off" },
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        if (off is not null)
            await off.WaitForExitAsync();
        Line?.Invoke("Funnel is off.");
    }

    // As live-demo.ps1 finds it: on PATH, else where the installer puts it.
    private static string? FindTailscale()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "tailscale.exe");
            if (File.Exists(candidate))
                return candidate;
        }
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
        return File.Exists(installed) ? installed : null;
    }

    public void Dispose() => _process?.Dispose();
}
