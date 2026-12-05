# Live demo window: see it, reset its limits, stop it when nobody uses it

Status: draft for review, 2026-12-05. Implementation plan: to follow.

## Goal

Running the live demo (`LiveDemo.exe` → `scripts/live-demo.ps1` → the API with `--LiveDemo:Enabled=true`) for an
employer or a friend should be convenient: see that it's on and how much of its limits is left, give more room to
someone who ran out **without restarting it**, and not leave it open to the internet by forgetting it.

Success:
- `LiveDemo.exe` opens a window instead of a console: status, two reset buttons, Stop, the log. Minimizing hides it to
  the tray.
- "Reset run limits" and "Reset visitor limits" take effect at once, with the service still running and Funnel on.
- With no visitor activity for 60 minutes, the demo stops itself and Funnel goes off, whether or not the window is
  open, minimized or was never used (the plain script gets it too).
- Every way it stops (Stop, X, idle, the 3-hour cap, the window app crashing) ends with Funnel off.

Non-goals: lifting limits for one chosen visitor (visitors are only IP addresses: shared behind offices, changing on
mobile data; discussed and dropped); pass links; showing who visitors are, what they sent or their addresses; running
on anything but this Windows PC; changing the demo site.

Anti-goals: any control that a visitor coming in through Funnel could reach (Funnel delivers visitors from this PC's
own loopback, so a "localhost-only" endpoint is public); Funnel left on after the service is gone; the window keeping
anything a visitor sent; the idle timer stopping a demo someone is using.

## Approaches

1. **Chosen: `LiveDemo.exe` becomes a WinForms window that runs the script hidden and talks to the service over its
   standard input/output.** Commands are lines on the service's stdin; status comes back as lines on its stdout,
   mixed with the log. No network endpoint, so nothing reachable through Funnel; the script's existing `finally`
   (Funnel off) still runs because Stop makes the service exit normally.
2. Dropped: the window inside the API process. Windows-only UI in an app that also builds for Linux/Docker, and it
   would skip the script's Ollama/Tailscale/Funnel steps.
3. Dropped: a PowerShell tray script. No build, but tray icons from PowerShell are fragile and untestable.
4. Dropped (from the discussion): a tray icon only (too little shown); an admin HTTP endpoint (reachable through
   Funnel); stopping after N minutes *minimized* (kills a demo in use, never stops one left open on an empty desk).

## Part 1: the service (`src/ReceiptExtractor.Api/LiveDemo/`)

