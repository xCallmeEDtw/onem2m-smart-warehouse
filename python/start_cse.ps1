# ============================================================
#  啟動 IN-CSE (8080) 與 MN-CSE (8081)，各開一個 PowerShell 視窗
#  用法：在 python 資料夾執行  .\start_cse.ps1
# ============================================================
$root = $PSScriptRoot
$act  = Join-Path $root ".venv\Scripts\Activate.ps1"
$env:PYTHONUTF8 = "1"   # force UTF-8 mode (avoid cp950 errors)

$inCmd = "`$env:PYTHONUTF8='1'; & '$act'; Set-Location '$root\cse_in'; acmecse --config acme.ini --base-directory '$root\cse_in' --http --remote-cse --no-mqtt --no-coap --no-ws"
Start-Process powershell -ArgumentList "-NoExit", "-Command", $inCmd

# 等 IN-CSE 先起來，MN 才註冊得上去
Start-Sleep -Seconds 4

$mnCmd = "`$env:PYTHONUTF8='1'; & '$act'; Set-Location '$root\cse_mn'; acmecse --config acme.ini --base-directory '$root\cse_mn' --http --remote-cse --no-mqtt --no-coap --no-ws"
Start-Process powershell -ArgumentList "-NoExit", "-Command", $mnCmd

Write-Host "IN-CSE -> http://127.0.0.1:8080   MN-CSE -> http://127.0.0.1:8081"
