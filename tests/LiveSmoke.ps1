param([switch]$Signed)
$ErrorActionPreference = 'Stop'
$repoPath = Split-Path $PSScriptRoot -Parent
$appDll = Join-Path $repoPath 'src\api\bin\Debug\net10.0\api.dll'
if (-not (Test-Path -LiteralPath $appDll)) { throw 'Build the solution first.' }
$signingSecret = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$receiverProcess = $null
$appProcess = $null
try {
    $receiverInfo = [Diagnostics.ProcessStartInfo]::new('node')
    $receiverInfo.ArgumentList.Add((Join-Path $repoPath 'examples\webhook-receiver.mjs'))
    $receiverInfo.UseShellExecute = $false
    $receiverInfo.CreateNoWindow = $true
    $receiverInfo.RedirectStandardOutput = $true
    $receiverInfo.RedirectStandardError = $true
    $receiverInfo.Environment['PORT'] = '5099'
    if ($Signed) { $receiverInfo.Environment['TICKER_WEBHOOK_SECRET'] = $signingSecret }
    else { $receiverInfo.Environment.Remove('TICKER_WEBHOOK_SECRET') | Out-Null }
    $receiverProcess = [Diagnostics.Process]::Start($receiverInfo)
    $firstLine = $receiverProcess.StandardOutput.ReadLineAsync()
    if (-not $firstLine.Wait(10000) -or $receiverProcess.HasExited) { throw 'Receiver could not start; check port 5099.' }

    $appInfo = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $appInfo.ArgumentList.Add($appDll)
    $appInfo.ArgumentList.Add('--urls')
    $appInfo.ArgumentList.Add('http://127.0.0.1:5138')
    # Isolate this smoke test from persistent receiver registrations and historical storage.
    $appInfo.ArgumentList.Add('--Supabase:Url=')
    $appInfo.UseShellExecute = $false
    $appInfo.CreateNoWindow = $true
    $appInfo.RedirectStandardOutput = $true
    $appInfo.RedirectStandardError = $true
    $appInfo.Environment['Live__Enabled'] = 'false'
    $appInfo.Environment['Live__Feed'] = 'iex'
    $appInfo.Environment['Live__Targets__0__Name'] = 'local-smoke'
    $appInfo.Environment['Live__Targets__0__Url'] = 'http://127.0.0.1:5099/webhooks/ticker'
    if ($Signed) { $appInfo.Environment['Live__Targets__0__Secret'] = $signingSecret }
    else { $appInfo.ArgumentList.Add('--Live:Targets:0:Secret=') }
    $appInfo.Environment['Live__Targets__0__Symbols__0'] = 'FAKEPACA'
    $appProcess = [Diagnostics.Process]::Start($appInfo)
    $appOutput = $appProcess.StandardOutput.ReadToEndAsync()
    $appErrors = $appProcess.StandardError.ReadToEndAsync()
    $line = $receiverProcess.StandardOutput.ReadLineAsync()
    if (-not $line.Wait(40000)) { throw 'No webhook arrived within 40 seconds; check Alpaca credentials and available stream connections.' }
    $event = $line.Result | ConvertFrom-Json
    if ($event.type -ne 'ticker.updated' -or $event.data[0].symbol -ne 'FAKEPACA') { throw 'Unexpected webhook data.' }
    $live = Invoke-RestMethod 'http://127.0.0.1:5138/api/v1/tickers/FAKEPACA/live'
    if (-not $live.connected -or $live.data.feed -ne 'test') { throw 'Live cache was not connected.' }
    $status = Invoke-RestMethod 'http://127.0.0.1:5138/api/v1/webhooks/status'
    if ($status.enabled -or $status.feed -ne 'iex' -or -not $status.testEnabled -or -not $status.testConnected) { throw 'Test stream is not independent of the primary feed.' }
    $deliveryMode = if ($Signed) { 'signed POST and HMAC verification' } else { 'unsigned POST with no shared secret' }
    Write-Output "PASS: independent Alpaca FAKEPACA stream -> $deliveryMode -> receiver, plus live HTTP cache. Primary feed configuration stays iex; no production bars were written."
}
finally {
    foreach ($child in @($appProcess, $receiverProcess)) {
        if ($null -ne $child) {
            if (-not $child.HasExited) { $child.Kill($true); $child.WaitForExit() }
            $child.Dispose()
        }
    }
}
