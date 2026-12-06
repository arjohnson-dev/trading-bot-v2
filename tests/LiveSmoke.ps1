param([string]$BaseUrl = '')
$ErrorActionPreference = 'Stop'
$appProcess = $null
$client = [Net.Http.HttpClient]::new()
$response = $null
$reader = $null
$timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(40))
try {
    if ([string]::IsNullOrWhiteSpace($BaseUrl)) {
        $repoPath = Split-Path $PSScriptRoot -Parent
        $appDll = Join-Path $repoPath 'src/api/bin/Debug/net10.0/api.dll'
        if (-not (Test-Path -LiteralPath $appDll)) { throw 'Build the solution first.' }
        $BaseUrl = 'http://127.0.0.1:5138'
        $info = [Diagnostics.ProcessStartInfo]::new('dotnet')
        $info.ArgumentList.Add($appDll)
        $info.ArgumentList.Add('--urls')
        $info.ArgumentList.Add($BaseUrl)
        $info.ArgumentList.Add('--Live:Enabled=false')
        $info.ArgumentList.Add('--Supabase:Url=')
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        $appProcess = [Diagnostics.Process]::Start($info)
        $appOutput = $appProcess.StandardOutput.ReadToEndAsync()
        $appErrors = $appProcess.StandardError.ReadToEndAsync()
        $healthy = $false
        for ($attempt = 0; $attempt -lt 30; $attempt++) {
            if ($appProcess.HasExited) { throw 'Service exited before becoming healthy.' }
            try { $null = Invoke-RestMethod "$BaseUrl/health" -TimeoutSec 1; $healthy = $true; break }
            catch { Start-Sleep -Milliseconds 200 }
        }
        if (-not $healthy) { throw 'Service did not start; check port 5138.' }
    }
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, ($BaseUrl.TrimEnd('/') + '/api/v1/tickers/test/stream'))
    $request.Headers.Add('Origin', 'https://frontend-only.example')
    try {
        $response = $client.SendAsync($request, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $timeout.Token).GetAwaiter().GetResult()
    } finally { $request.Dispose() }
    if (-not $response.IsSuccessStatusCode -or $response.Content.Headers.ContentType.MediaType -ne 'text/event-stream') { throw 'Public event stream is unavailable; deploy the current application first.' }
    if (($response.Headers.GetValues('Access-Control-Allow-Origin') | Select-Object -First 1) -ne '*') { throw 'Event stream is not public across browser origins.' }
    $reader = [IO.StreamReader]::new($response.Content.ReadAsStream())
    $eventType = ''
    $trade = $null
    while ($null -eq $trade) {
        $line = $reader.ReadLineAsync($timeout.Token).GetAwaiter().GetResult()
        if ($null -eq $line) { throw 'Event stream ended before a price arrived.' }
        if ($line.StartsWith('event:')) { $eventType = $line.Substring(6).Trim() }
        if ($line.StartsWith('data:') -and $eventType -eq 'ticker.updated') {
            $trade = ($line.Substring(5).Trim() | ConvertFrom-Json).data[0]
        }
    }
    if ($trade.symbol -ne 'FAKEPACA' -or $trade.feed -ne 'test') { throw 'Unexpected test data.' }
    Write-Output 'PASS: public observer received a FAKEPACA event through SSE without registration, keys, or a backend receiver.'
} finally {
    if ($null -ne $reader) { $reader.Dispose() }
    if ($null -ne $response) { $response.Dispose() }
    $timeout.Dispose()
    $client.Dispose()
    if ($null -ne $appProcess) {
        if (-not $appProcess.HasExited) { $appProcess.Kill($true); $appProcess.WaitForExit() }
        $appProcess.Dispose()
    }
}
