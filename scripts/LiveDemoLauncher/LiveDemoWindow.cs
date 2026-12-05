using System.Text.RegularExpressions;
using ReceiptExtractor.Api.LiveDemo;

namespace LiveDemoLauncher;

/// <summary>
/// The live demo's window: state, address, what's left of the limits, when it stops, two resets, Stop and the log.
/// Minimizing hides it to the tray. X stops the demo (after asking, while it's live).
/// </summary>
internal sealed partial class LiveDemoWindow : Form
{
    private const int MaxLogLines = 1000;

    private enum State { Starting, Live, Stopping, Stopped }

    private readonly ScriptProcess _script;
    private State _state = State.Starting;
    private bool _closeWhenStopped;
    private bool _warned;

    private readonly Label _stateLabel = new() { AutoSize = true, Font = new Font(SystemFonts.MessageBoxFont!, FontStyle.Bold) };
    private readonly LinkLabel _address = new() { AutoSize = true };
    private readonly Button _copy = new() { Text = "Copy", AutoSize = true, Enabled = false };
    private readonly Label _run = new() { AutoSize = true, Text = "Run: –" };
    private readonly Label _visitors = new() { AutoSize = true, Text = "Visitors at their limit: –" };
    private readonly Label _stops = new() { AutoSize = true, Text = "" };
    private readonly Button _resetRun = new() { Text = "Reset run limits", AutoSize = true, Enabled = false };
    private readonly Button _resetVisitors = new() { Text = "Reset visitor limits", AutoSize = true, Enabled = false };
    private readonly Button _stop = new() { Text = "Stop", AutoSize = true };
    private readonly TextBox _log = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill,
        Font = new Font(FontFamily.GenericMonospace, 9f), BackColor = SystemColors.Window,
    };
    private readonly CheckBox _details = new() { Text = "Show details", AutoSize = true };
    private readonly List<(DateTime At, string Line)> _lines = []; // raw, whichever view is shown
    private readonly NotifyIcon _tray = new() { Text = "Live demo · starting", Visible = true };

    [GeneratedRegex(@"Live demo is on at (https://\S+)")]
    private static partial Regex AddressLine();

    public LiveDemoWindow(ScriptProcess script)
    {
        _script = script;
        Text = "Receipt Tracker live demo";
        using (var icon = typeof(LiveDemoWindow).Assembly.GetManifestResourceStream("app.ico"))
            Icon = icon is null ? SystemIcons.Application : new Icon(icon);
        _tray.Icon = Icon;
        ClientSize = new Size(760, 480);
        MinimumSize = new Size(560, 360);

        // No wrapping: a top-down panel wraps into a second column (cut off at the right) once its height is constrained.
        var top = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(8),
        };
        var addressRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        addressRow.Controls.AddRange([_stateLabel, _address, _copy]);
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        buttons.Controls.AddRange([_resetRun, _resetVisitors, _stop]);
        top.Controls.AddRange([addressRow, _run, _visitors, _stops, buttons, _details]);
        var logBox = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 0, 8, 8) };
        logBox.Controls.Add(_log);
        Controls.Add(logBox);
        Controls.Add(top);

        _copy.Click += (_, _) => Clipboard.SetText(_address.Text);
        _address.LinkClicked += (_, _) => Clipboard.SetText(_address.Text);
        _resetRun.Click += (_, _) => _script.Send(LiveControlProtocol.ResetRun);
        _resetVisitors.Click += (_, _) => _script.Send(LiveControlProtocol.ResetVisitors);
        _stop.Click += async (_, _) => await StopAsync();
        _details.CheckedChanged += (_, _) => RedrawLog();

        var menu = new ContextMenuStrip();
        menu.Items.Add("Show", null, (_, _) => ShowWindow());
        menu.Items.Add("Reset run limits", null, (_, _) => _script.Send(LiveControlProtocol.ResetRun));
        menu.Items.Add("Reset visitor limits", null, (_, _) => _script.Send(LiveControlProtocol.ResetVisitors));
        menu.Items.Add("Stop", null, async (_, _) => await StopAsync());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowWindow();

        _script.Line += line => OnUi(() => AddLine(line));
        _script.Status += status => OnUi(() => ShowStatus(status));
        _script.Exited += code => OnUi(() => Ended(code));

        SetState(State.Starting);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _script.Start();
    }

    // Minimized: only the tray icon.
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Minimized)
        {
            Hide();
            ShowInTaskbar = false;
        }
    }

    private void ShowWindow()
    {
        ShowInTaskbar = true;
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    // X stops the demo: hiding on X is too easy to mistake for off.
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_state is State.Stopped)
        {
            base.OnFormClosing(e);
            return;
        }
        e.Cancel = true;
        if (_state is State.Stopping)
            return;
        if (_state is State.Live && MessageBox.Show(this, "Stop the live demo?", Text, MessageBoxButtons.YesNo,
                MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        _closeWhenStopped = true;
        _ = StopAsync();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _tray.Visible = false;
        _tray.Dispose();
        _script.Dispose();
        base.OnFormClosed(e);
    }

    private async Task StopAsync()
    {
        if (_state is State.Stopping or State.Stopped)
            return;
        var live = _state is State.Live;
        SetState(State.Stopping);
        await _script.StopAsync(live);
    }

    private void Ended(int code)
    {
        if (_state is not State.Stopping)
            AddLine($"The live demo ended by itself (exit code {code}); the lines above say why.");
        if (_state is State.Starting)
            _details.Checked = true; // it never went live: show the whole log, whatever went wrong
        SetState(State.Stopped);
        if (_closeWhenStopped)
            Close();
    }

    private void AddLine(string line)
    {
        if (AddressLine().Match(line) is { Success: true } address)
        {
            _address.Text = address.Groups[1].Value;
            _copy.Enabled = true;
        }
        var entry = (DateTime.Now, line);
        _lines.Add(entry);
        if (_lines.Count > MaxLogLines)
        {
            _lines.RemoveRange(0, _lines.Count - MaxLogLines);
            RedrawLog();
        }
        else if (AsShown(entry) is { } shown)
        {
            _log.AppendText(shown + Environment.NewLine);
        }
    }

    private string? AsShown((DateTime At, string Line) entry) =>
        _details.Checked ? entry.Line : LogLines.Simplify(entry.Line, entry.At);

    private void RedrawLog()
    {
        _log.Lines = [.. _lines.Select(AsShown).OfType<string>()];
        _log.SelectionStart = _log.TextLength;
        _log.ScrollToCaret();
    }

    private void ShowStatus(LiveStatusLine status)
    {
        if (_state is State.Starting)
            SetState(State.Live);
        _run.Text = $"Run: {status.ReadsLeft} of {status.Reads} reads left · {status.QuestionsLeft} of {status.Questions} questions left";
        _visitors.Text = $"Visitors at their limit: {status.AtLimit}";
        _stops.Text = status.IdleStopAt is { } idle
            ? $"Stops at {idle.ToLocalTime():HH:mm} if nobody uses it ({status.StopAt.ToLocalTime():HH:mm} at the latest)"
            : $"Stops at {status.StopAt.ToLocalTime():HH:mm}";
        _tray.Text = $"Live demo · {status.ReadsLeft} reads left";

        if (status.IdleStopAt is { } at && at - DateTimeOffset.Now <= LiveControlProtocol.IdleWarning)
        {
            if (!_warned)
            {
                _warned = true;
                _tray.ShowBalloonTip(10_000, "Receipt Tracker live demo",
                    "The live demo stops in 5 minutes if nobody uses it.", ToolTipIcon.Info);
            }
        }
        else
        {
            _warned = false;
        }
    }

    private void SetState(State state)
    {
        _state = state;
        _stateLabel.Text = state switch
        {
            State.Starting => "Starting…",
            State.Live => "● Live",
            State.Stopping => "Stopping…",
            _ => "Stopped",
        };
        _stateLabel.ForeColor = state is State.Live ? Color.SeaGreen : SystemColors.ControlText;
        _resetRun.Enabled = _resetVisitors.Enabled = state is State.Live;
        _stop.Enabled = state is State.Starting or State.Live;
        if (state is State.Stopped)
            _tray.Text = "Live demo · stopped";
    }

    private void OnUi(Action action)
    {
        if (IsDisposed)
            return;
        try
        {
            BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
            // the window is closing
        }
    }
}
