# Live demo window Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `LiveDemo.exe` becomes a window that shows the live demo's state, resets its run and visitor limits while it
runs, and the service stops itself after 60 minutes without visitors.

**Architecture:** The service gains a control channel over a `TextReader`/`TextWriter` pair (stdin/stdout in real
runs, only with `--LiveDemo:Control=true`), its own resettable per-visitor counter in place of ASP.NET's rate-limit
policies, and an idle watch. The launcher becomes WinForms, starts `live-demo.ps1 -Controlled` hidden, writes commands
to its stdin and reads `@live-status` lines from its stdout. The protocol is one base-library-only file both compile.

**Tech Stack:** ASP.NET Core (.NET 10) minimal APIs, xUnit + TestHost, WinForms (`net10.0-windows`), Windows
PowerShell 5.1.

**Spec:** `docs/superpowers/specs/2026-12-05-live-demo-window-design.md`

## Global Constraints

- Build/test with `dotnet test --artifacts-path C:/Users/Wesley/AppData/Local/Temp/claude/s/531148525953/scratchpad/build`.
- No HTTP control endpoint, ever: control is only the process's stdin. `/api/live`, `/api/extract`, `/api/ask` stay the
  only routes (`LiveDemoTests.Nothing_else_is_there`).
- The live demo never registers a database, storage or static files, never logs or prints fields, images, questions,
  addresses or visitor codes in status lines.
- Same visitor-facing behaviour and messages as today: `LiveDemoEndpoints.OverLimit`, `QuestionLimit`, `Busy`, 429/503
  codes, CORS header on refusals.
- `LiveDemo:IdleStop` default `01:00:00`, `00:00:00` = off; warning 5 minutes before. `StopAfter` (3 h) unchanged.
- Activity = any `POST /api/extract` or `POST /api/ask` that arrives (refused ones too); not `GET /api/live`, not resets.
- Status line: `@live-status ` + camelCase JSON `{readsLeft, reads, questionsLeft, questions, atLimit, inLine, idleStopAt, stopAt}`.
- Commands: `reset-run`, `reset-visitors`, `stop`, `status`; case-insensitive; unknown lines logged "Unknown command"
  and ignored; end of input = stop. Without `Control=true` stdin is never read and no status lines are written.
- One branch `feature/live-demo-window`, merge commits, no Co-Authored-By or "Generated with" lines.

## Review Focus

1. The window is killed (Task Manager) while live: the service must see end of input and stop, so the script's
   `finally` turns Funnel off. (Task 1 test `End_of_input_stops_the_app`; Task 4 manual check.)
2. A reset while a photo is being read or waiting: the gate's line and GPU turn must still release correctly and the
   budget must not go negative. (Task 1 test `Reset_while_reading_keeps_the_line_right`.)
3. "Busy" refusals from the global upload limiter: they count as activity but must not use up a visitor's hourly count,
   as today. (Task 2 test `Busy_refusal_does_not_use_the_visitor_count`.)
4. A plain `live-demo.ps1` run (no window): stdin is the console, Control is off, nothing reads it and closing nothing
   stops it. (Task 1 test `Without_control_stdin_is_never_read`.)
5. Status lines leaking visitor data. (Task 3 test `Status_line_has_counts_only`.)

---

### Task 1: Control channel and run-limit reset, then prove the pipe

**Files:**
- Create: `src/ReceiptExtractor.Api/LiveDemo/LiveControlProtocol.cs`, `src/ReceiptExtractor.Api/LiveDemo/LiveControl.cs`
- Modify: `LiveDemo/LiveDemoOptions.cs` (`Control`, `IdleStop`), `LiveDemo/ReadGate.cs`, `LiveDemo/LiveDemoApp.cs`
- Test: `tests/ReceiptExtractor.Tests/LiveControlTests.cs` (new), `ReadGateTests.cs`

**Interfaces:**
- Produces (protocol file, namespace `ReceiptExtractor.Api.LiveDemo`, `System.*` usings only):
  `public static class LiveControlProtocol { const string ResetRun = "reset-run", ResetVisitors = "reset-visitors", Stop = "stop", Status = "status", StatusPrefix = "@live-status "; static string Format(LiveStatusLine s); static LiveStatusLine? TryParse(string line); }`
  `public sealed record LiveStatusLine(int ReadsLeft, int Reads, int QuestionsLeft, int Questions, int AtLimit, int InLine, DateTimeOffset? IdleStopAt, DateTimeOffset StopAt);`
  (JSON via `JsonSerializerDefaults.Web`).
- Produces: `public sealed class LiveControlIo(TextReader input, TextWriter output)` singleton (default
  `Console.In`/`Console.Out`; tests register their own before `Build` returns via `configure`).
