# ============================================================
#  Start all Python-side services, each in its own window:
#    1. IN-CSE  (8080)   2. MN-CSE (8081)
#    3. virtual devices (9000)   4. planner service (8000)
#  Usage (in the python folder):  .\start_all.ps1
#  Ollama must already be running (tray icon).
# ============================================================
$root = $PSScriptRoot
$act  = Join-Path $root ".venv\Scripts\Activate.ps1"

# --- Make the bundled .venv usable on another PC ---
# pyvenv.cfg stores the absolute path of the Python that created the venv.
# Point it to this PC's Python 3.11 so the copied .venv works without reinstalling.
$cfg = Join-Path $root ".venv\pyvenv.cfg"
$pyHome = $null
try { $pyHome = (& py -3.11 -c "import sys,os;print(os.path.dirname(sys.executable))" 2>$null) } catch {}
if (-not $pyHome) {
    try { $pyHome = (& python -c "import sys,os;print(os.path.dirname(sys.executable)) if sys.version_info[:2]==(3,11) else None" 2>$null) } catch {}
}
if (-not $pyHome -or $pyHome -eq "None") {
    Write-Host "Python 3.11 not found. Please install Python 3.11 first." -ForegroundColor Red
    exit 1
}
$lines = Get-Content $cfg | ForEach-Object { if ($_ -like "home = *") { "home = $pyHome" } else { $_ } }
[IO.File]::WriteAllLines($cfg, $lines, (New-Object Text.UTF8Encoding $false))
Write-Host "Using Python 3.11 at $pyHome"
$pre  = "`$env:PYTHONUTF8='1'; & '$act'; Set-Location '$root';"
$acme = "--http --remote-cse --no-mqtt --no-coap --no-ws"

function Start-Win($title, $cmd) {
    Start-Process powershell -ArgumentList "-NoExit", "-Command", "`$host.UI.RawUI.WindowTitle='$title'; $pre $cmd"
}

Start-Win "IN-CSE 8080" "Set-Location '$root\cse_in'; python -m acmecse --config acme.ini --base-directory . $acme"
Start-Sleep -Seconds 4
Start-Win "MN-CSE 8081" "Set-Location '$root\cse_mn'; python -m acmecse --config acme.ini --base-directory . $acme"
Write-Host "waiting for MN-CSE to register to IN-CSE ..."
Start-Sleep -Seconds 12
Start-Win "Devices 9000" "python devices\run_devices.py"
Start-Win "Planner 8000" "python planner\app.py"

Write-Host "All started:"
Write-Host "  IN-CSE  http://127.0.0.1:8080"
Write-Host "  MN-CSE  http://127.0.0.1:8081"
Write-Host "  Devices http://127.0.0.1:9000/world"
Write-Host "  Planner http://127.0.0.1:8000/health"
