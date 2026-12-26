$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
Push-Location $PSScriptRoot
try {
    dotnet run --project .\tests -c Release -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { throw 'Dashboard checks failed' }
    dotnet build .\src\QuotaCapture -c Release -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { throw 'Helper build failed' }
    $folder = '.\src\QuotaCapture\bin\Release\net8.0'
    $exe = Join-Path $folder 'QuotaCapture.exe'
    $path = Join-Path $folder 'test-data\antigravity.json'
    $fixture = '{"product":"antigravity","email":"PRIVATE","cwd":"PRIVATE","quota":{"gemini-weekly":{"remaining_fraction":0.75,"reset_time":"2027-01-01T00:00:00Z"},"custom":{"remaining_amount":0},"missing":{},"disabled":{"disabled":true},"bad@name":{"remaining_fraction":0.5}}}'
    $out = $fixture | & $exe --fixture 2>&1
    if ($out -or $LASTEXITCODE -ne 0) { throw 'Helper emitted output or failed' }
    $snapshot = Get-Content -Raw -LiteralPath $path
    $b = ($snapshot | ConvertFrom-Json).Buckets
    if ($snapshot -match 'PRIVATE|bad@name' -or $b.'gemini-weekly'.Fraction -ne 0.75 -or
        $b.'gemini-weekly'.Reset -ne 1798761600 -or $b.custom.Remaining -ne 0 -or
        $null -ne $b.missing.Fraction -or -not $b.disabled.Disabled) { throw 'Wrong quota fields' }
    Write-Output 'PASS  silent capture, allowlist, missing and zero balances'
    foreach ($inputLine in @($fixture,'bad json','{}','{"product":"other","quota":{"x":{"remaining_fraction":1}}}')) {
        $out = $inputLine | & $exe --fixture 2>&1
        if ($out -or $LASTEXITCODE -ne 0 -or $snapshot -ne (Get-Content -Raw -LiteralPath $path)) {
            throw 'Duplicate or invalid input changed the reading'
        }
    }
    Write-Output 'PASS  duplicate or invalid input cannot advance freshness'
} finally { Pop-Location }
