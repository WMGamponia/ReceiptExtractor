# Demo site and live demo

How the demo site at **https://receipt-tracker-demo.pages.dev** is built and deployed, and how the on-demand live demo works. For trying the app, see [Try it](../README.md#try-it) in the README.

## Demo site (no install)

`npm run build:demo` builds the web app as a static site that needs no server and no AI model, for Cloudflare Pages:

- **Made-up data only.** 40 confirmed receipts over the past year fill the Spending page, dated relative to today so it never looks stale. Everything a visitor does stays in their browser (`localStorage`); **Start empty** removes every receipt (made-up ones too) so visitors can try it with only their own, and **Reset demo** brings the made-up ones back.
- **Real model answers on synthetic receipts.** Real receipt photos are personal data, so they never go on the demo. `eval/make_demo_receipts.py` draws five made-up PH receipts (made-up stores, TIN `000-000-000-000`: a carinderia, a supermarket with a VAT tax table, a pharmacy with a senior citizen discount, a tilted and faded gas-station slip, a non-VAT sari-sari store) and has the real app read them with `qwen3-vl:8b-instruct`. On **Add**, picking one replays the model's actual answer after the time it really took, mistakes included: it files the sari-sari store under Food.
- Uploading your own photo explains that reading receipts needs the model on your own computer, **unless the live demo is on** (below); so does **Re-extract**.

How it works: `src/api.ts` exports `demoApi` (`src/demo/`) instead of the HTTP client when built with `--mode demo`. It mirrors the API's rules (validation, checks, bulk confirm, corrections) and ports the summary periods and CSV export to TypeScript; the normal build contains none of it.

```bash
cd web
npm run build:demo                     # -> web/dist
npx vite preview --mode demo           # try it at http://localhost:4173

# after changing the prompt or the synthetic receipts (needs the app running with Ollama):
python eval/make_demo_receipts.py render
python eval/make_demo_receipts.py read --api http://localhost:5080
```

**Deploying to Cloudflare Pages:** Workers & Pages → Create → Pages → Connect to Git → this repo, then: root directory `web`, build command `npm run build:demo`, build output `dist`, environment variable `NODE_VERSION` = `24`. Every push to `main` redeploys. Page routes such as `/receipts/…` work without extra setup (Pages serves `index.html` for them).

## Read on the author's PC (live demo, on demand)

While I run `scripts/live-demo.ps1`, visitors' **own** photos are read by the real model on my PC and the answer comes back to their browser; everything else still happens in the browser. It's off by default, and the site falls back to the samples when it is.

