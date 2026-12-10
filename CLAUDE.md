# Notes for Claude

## Keep README.md current
Update README.md in the same change whenever any of these happen:
- A roadmap step is completed (update the status line and "Last updated" date)
- `eval/RESULTS.md` changes (copy the new numbers into the bake-off table)
- A new script, folder, or setup step is added (update the "Running …" / "Project structure" sections, which live in
  `docs/development.md`; the README only has Try it for users)
- A notable finding or known issue appears (add it to "What I learned" / "Known issues"; the README keeps the main
  lessons, smaller ones go in "More things I learned" in `docs/development.md`)

Keep ROADMAP.md checkboxes in sync too.

## Project facts
- Scope: SCOPE.md. Roadmap: ROADMAP.md.
- Extraction: vision model `qwen3-vl:8b-instruct` via Ollama (won the step 3 bake-off).
- Merchant: store name or company name both count; equivalents in `eval/merchant_aliases.json`.
- Backend: ASP.NET Core (.NET 10) minimal APIs in `src/ReceiptExtractor.Api`, EF Core + SQLite, xUnit tests in `tests/`.
  The extraction prompt lives in both `OllamaExtractor.Prompt` and `eval/try_vision.py` — keep them in sync.
  Photos are shrunk to 1600 px on the longest side before the model reads them: `PhotoForModel.MaxSide`, `MAX_SIDE` in
  `eval/try_vision.py` and `MAX_PHOTO_SIDE` in `web/src/imageTools.ts` (the phone shrinks before uploading); SyncTests.
  (User hints for "re-extract with my changes" are appended at runtime by `Extraction/UserHints.cs`; API and the live
  demo's `hints` form field only. `ReextractRequest.Check` holds the rules for both.)
- Frontend: React + TypeScript + Vite PWA in `web/`; dev server proxies `/api` to the API on :5036.
  Version (footer): YY.M.D.X (26.8.1.1, no leading zeros) from git at build time in `web/version.ts` (day of the newest commit, X = commits
  that day on first-parent history, i.e. merged PRs on main); `APP_VERSION` overrides; Cloudflare Pages (`CF_PAGES`) clones shallow, so it fetches the history first; none in other shallow clones or Docker.
  VAT checks exist in both `ReceiptValidator.cs` and `web/src/format.ts` — keep them in sync.
  Confidence score (spec `docs/superpowers/specs/2026-10-01-confidence-score-design.md`; only date and total gate review, `GatedFields`): token logprobs from Ollama →
  `ConfidenceScorer.cs` (copy in `eval/confidence.py`) → `ConfidenceGate.cs` (copy in `web/src/confidence.ts`); shared
  cases in `tests/confidence-cases.json`. `Ollama:MinConfidence` is in `appsettings.json`, the `OllamaOptions` default
  and `MIN_CONFIDENCE` in `demoApi.ts` (SyncTests); re-pick it with `eval/calibrate_confidence.py` after a model or
  prompt change.
  Demo site (`npm run build:demo`, Cloudflare Pages): `web/src/demo/demoApi.ts` stands in for the API in the browser;
  when an endpoint's rules change, change demoApi too. No real receipt photos on the demo, ever: only the synthetic ones
  from `eval/make_demo_receipts.py` (re-run its `read` step after a prompt change).
  Live demo (`scripts/live-demo.ps1`, spec in `docs/superpowers/specs/2026-09-28-live-demo-design.md`): `--LiveDemo:Enabled=true`
  starts `LiveDemo/LiveDemoApp.cs` instead of the app. It must never register the database, storage or static files, and
  never log fields or images. Uploads stay in memory only because of `WithFormOptions` on `/api/extract` (ASP.NET
  spools anything over 64 KB to %TEMP% otherwise). The web side is `web/src/demo/liveReader.ts` (`VITE_LIVE_URL`); visitor-facing messages
  live in `LiveDemoEndpoints` and `liveReader.ts`/`demoApi.ts`.
  The window (`LiveDemo.exe`, `scripts/LiveDemoLauncher`, spec `docs/superpowers/specs/2026-12-05-live-demo-window-design.md`)
  controls the service only through its stdin (`--LiveDemo:Control=true`, `LiveControl.cs`), never an HTTP endpoint
  (Funnel arrives from loopback, so "local only" is public). `LiveControlProtocol.cs` is compiled by the launcher too
  (base library only; SyncTests). Per-visitor limits are `VisitorLimits` (resettable), idle stop is `LiveDemo:IdleStop`.
- AI analyst (spec `docs/superpowers/specs/2026-12-03-ai-analyst-design.md`, plans in `docs/superpowers/plans/`): code in
  `src/ReceiptExtractor.Api/Analyst/`. It never writes to `receipts.db`: `AnalystConnection` opens it read-only per
  question and builds the views from `Analyst/views.sql` as temp tables (not views: SqlGuard denies every base-table
  read). `views.sql` and `prompts/*.md` are embedded in the API and read by the eval too; their hashes are
  `schema_version`/`prompt_version` (LF via `.gitattributes`). `prompts/schema.md` must match the views
  (AnalystResourcesTests) and use made-up examples only. Merchant grouping: `MerchantNames.cs` + `merchant-aliases.json`,
  cases shared in `tests/merchant-cases.json`. Every new attack idea goes into `SqlGuardTests.Attack_is_blocked`.
  Eval in `eval/analyst/`: `fixture.db` is made-up receipts rebuilt from a seed (today pinned to 2026-11-18; gold
  SQL dates in `cases.yaml` follow it); `receipts_table.sql` must match the app's table (FixtureSchemaTests); the
  Python merchant port (`merchant_names.py`) must match `MerchantNames.cs` (shared cases).
  Every model call goes through `LlmGateway` (Ollama tiers on Ollama's `/api/chat`, cloud tiers on OpenAI-compatible
  `/chat/completions`; tier BaseUrls end in `/v1` either way; the local 8B follows `Ollama:Model`/`Ollama:BaseUrl`
  unless `Analyst:Local` is set). A tier on the photo model also takes `Ollama:ContextLength`/`KeepAlive`
  (`UseOllamaForLocal`): a different num_ctx makes Ollama reload the model on every photo/question switch. Calls are logged to `analyst.db` in the data folder
  (`LlmCallLog`), never with prompt or answer text. `AddAnalyst` is for the app only; the live demo registers the analyst with `AddLiveAnalyst` (no files: analyst.db, the call log and the caches are files; 8B only), so nothing a visitor asks is kept.
  The receipts behind an answer: `AnswerReceipts.cs` derives them from the executed SQL's `WHERE` (both derived queries
  through SqlGuard) and keeps them only when they reconcile with the result; never cached, never from the model.
  `analystAnswers.ts` follows its rules for the demo's examples; `AnswerReceiptsCoverageTests` runs it over the committed
  eval outputs on `fixture.db` (at least 25 lists), so re-running the eval can move that floor.
  `ANALYST_OLLAMA=1` runs the real-model smoke test (`OllamaFact`).
  Endpoints: `Endpoints/AnalystEndpoints.cs` (`POST /api/analyst/ask`, `GET /api/analyst/usage`), mapped in
  `Program.cs` only; the live demo maps `POST /api/ask` instead, never `/api/analyst/*` (LiveDemoTests). The Ask page's `ANALYST_EXAMPLES` (`web/src/api.ts`) are
  answered on the demo site by `web/src/demo/analystAnswers.ts` (a test checks every example gets an answer; the "not counted" notes match `AnswerChecks.ReviewLines` via `tests/review-lines-cases.json`); when
  the ask endpoint's response changes, change `AnalystAnswer` in api.ts and demoApi too (`demoApi.askAnalyst`/`liveReader.ask` and `LiveAsk.Check` share the question and receipt rules; keep them in sync; `liveAsks()` says whether the PC answers questions).
  The loop is `AnalystService` (prompts `prompts/system.md` and `answer.md`; `prompt_version` hashes every
  `prompts/*.md`). Code formats money and checks every number in the answer (`AnswerChecks`); the model never does
  date math (`QuestionContext`). Tiers in `Analyst:Routing` order (default list in code only, never in appsettings:
lists merge by index; `local` 8B, then `local-large` 14B, default
  `qwen3:14b` in `appsettings.json` and the `AnalystOptions` default, kept equal by a test; Docker doesn't pull it and a
  missing tier is just skipped). The answer sentence is always the 8B's. `AnalystCache` keeps exact-match SQL and
  answer caches in `analyst.db` (answer text included, 30-day purge); cached SQL always goes back through SqlGuard.
  Eval: `python -m eval.analyst.run [--model local|large|routed]` (needs Ollama; caches off) drives the API's
  `--AnalystEval:Enabled=true` mode and writes `eval/analyst/outputs/<model>.json`, which is committed: re-run them
  after any prompt change, commit them and report the diff they print (`--offline` re-scores without a model).
  `--judge` (or `python -m eval.analyst.judge`) adds the faithfulness judge: a separate pass on `qwen3:14b`
  (`Analyst:Judge` tier, `prompts/judge.md`, eval only). The Python hashes (`eval/analyst/versions.py`) match
  `AnalystResources.Hash` via the shared vectors in `tests/analyst-hash-cases.json`. CI runs `--offline --check`:
  stale outputs, any failing adversarial case or routed under 85% fail it. Don't tune the prompts on held-out cases;
  new cases go in as `holdout: true`.