**Control over stdin**, only when started with `--LiveDemo:Control=true` (the script passes it when the window starts
it, via a `-Controlled` switch; a plain `live-demo.ps1` run is unchanged and doesn't read stdin). A background reader
takes one command per line, case-insensitive, unknown lines ignored (logged as "Unknown command"):
- `reset-run`: both run budgets back to full (`ReadGate` used counts to 0; work already in line is unaffected).
- `reset-visitors`: every visitor's hourly counts (reads and questions) back to 0.
- `stop`: `IHostApplicationLifetime.StopApplication()`.
- `status`: print a status line now.
- **End of stdin** (the window closed or crashed): stop, as `stop`. So a dead window never leaves the demo running.

Each reset is logged ("Run limits reset from the window", "Visitor limits reset from the window") and followed by a
status line.

**Per-visitor limits become our own counter** (`VisitorLimits`, new): ASP.NET's rate limiter can't be cleared while
running. Same behaviour as today, checked at the same point in the pipeline (after the global "busy" upload limiter,
before the handler, so a "busy" refusal still doesn't use up a visitor's count): per IP address, a fixed one-hour window per visitor, separate counts for reads
(`PerVisitorPerHour`) and questions (`QuestionsPerVisitorPerHour`), 0 = off, the same 429 messages
(`LiveDemoEndpoints.OverLimit`/`QuestionLimit`). Adds `Reset()` and `AtLimit` (how many visitors are at either limit
in their current window). Entries whose window ended are dropped as they're met, so it doesn't grow without end. Kept
in memory only, like today.

**Idle stop** (`LiveDemo:IdleStop`, default `01:00:00`, `00:00:00` = off): activity is any `POST /api/extract` or
`POST /api/ask` that arrives, including ones turned away by a limit (someone hitting the limit is still using it; my
call). `GET /api/live` (the demo site checks it) is not activity, and neither are your resets from the window: an open demo-site tab would otherwise keep it alive forever. With no
activity for `IdleStop`, the service logs "Nobody has used the live demo for 60 minutes; stopping." and stops; 5
minutes before, it logs a warning. Measured from the last activity, or from the start. Uses `TimeProvider` so tests
don't wait.

**The 3-hour cap stays** (`StopAfter`, my call): idle stop covers "forgot it", the cap keeps the promise in
docs/live-demo.md that a run lasts a few hours. Whichever comes first stops it. Drop the cap if you'd rather an
active demo run until you stop it.

**Status lines** on stdout, one JSON object after a fixed prefix so the window can tell them from the log:
`@live-status {"readsLeft":83,"reads":100,"questionsLeft":91,"questions":100,"atLimit":1,"inLine":0,"idleStopAt":"2026-12-05T15:42:00+08:00","stopAt":"2026-12-05T17:10:00+08:00"}`.
Printed on start, after every read/question/refusal, after a reset, and every 60 s. Counts only: never addresses,
visitor codes, fields or images. Only when `Control` is on.

## Part 2: the window (`scripts/LiveDemoLauncher`, still `LiveDemo.exe`)

WinForms (`net10.0-windows`, `UseWindowsForms`), no console. Starts `powershell.exe -File live-demo.ps1 -Controlled`
hidden, with stdin/stdout/stderr redirected (the script's native `dotnet run` inherits them).

```
┌ Receipt Tracker live demo ──────────────────────────┐
│ ● Live   https://<your-pc>.ts.net            [Copy] │
│ Run:  83 of 100 reads left · 91 of 100 questions    │
│ Visitors at their limit: 1                          │
│ Stops at 15:42 if nobody uses it (17:10 at the latest)│
│ [Reset run limits] [Reset visitor limits]   [Stop]  │
│ ┌ log ────────────────────────────────────────────┐ │
│ │ Read a 412 KB photo for visitor a3f9 in 6s …    │ │
│ └─────────────────────────────────────────────────┘ │
└─────────────────────────────────────────────────────┘
```

- **State line**: "Starting…" (script checks, build) → "● Live" once the first status line arrives → "Stopping…" →
  "Stopped". The address is taken from the script's "Live demo is on at …" line.
- **Log**: every non-status line from the script and service, last 1000 lines, in memory only. It already holds no
  visitor content (the live demo never logs fields or images).
- **Buttons** send `reset-run` / `reset-visitors` / `stop`; resets are disabled until Live. Reset buttons need no
  confirmation (harmless); Stop does not either (it's what you clicked).
- **Minimize** hides the window to a tray icon (tooltip: "Live demo · 83 reads left"); double-click or "Show" brings
  it back. Tray menu: Show, Reset run limits, Reset visitor limits, Stop.
- **X stops the demo** (my call; hiding on X is easy to mistake for off): asks "Stop the live demo?" while it's live,
  sends `stop`, and the window closes once the script has exited (after "Funnel is off"). If the script hasn't exited
  20 s after `stop`, the window runs `tailscale funnel --https=443 off` itself and kills the process tree.
- **Idle warning**: when `idleStopAt` is 5 minutes away, a tray balloon: "The live demo stops in 5 minutes if nobody
  uses it."
- When it stopped by itself (idle, cap, error), the window stays open showing "Stopped" and why (the last log lines),
  until you close it. No restart button (run it again; my call, keeps it simple).
- A script that fails its checks (Ollama, Tailscale, build) shows its message in the log and "Stopped".

Process details (from the builder check):
- **Prove the pipe first**: a spike that `LiveDemo.exe` → `powershell.exe -File` → `dotnet run` → service passes
  command lines and end-of-input through (the script's native calls inherit the redirected stdin; nothing in the script
  reads it). If it doesn't, the plan changes before anything else is built.
- Detect that the script ended with `Process.Exited`/`WaitForExit`, never with end of its stdout: `Start-Process` for
  the Ollama/Tailscale apps can inherit the stdout pipe and keep it open.
- Read stdout/stderr in the OEM code page (what `Write-Host` and a redirected .NET console write), or the log garbles.
- The fallback `funnel off` finds `tailscale.exe` as the script does (PATH, then `Program Files\Tailscale`).
- Known gap, accepted: if `LiveDemo.exe` dies while the script is still checking or building, the script carries on,
  opens Funnel, starts the service, which sees end of input at once and stops, so Funnel goes off seconds later.

The protocol (command names, the `@live-status` prefix and its record) lives in one file in the API
(`LiveDemo/LiveControlProtocol.cs`) that the launcher project also compiles (linked), so they can't drift. It uses only the base library (no ASP.NET types, no API namespaces), since the launcher
is a plain `net10.0-windows` project.

## Tests

C# (`tests/ReceiptExtractor.Tests`):
- `ReadGate`: `ResetBudgets()` gives a full budget back; a turn in progress still releases correctly after it.
- `VisitorLimits`: counts per address and per kind; the limit gives the same 429 as today; a new window after an
  hour; `Reset()` clears everyone; `AtLimit` counts; 0 turns a kind off; old entries are dropped.
- Idle stop (fake `TimeProvider`): stops after 60 min with no activity; a POST (also a refused one) restarts the wait;
  `GET /api/live` and resets don't; the 5-minute warning is logged; `IdleStop = 0` never stops.
- Control reader: each command does its thing; unknown lines are ignored; end of input stops the app; without
  `Control=true` stdin is never read.
- Status line: the prefix and JSON shape; contains no address or visitor code; the launcher's parser reads what the
  service writes (shared protocol file).
- `LiveDemoTests`: existing limit tests still pass on the new counter; the live demo still registers no database,
  storage or static files.

The window itself is checked by hand (no UI test framework in the repo): start, reset each kind, minimize/restore,
Stop, X, idle stop with a short `IdleStop`, killing `LiveDemo.exe` in Task Manager → Funnel off.

## Docs

`docs/live-demo.md` (the window, resets, idle stop, the new options), `docs/development.md` (launcher build line),
README (live demo bullet if it mentions the console), CLAUDE.md (live demo paragraph: control over stdin only, never an
HTTP control endpoint; idle stop), the old live-demo spec gets a one-line pointer here.

## Left to the builder

Layout and sizes in the window; the tray icon (reuse `app.ico`); how the stdin reader is hosted (a hosted service is
fine); exact log wording beyond the messages above; whether the status line is throttled when many requests arrive at
once.