- **Nothing is kept.** The API starts in a separate, minimal mode (`--LiveDemo:Enabled=true`, `src/ReceiptExtractor.Api/LiveDemo/`) that registers no database and no storage: three endpoints (`GET /api/live`, `POST /api/extract`, `POST /api/ask`), the photo read in memory and dropped. Logs have size, time and outcome only. My real app (port 5080) and Ollama are never exposed.
- **Limits:** photos up to 15 MB (bigger uploads are cut off unread), one photo at a time on the GPU (3 more may wait), 20 per visitor an hour, 100 per run, 2 minutes per photo. It stops itself after an hour with no photo or question arriving (`LiveDemo:IdleStop`, `00:00:00` turns it off; checking whether the PC is on doesn't count) or after 3 hours at the latest (`LiveDemo:StopAfter`). Only `receipt-tracker-demo.pages.dev` may read the answers (CORS).
- **In the browser:** `web/src/demo/liveReader.ts` checks whether the PC is on (`VITE_LIVE_URL`), sends photos two at a time (the next one uploads while one is read; more would fill the PC's shared line), and turns errors into plain messages. Samples always replay their recorded answers.
- **Re-extract** works on a visitor's own photo while it's still open in the page: it's sent again with the corrected fields (an optional `hints` form field, the same `{ "fields", "locked" }` as `/api/receipts/{id}/reextract`, checked by the same rules). The model is told they're correct and they come back unchanged. Sample receipts still need the model on your own computer.
- **Questions too.** On the Ask page, any question about the visitor's own demo receipts goes to `POST /api/ask` on my PC (`LiveAsk.cs`, `LiveAnalyst.cs`), not just the four examples. The page says so above the question box: "While the author's PC is on, your question and your demo receipts' fields are sent there to answer it; nothing is kept." Only the fields go (merchant, date, amounts, category, never photos), at most 500 receipts and a question of up to 500 characters, and a whole request of up to 256 KB. The analyst runs without any file (`AddLiveAnalyst`: no `analyst.db`, no call log, no caches; the 8B only), and logs have size, time and outcome only. `liveAsks()` in the browser tells the page whether the PC answers questions.
- **Question limits:** 10 per visitor an hour, 100 per run, 90 seconds from the GPU turn. They share the one GPU line with photos. Refused attempts (a 400 for a bad question, a 503 when busy, a 429 over the budget) still count against the visitor's 10 an hour, because that limit runs before the endpoint.
- **Checked with the real model:** "How much did I spend on food this month?" over 20 made-up receipts answered correctly (₱746.75) in about 15 s including the model load; a Taglish question took about 2 s. No file was written (checked with `TEMP` pointed at an empty folder).
- **Known issue:** a question with a fake "system:" note in it makes the 8B filter on the wrong dates. Without the 14B, the visitor gets "nothing found". It never gets past the SQL guard or the answer checks; it just doesn't answer.

One-time setup:
1. Install [Tailscale](https://tailscale.com/download) and sign in.
2. In the Tailscale admin console, rename this PC (e.g. `receipt-demo`) so its real name isn't in the public address.
3. Run the script once: the first `tailscale funnel` prints a link to allow Funnel (and HTTPS) on the tailnet.
4. Cloudflare Pages → the project → Settings → Variables: `VITE_LIVE_URL` = the address the script prints (`https://receipt-demo.<tailnet>.ts.net`), then redeploy.

```powershell
powershell -ExecutionPolicy Bypass -File scripts\live-demo.ps1   # needs Ollama with the model; Ctrl+C to stop
```

It starts Ollama and Tailscale if they aren't running. When it stops, or fails on the way, it turns Funnel off and closes whichever of the two it opened, so the PC is left as it was: closing Tailscale takes the PC off the tailnet, and closing Ollama stops its server and frees the GPU. The app an error points you to is left open (Ollama when the model still needs downloading, Tailscale when you need to sign in). Apps that were already running are left alone.

**Or double-click `LiveDemo.exe`**, a window that runs the script for you (build it once with `dotnet publish scripts/LiveDemoLauncher -o publish/live-demo`; it remembers this checkout's folder, so build it on the PC that runs the demo). It shows:
- whether it's on, and the public address (Copy);
- what's left of the run's 100 reads and 100 questions, and how many visitors are at their hourly limit;
- when it stops if nobody uses it, and at the latest;
- **Reset run limits** (both run budgets full again) and **Reset visitor limits** (every visitor's hourly counts back to 0), without restarting it: for when someone you invited runs out;
- **Stop**, and the log: simple by default (build output, the Funnel banner and ASP.NET's start-up lines hidden; everything else, and every warning and error, shown), with **Show details** for the full log. If the demo never goes live, it switches to details by itself so the error shows in full.

Only one window opens at a time, and the script won't start while something already uses its port (a second run would otherwise turn off the running one's Funnel on its way out). Minimizing hides it to the tray (double-click the icon to bring it back; the icon's menu has the same buttons), with a notice 5 minutes before an idle stop. Closing it stops the demo (it asks first while it's on), and every way it stops ends with Funnel off: if the window itself is killed, the service sees its input close and stops, and the script turns Funnel off.

How it talks to the service: the script's `-Controlled` switch starts the service with `--LiveDemo:Control=true`; the window then writes commands (`reset-run`, `reset-visitors`, `stop`, `status`) to its stdin and reads `@live-status {json}` lines (counts only) from its stdout (`LiveControl.cs`, `LiveControlProtocol.cs`, which the launcher compiles too). There is deliberately no HTTP way in: Funnel delivers visitors from this PC's own loopback, so a "local only" endpoint would be public. A plain script run doesn't read stdin.

To try a Cloudflare preview of a branch (only one site may read the answers): set `VITE_LIVE_URL` for Preview builds too, and add `-AllowedOrigin https://<branch>.receipt-tracker-demo.pages.dev`.

Trying it without the tunnel: run the API with `--urls http://localhost:5090 --LiveDemo:Enabled=true --LiveDemo:AllowedOrigin=http://localhost:4173`, then `VITE_LIVE_URL=http://localhost:5090 npm run build:demo` and `npx vite preview --mode demo`.

Design specs: [docs/superpowers/specs/2026-09-28-live-demo-design.md](superpowers/specs/2026-09-28-live-demo-design.md), and for the window [2026-12-05-live-demo-window-design.md](superpowers/specs/2026-12-05-live-demo-window-design.md).
