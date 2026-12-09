<#
  Live demo: for a few hours, visitors of the demo site (receipt-tracker-demo.pages.dev) can have their own receipt
  photos read by the model on this PC, and ask questions about their demo receipts. Nothing is stored. See docs/superpowers/specs/2026-09-28-live-demo-design.md.

    powershell -ExecutionPolicy Bypass -File scripts\live-demo.ps1

  Stops by itself after an hour with nobody using it (LiveDemo:IdleStop) or after 3 hours (LiveDemo:StopAfter), or press
  Ctrl+C. Either way, Funnel is turned off again. LiveDemo.exe runs this with -Controlled: it then sends commands
  (reset limits, stop) on stdin and reads status lines from stdout; see docs/live-demo.md.
  To try a Cloudflare preview of a branch instead of the live site (only one site may read the answers):
    ... live-demo.ps1 -AllowedOrigin https://<branch>.receipt-tracker-demo.pages.dev
  One-time setup (Tailscale, Funnel, VITE_LIVE_URL in Cloudflare Pages): docs/live-demo.md.
#>
param([int]$Port = 5090, [string]$AllowedOrigin, [switch]$Controlled)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$project = Join-Path $root 'src\ReceiptExtractor.Api'
$model = (Get-Content (Join-Path $project 'appsettings.json') -Raw | ConvertFrom-Json).Ollama.Model

# 0. Not already running: a second run would fail on the port and then turn Funnel off under the one already live.
if (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue) {
    Write-Host "Something is already using port $Port. Is the live demo already running? Stop it first."
    exit 1
}

# From here on every way out (a missing model, Tailscale, a failed build, Funnel refused, the service stopping) turns
# Funnel off and closes the apps this script opened, so the PC is left as it was. The one an error says to use next
# (Ollama to download the model, Tailscale to sign in) is left open.
$startedOllama = $false
$startedTailscale = $false
$tailscaleExe = $null
try {
    # 1. Ollama is running (started if it isn't) and has the model.
    function Get-OllamaModels {
        try { Invoke-RestMethod 'http://localhost:11434/api/tags' -TimeoutSec 5 } catch { $null }
    }
    $tags = Get-OllamaModels
    $ollamaApp = Join-Path $env:LOCALAPPDATA 'Programs\Ollama\ollama app.exe'
    if (-not $tags -and (Test-Path $ollamaApp)) {
        Write-Host 'Starting Ollama...'
        Start-Process $ollamaApp
        $startedOllama = $true # closed again at the end: the app and its server
        for ($i = 0; $i -lt 30 -and -not $tags; $i++) {
            Start-Sleep -Seconds 1
            $tags = Get-OllamaModels
        }
    }
    if (-not $tags) {
        Write-Host "Can't reach Ollama on this PC. Start the Ollama app, then run this again."
        exit 1
    }
    if (-not ($tags.models.name -contains $model)) {
        Write-Host "The model $model isn't downloaded. Run scripts\pull-model.ps1, then run this again."
        $startedOllama = $false # left open: pull-model.ps1 needs it
        exit 1
    }

    # 2. Tailscale is installed and connected (the Tailscale app is started if it isn't; signing in is up to you).
    $tailscaleExe = (Get-Command tailscale -ErrorAction SilentlyContinue).Source
    $installed = Join-Path $env:ProgramFiles 'Tailscale\tailscale.exe' # not always on PATH
    if (-not $tailscaleExe -and (Test-Path $installed)) {
        $tailscaleExe = $installed
    }
    if (-not $tailscaleExe) {
        Write-Host "Tailscale isn't installed. Get it from https://tailscale.com/download, sign in, then run this again."
        exit 1
    }
    function Get-TailscaleStatus {
        # Fails (no JSON) while the Tailscale service is still starting.
        try { & $tailscaleExe status --json 2>$null | ConvertFrom-Json } catch { $null }
    }
    $tailscale = Get-TailscaleStatus
    $tailscaleApp = Join-Path (Split-Path $tailscaleExe) 'tailscale-ipn.exe'
    if ($tailscale.BackendState -ne 'Running' -and (Test-Path $tailscaleApp)) {
        Write-Host 'Starting Tailscale...'
        Start-Process $tailscaleApp
        $startedTailscale = $true # closed again at the end, which disconnects this PC from the tailnet
        for ($i = 0; $i -lt 20 -and $tailscale.BackendState -ne 'Running'; $i++) {
            Start-Sleep -Seconds 1
            $tailscale = Get-TailscaleStatus
        }
    }
    if ($tailscale.BackendState -ne 'Running') {
        Write-Host "Tailscale isn't connected. Open Tailscale, sign in or connect, then run this again."
        $startedTailscale = $false # left open, to sign in
        exit 1
    }
    $address = 'https://' + $tailscale.Self.DNSName.TrimEnd('.')

    # 3. Build first, so the tunnel never opens onto nothing.
    dotnet build $project -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) { exit 1 }

    # 4. Open the tunnel. The first time, this prints a link to allow Funnel on your tailnet.
    & $tailscaleExe funnel --bg $Port
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Funnel didn't start. If it printed a link, open it to allow Funnel, then run this again."
        exit 1
    }

    Write-Host ""
    Write-Host "  Live demo is on at $address"
    if ($Controlled) {
        Write-Host "  (VITE_LIVE_URL in Cloudflare Pages must be this address.) Stop it from the window."
    } else {
        Write-Host "  (VITE_LIVE_URL in Cloudflare Pages must be this address.) Press Ctrl+C to stop early."
    }
    Write-Host ""

    $settings = @('--urls', "http://localhost:$Port", '--LiveDemo:Enabled=true')
    if ($AllowedOrigin) { $settings += "--LiveDemo:AllowedOrigin=$AllowedOrigin" }
    if ($Controlled) { $settings += '--LiveDemo:Control=true' } # commands on stdin, status lines on stdout
    dotnet run --project $project -c Release --no-build --no-launch-profile -- @settings
} finally {
    $done = @()
    if ($tailscaleExe) {
        try { & $tailscaleExe funnel --https=443 off 2>$null | Out-Null } catch { } # "No serve config" if it never opened
        $done += 'Funnel is off'
    }
    if ($startedTailscale) {
        Get-Process tailscale-ipn -ErrorAction SilentlyContinue | Stop-Process
        $done += 'Tailscale is closed'
    }
    if ($startedOllama) {
        # The app first (it would start its server again), then the server and any model it has loaded.
        Get-Process 'ollama app' -ErrorAction SilentlyContinue | Stop-Process
        Get-Process ollama -ErrorAction SilentlyContinue | Stop-Process
        $done += 'Ollama is closed'
    }
    if ($done) { Write-Host ("Live demo stopped; " + ($done -join ', ') + '.') }
}