- Packaged exe: `publish.cmd` builds web/dist into the API's wwwroot, then a self-contained single-file
  win-x64 publish. Non-Development runs use a `data` folder next to the exe and port 5080 (`Hosting/DesktopMode.cs`).
- Docker: `Dockerfile` (same app, Linux) + `docker-compose.yml` (app only; `--profile ai` adds Ollama + `ollama-pull`).
  The default model is in `appsettings.json`, `docker-compose.yml` (twice) and `scripts/pull-model.sh` — keep them in sync.
  Docker seeds an empty DB (`Seeding/`, `Seed:Enabled`): labeled receipts from `datasets/` + made-up ones. Label JSON
  categories must be one of the app's categories.
  Docker can't use the AMD GPU on Windows: test with `OLLAMA_URL=http://host.docker.internal:11434 docker compose up`.
- DB is created with `EnsureCreated()` (no migrations yet): when adding a column to the entity, also add it to
  `Data/SchemaPatches.cs` so existing `receipts.db` files get it (other schema changes still need the DB deleted).
- Windows dev machine, Visual Studio, Python venv in `.venv`, AMD Radeon GPU (PaddleOCR can't use it).
- New dataset photos: run `python eval/photo_metadata.py strip <photo>` first (phone photos carry GPS;
  `eval/test_photo_metadata.py` fails otherwise), then re-run the eval.
- Never commit `eval/preds/` (contains receipt OCR text incl. TINs). `eval/model_outputs/` (fields only) IS committed:
  after changing the prompt, re-run `python eval/run_eval.py --only vision` and commit it, or CI fails.
- CI (`.github/workflows/ci.yml`) fails if eval core accuracy < 85%. VAT check cases shared by C#/TS/Python: `tests/vat-cases.json`;
  `SyncTests.Prompt_matches_the_eval_prompt` enforces the prompt sync.
