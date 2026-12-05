# Receipt Tracker — Roadmap

Steps to take the project from scope to finished.

## 1. Lock the MVP scope
- [ ] Core loop: snap receipt → extract merchant, date, total, VAT → confirm/fix → summaries (daily, weekly, monthly, quarterly, yearly)
- [ ] Write down non-goals (multi-user, bank sync, etc.) so the project doesn't balloon

## 2. Build the dataset first
- [ ] Collect 30–50 of my own receipts: faded thermal paper, handwritten sari-sari store receipts, crumpled Grab and Mercury Drug receipts
- [ ] Hand-label each one as JSON (ground truth)
- [ ] Redact TINs and card digits before committing anything to the repo

## 3. Bake off extraction approaches ✅
- [x] **A:** Traditional OCR (PaddleOCR or Tesseract) + local LLM for parsing
- [x] **B:** Local vision model via Ollama reading the image directly
- [x] Score field-level accuracy against the labels and pick the winner
- [x] Save the comparison table for the README

**Winner: vision (`qwen3-vl:8b-instruct`)** — 95% core accuracy, slowest receipt 17.5s, on 7 receipts. Tesseract + LLM: 19%. See `eval/RESULTS.md`.

## 4. Build the backend ✅
- [x] ASP.NET Core (.NET 10) + SQLite via EF Core — chosen to match C#/.NET job postings
- [x] Run extraction as a background job with a status endpoint (`POST` returns 202, poll `GET /api/receipts/{id}`)
- [x] Validate output against a strict schema (Ollama structured output + parsing)
- [x] Flag suspicious fields for review (VAT math, missing/future date, missing total)
- [x] Unit tests for VAT math, merchant rules, parsing, record naming
- [x] First end-to-end run against Ollama on my machine (tested with Postman)

## 5. Build the frontend
- [x] TypeScript PWA with camera capture (React + Vite, installable, `web/`)
- [x] Review-and-correct screen (image beside the form, live VAT check, future-date warning, fills in VAT / VATable sales from the total)
- [x] Image viewer: rotate, zoom, pan; save the rotation without re-running extraction (zoom is view-only)
- [x] Bulk confirm from the To-review list (checkboxes + "select all ready to confirm")
- [x] Delete receipts — one from the review screen, or bulk from the Confirmed / All tabs (removes records and image files)
- [x] List tab kept in the URL, so saving or cancelling a receipt returns to the tab you came from
- [x] Dashboard (daily → yearly, per-category totals, recent-period chart) + `GET /api/summary`
- [x] Re-extract with corrections: fields the user fixed are locked and given to the model as known-correct; it re-reads the rest
- [x] Log every user correction (free eval data) — stored per receipt as "field: model → you"
- [x] First end-to-end run on my machine (laptop + phone)

## 6. Add PH-specific touches ✅
- [x] PHP formatting: ₱10,495.00 everywhere (also in backend messages, whatever the PC's region); amounts in the form with commas; buttons to move a misplaced decimal point
- [x] VAT-inclusive math (12% baked into the total): "Work out VAT from the total" splits a total into VATable sales + VAT
- [x] VAT-exempt sales and discounts (senior citizen / PWD): extracted, editable, included in the VAT check
- [x] Service charge (restaurants): extracted, editable, in the CSV, counted in the VAT check on top of the breakdown or inside it
- [x] Sensible local categories: Food, Groceries, Transport, Fuel, Health, Utilities, Shopping, Other, with PH examples in the prompt (Mercury Drug → Health, Petron → Fuel, Lazada → Shopping)
- [x] CSV export for freelancers tracking expenses: **Export CSV** on the Spending page for the period shown (`GET /api/receipts/export.csv`), confirmed receipts, opens cleanly in Excel
- [x] Keep it a tracker, not a tax tool (README: "A tracker, not a tax tool")

## 7. Package it ✅
- [x] Windows: single `ReceiptTracker.exe` (API + web app) via `publish.cmd`; data stored next to the exe
- [x] `docker compose up` starts the API + web app + SQLite (~1 GB download); `--profile ai` adds Ollama and downloads the model. Or point it at Ollama on the host (`OLLAMA_URL`) to use your GPU
- [x] Model-pull script: `scripts/pull-model.ps1` / `.sh` (also run by the `ollama-pull` container)
- [x] Seed data (Docker, empty database only): the labeled receipts (18 now) with photos wait in To review; 40 made-up receipts over the last 12 months are confirmed

## 8. Tests and CI ✅
- [x] Unit tests for parsing and VAT math: xUnit, vitest and Python `unittest`; the three VAT checks share `tests/vat-cases.json`, and a test keeps the app's prompt identical to the eval's
- [x] Cache model outputs so the eval runs in GitHub Actions without a GPU: `eval/model_outputs/` (fields only, no OCR text), scored with `run_eval.py --offline --check`; CI fails under 85% core accuracy or on stale outputs
- [x] GitHub Actions on every PR: API tests, web lint/test/build, eval, Docker build

## 9. Deploy a demo ✅
- [x] Frontend on Cloudflare Pages in "demo mode" with pre-parsed sample receipts (no hosted model, no bill): https://receipt-tracker-demo.pages.dev
  - [x] Demo build (`npm run build:demo`): made-up data in the browser; synthetic receipts (no real photos) with the real model's answers
  - [x] Cloudflare Pages, redeploys on every push to `main`
- ~~"Try it live" link from my PC~~ — dropped: without a domain (so no Cloudflare Access) it would be a public, login-free door into my PC where every visitor sees everyone else's uploads
- [x] Live demo, on demand instead: while I run `scripts/live-demo.ps1`, the demo site sends visitors' own photos to an extract-only mode of the API on my PC (Tailscale Funnel) and keeps the results in their browser. Nothing is stored on the PC; 20 per visitor an hour, 100 per run, stops after 3 hours
- [x] The live demo answers questions too: on the demo site, any question over a visitor's own demo receipts goes to `POST /api/ask` on my PC (the 8B only, in memory, no files); 10 questions per visitor an hour, 100 per run
- [x] Record a 30-second GIF of the real local flow: `docs/demo.gif` (synthetic receipt, made-up data only), in the README

## 10. Write the README
- [x] Architecture diagram (how a receipt flows; how the AI analyst answers)
- [x] Eval results table (extraction bake-off; AI analyst)
- [x] Tradeoffs made (local-first, vision vs OCR, the analyst's trade-offs)
- [x] "Why local-first" section — receipts are personal data, so on-device is a real feature, not just a cost hack

## 11. AI analyst (ask questions in plain language)
Spec: `docs/superpowers/specs/2026-12-03-ai-analyst-design.md`. Local-first: the cloud is off by default.
- [x] M1: read-only connection, curated views, schema description, SQL guard + attack tests
- [x] M2: synthetic fixture DB, first 15 eval cases, execution-match scorer
- [x] M3: LLM gateway (local 8B), call log, config
- [x] M4: question → SQL → answer loop with retries; eval baseline
- [x] M5: local 14B escalation, fallback, SQL and answer caches; compare 8B vs routed
- [x] M6: 48 cases incl. Taglish and attacks (31 held out), faithfulness judge, run-to-run diff, CI check
- [x] M7: API endpoints, Ask page (answer, SQL, result table, badge), usage stats, demo-site answers to the example questions
- [x] M8: README: architecture diagram, how to try it, results table, trade-offs, lessons and known issues
- [x] The receipts behind an answer on the Ask page, found by code from the answer's SQL and shown only when they add up to it (spec `docs/superpowers/specs/2026-12-05-answer-receipts-design.md`)