- Produces: `ReadGate.ResetBudgets()`; `LiveDemoOptions.Control` (bool), `LiveDemoOptions.IdleStop` (TimeSpan, 1 h).
- Produces: `LiveControl : BackgroundService`, registered only when `Control` is true; it handles `reset-run`,
  `stop`, `status` and end of input here and calls an `Action` hook list for commands later tasks add
  (`reset-visitors` in Task 2, status in Task 3). Until Task 3, `status` writes nothing.

- [ ] **Step 1: Failing tests.** `ReadGateTests`: `Reset_gives_the_budget_back` (budget 1: use it, reset,
  `Left(Photo) == 1` and a new turn is granted); `Reset_while_reading_keeps_the_line_right` (hold a turn, reset,
  dispose the turn, next waiter gets its turn, `InLine == 0` after all are disposed, `Used` never below 0).
  `LiveControlTests` (start the app as `LiveDemoTests` does, with `LiveControlIo` over a pipe you write to):
  `Reset_run_command_refills_the_budget` (`--LiveDemo:Budget=1`, one read, write `reset-run`, the next read is 200);
  `Commands_ignore_case_and_unknown_lines` (`RESET-RUN` works; `hello` logs "Unknown command" and nothing stops);
  `Stop_command_stops_the_app`; `End_of_input_stops_the_app` (close the writer → `ApplicationStopping` fires);
  `Without_control_stdin_is_never_read` (Control off: a reader that throws if read; app runs, no throw, no stop).
  `Protocol_round_trips` (Format → TryParse gives an equal record; TryParse of a log line is null; prefix exact).
- [ ] **Step 2: Run, expect FAIL** (types don't exist):
  `dotnet test --artifacts-path <scratchpad>/build --filter "FullyQualifiedName~LiveControl|FullyQualifiedName~ReadGate"`
- [ ] **Step 3: Implement.** `ResetBudgets` sets both `_used` to 0 with `Interlocked.Exchange` (line and GPU
  untouched). `LiveControl` reads lines with `ReadLineAsync(stoppingToken)`; null → `StopApplication()`. Log resets
  as "Run limits reset from the window".
- [ ] **Step 4: Run, expect PASS**, then the whole suite.
- [ ] **Step 5: Prove the pipe (spike, not committed).** In the scratchpad write `spike.ps1` that runs
  `dotnet run --project src/ReceiptExtractor.Api -c Release --no-launch-profile -- --urls http://localhost:5091 --LiveDemo:Enabled=true --LiveDemo:Control=true`
  inside `try { } finally { Write-Host 'finally ran' }`, and a small C# or PowerShell harness that starts
  `powershell.exe -NoProfile -ExecutionPolicy Bypass -File spike.ps1` with redirected stdin/stdout, waits for
  "Live demo:", writes `reset-run`, sees "Run limits reset", then closes stdin. Expected: "Run limits reset" in the
  output, the process exits, "finally ran" printed. No Funnel involved. If lines or end of input don't arrive: stop,
  ledger it, and switch `LiveControlIo` to a named pipe whose name the script passes, before Task 2.
- [ ] **Step 6: Commit** `Live demo: control over stdin (reset-run, stop, end of input stops it)`.

### Task 2: Resettable per-visitor limits

**Files:**
- Create: `src/ReceiptExtractor.Api/LiveDemo/VisitorLimits.cs`
- Modify: `LiveDemo/LiveDemoApp.cs` (drop the two `AddPolicy`s, keep the global upload limiter and its `OnRejected`
  "busy" branch; add the visitor middleware), `LiveDemo/LiveDemoEndpoints.cs` (replace `RequireRateLimiting` with
  `.WithMetadata(new VisitorLimit(ReadGate.Work.Photo|Question))`), `LiveDemo/LiveControl.cs` (`reset-visitors`)
- Test: `tests/ReceiptExtractor.Tests/VisitorLimitsTests.cs` (new), `ManualTime.cs` (new helper), `LiveDemoTests.cs`,
  `LiveControlTests.cs`

**Interfaces:**
- Consumes: `ReadGate.Work`, `LiveControl` hook list, `LiveDemoOptions`.
- Produces: `public sealed class VisitorLimits(IOptions<LiveDemoOptions> options, TimeProvider time)` with
  `bool TryTake(string visitor, ReadGate.Work kind)`, `void Reset()`, `int AtLimit { get; }` (visitors at either
  limit in their current window; expired entries dropped as met). `public sealed record VisitorLimit(ReadGate.Work Kind);`
  endpoint metadata.
- Produces (tests): `ManualTime : TimeProvider` with `DateTimeOffset Now` and `Advance(TimeSpan)`.

- [ ] **Step 1: Failing tests.** `VisitorLimitsTests`: `Counts_per_visitor_and_kind`; `New_window_after_an_hour`
  (ManualTime +1 h); `Reset_clears_everyone`; `At_limit_counts_visitors` (one at reads, one at questions, one
  under → 2; after the hour → 0); `Zero_turns_a_kind_off`. `LiveDemoTests`: existing
  `Each_visitor_gets_their_own_hourly_limit`, `Questions_have_their_own_hourly_limit`,
  `Photo_limit_keeps_its_own_message` must still pass unchanged; new `Busy_refusal_does_not_use_the_visitor_count`
  (`PerVisitorPerHour=1`, `MaxWaiting=0`: hold a read so the upload limiter refuses a second visitor's upload as busy
  (503), release, that visitor's next upload is 200). `LiveControlTests`: `Reset_visitors_command_clears_the_limits`
  (`PerVisitorPerHour=1`: 200, 429, write `reset-visitors`, 200; log "Visitor limits reset from the window").
- [ ] **Step 2: Run, expect FAIL** (`VisitorLimits` missing; the new LiveDemo test may pass already, which is fine:
  it guards the move).
- [ ] **Step 3: Implement.** Middleware after `app.UseRateLimiter()`: if the endpoint has `VisitorLimit` metadata
  and `TryTake(RemoteIpAddress ?? "unknown", kind)` is false, return the same `Results.Problem` 429 as today
  (`OverLimit`/`QuestionLimit`). It runs before the handler binds the form, so a refused upload is not read in.
- [ ] **Step 4: Run, expect PASS**, then the whole suite.
- [ ] **Step 5: Commit** `Live demo: our own per-visitor limits, resettable (reset-visitors)`.

### Task 3: Idle stop and status lines

**Files:**
- Create: `src/ReceiptExtractor.Api/LiveDemo/IdleWatch.cs`, `LiveDemo/LiveStatusReporter.cs`
- Modify: `LiveDemo/LiveDemoApp.cs` (activity middleware before `UseRateLimiter`; idle loop; `stopAt` from start),
  `LiveDemo/LiveControl.cs` (`status`, status after resets)
- Test: `tests/ReceiptExtractor.Tests/IdleWatchTests.cs` (new), `LiveControlTests.cs`, `LiveDemoTests.cs`

**Interfaces:**
- Consumes: `ReadGate`, `VisitorLimits`, `LiveControlIo`, `LiveControlProtocol`, `ManualTime`.
- Produces: `public sealed class IdleWatch(IOptions<LiveDemoOptions> options, TimeProvider time)`:
  `void Touch()`, `DateTimeOffset? StopAt` (null when `IdleStop` is 0), `IdleState Check()` with
  `public enum IdleState { Fine, Warn, Stop }` (`Warn` once per quiet spell, when ≤ 5 min left).
- Produces: `public sealed class LiveStatusReporter` (singleton): `void Write()` — writes
  `LiveControlProtocol.Format(...)` to `LiveControlIo.Output` when `Control` is on, else nothing.
- The idle loop is a `BackgroundService` using `PeriodicTimer` every `min(30 s, IdleStop / 4)`; on `Warn` it logs
  "The live demo stops in 5 minutes if nobody uses it", on `Stop` "Nobody has used the live demo for {minutes}
  minutes; stopping." then `StopApplication()`. It also calls `Write()` every 60 s.

- [ ] **Step 1: Failing tests.** `IdleWatchTests` (ManualTime): `Stops_after_the_quiet_time`; `Touch_restarts_the_wait`;
  `Warns_once_five_minutes_before`; `Zero_never_stops` (`StopAt` null, `Check` Fine after days). `LiveDemoTests`:
  `Stops_itself_when_nobody_uses_it` (`IdleStop=00:00:00.4` → stopping within a few seconds);
  `A_refused_request_counts_as_use_and_live_does_not` (with `IdleStop=00:00:01`: `GET /api/live` every 200 ms doesn't
  keep it alive; a refused POST does push `StopAt` later). `LiveControlTests`: `Status_command_writes_a_status_line`
  (parse it: reads/questions match the options, `atLimit` 0, `stopAt` ≈ start + StopAfter);
  `Status_line_after_each_request_and_reset` (a read → a new line with `readsLeft` one lower; `reset-run` → a line
  with `readsLeft == reads`); `Status_line_has_counts_only` (after a read from 203.0.113.7, no
  output line contains "203.0.113.7", the visitor code from the log, or a field value from the fake extractor);
  `No_status_lines_without_control`.
- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3: Implement.** Activity middleware: `POST` to `/api/extract` or `LiveDemoEndpoints.AskPath` →
  `Touch()` before `next`, `Write()` after. Print a status line once at `ApplicationStarted`.
- [ ] **Step 4: Run, expect PASS**, then the whole suite.
- [ ] **Step 5: Commit** `Live demo: stops after an hour without visitors; status lines for the window`.

### Task 4: The window

**Files:**
- Modify: `scripts/live-demo.ps1` (`[switch]$Controlled` → adds `--LiveDemo:Control=true`; banner text says how to
  stop in either mode), `scripts/LiveDemoLauncher/LiveDemoLauncher.csproj` (`WinExe`, `net10.0-windows`,
  `UseWindowsForms`, `<Compile Include="..\..\src\ReceiptExtractor.Api\LiveDemo\LiveControlProtocol.cs" Link="LiveControlProtocol.cs" />`),
  `scripts/LiveDemoLauncher/Program.cs`
- Create: `scripts/LiveDemoLauncher/LiveDemoWindow.cs`, `scripts/LiveDemoLauncher/ScriptProcess.cs`
- Test: `tests/ReceiptExtractor.Tests/SyncTests.cs` (one fact)

**Interfaces:**
- Consumes: `LiveControlProtocol`, `LiveStatusLine`.
- Produces: `ScriptProcess` — `Start()`, `Send(string command)`, events `Line(string)` / `Status(LiveStatusLine)` /
  `Exited(int)`, `StopAsync()` (send `stop`, wait 20 s, else `tailscale funnel --https=443 off` with tailscale.exe
  found on PATH or under `Program Files\Tailscale`, then kill the tree). Stdout/stderr read with the OEM code page
  (`Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage)`, after registering
  `CodePagesEncodingProvider`); exit detected via `Exited`, never via end of stdout.

- [ ] **Step 1: Failing test.** `SyncTests.Launcher_compiles_the_control_protocol`: the launcher csproj contains a
  `Compile Include` of `LiveDemo\LiveControlProtocol.cs`, and `live-demo.ps1` contains `--LiveDemo:Control=true`.
- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3: Implement** the script switch, csproj, `ScriptProcess` and the window per the spec's Part 2: state
  line (Starting… / ● Live / Stopping… / Stopped), address from "Live demo is on at …" with Copy, run and visitor
  counts, "Stops at HH:mm if nobody uses it (HH:mm at the latest)", the three buttons (resets enabled only while Live),
  log box (last 1000 lines), minimize → tray (`NotifyIcon` with `app.ico`, tooltip "Live demo · N reads left", menu
  Show / Reset run limits / Reset visitor limits / Stop, double-click shows), balloon when `idleStopAt` is ≤ 5 min
  away (once per quiet spell), X asks "Stop the live demo?" while live and closes after the script exits; after a stop
  by itself the window stays on "Stopped".
- [ ] **Step 4: Run** the SyncTests fact (PASS) and `dotnet publish scripts/LiveDemoLauncher -o publish/live-demo`
  (builds with no warnings about the linked file).
- [ ] **Step 5: Manual check** with the real live demo (Funnel goes on; keep it short): starts and shows Live and the
  address; `curl` a read through the address and the counts drop; Reset run limits / Reset visitor limits update the
  counts; minimize → tray → restore; Stop → "Funnel is off" in the log and `tailscale funnel status` shows nothing;
  run again with `-IdleStop` lowered via `$env:LiveDemo__IdleStop='00:02:00'` → balloon then stop; run again and kill
  `LiveDemo.exe` in Task Manager → within seconds `tailscale funnel status` shows nothing. Write down each result.
- [ ] **Step 6: Commit** `LiveDemo.exe: a window with the demo's state, limit resets and Stop`.

### Task 5: Docs

**Files:** `docs/live-demo.md`, `docs/development.md`, `README.md` (only if it describes the console),
`CLAUDE.md` (live demo paragraph), `docs/superpowers/specs/2026-09-28-live-demo-design.md` (one-line pointer)

- [ ] **Step 1:** `live-demo.md`: the window, both resets, idle stop and `LiveDemo:IdleStop`, `Control`, that a plain
  script run still works; `development.md`: project-structure line for the launcher (a window now) and its build line.
  CLAUDE.md: "control is the process's stdin only (`--LiveDemo:Control=true`), never an HTTP endpoint; the protocol
  file is compiled by the launcher too; idle stop is `LiveDemo:IdleStop`".
- [ ] **Step 2:** whole suite green; `npm` untouched (no web change).
- [ ] **Step 3: Commit** `Docs: the live demo window`.
