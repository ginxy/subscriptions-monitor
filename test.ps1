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

    $sessionsPath = Join-Path $folder 'test-data\antigravity-sessions.json'
    if (Test-Path -LiteralPath $sessionsPath) { Remove-Item -LiteralPath $sessionsPath -Force }
    $ctxFixture = '{"product":"antigravity","conversation_id":"conv-secret-123","conversation_title":"SECRET_TITLE","email":"PRIVATE","transcript_path":"/secret/transcript.jsonl","workspace":{"project_dir":"/home/secretuser/my-repo"},"model":{"id":"gemini-4-carbon-high","display_name":"Gemini Carbon (High)"},"context_window":{"used_percentage":64.5,"context_window_size":524288,"current_usage":{"input_tokens":120000,"cache_read_input_tokens":217000,"output_tokens":1165}},"agent_state":"working","terminal_width":110}'
    $out = $ctxFixture | & $exe --fixture 2>&1
    if ($out -or $LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $sessionsPath)) { throw 'Session context capture failed' }
    $sessRaw = Get-Content -Raw -LiteralPath $sessionsPath
    if ($sessRaw -match 'SECRET_TITLE|PRIVATE|secretuser|transcript|conv-secret-123') { throw 'Private session metadata leaked' }
    $sessMap = ($sessRaw | ConvertFrom-Json).Sessions
    $keys = @($sessMap.PSObject.Properties.Name)
    if ($keys.Count -ne 1 -or $keys[0] -notmatch '^[0-9a-f]{16}$') { throw 'Expected single hashed session key' }
    $entry = $sessMap.($keys[0])
    if ($entry.Folder -ne 'my-repo' -or $entry.Model -ne 'Gemini Carbon (High)' -or $entry.UsedPercent -ne 64.5 -or
        $entry.UsedTokens -ne 338165 -or $entry.WindowTokens -ne 524288 -or $entry.State -ne 'working' -or
        $entry.Pid -le 0) { throw 'Wrong session context fields' }
    Write-Output 'PASS  session context capture sanitizes paths and hashes conversation ID'

    $redraw = $ctxFixture.Replace('"terminal_width":110', '"terminal_width":132')
    $out = $redraw | & $exe --fixture 2>&1
    if ($out -or $LASTEXITCODE -ne 0 -or $sessRaw -ne (Get-Content -Raw -LiteralPath $sessionsPath)) {
        throw 'Duplicate or resize redraw changed session timestamp'
    }
    Write-Output 'PASS  status-line resize/redraw does not advance session freshness'

    $compacted = '{"product":"antigravity","conversation_id":"conv-secret-123","workspace":{"project_dir":"/home/secretuser/my-repo"},"model":{"id":"gemini-helium-high","display_name":"Gemini Helium (High)"},"context_window":{"used_percentage":12.1,"context_window_size":524288,"current_usage":{"input_tokens":18000,"cache_read_input_tokens":44000,"output_tokens":1400}},"agent_state":"idle"}'
    $out = $compacted | & $exe --fixture 2>&1
    if ($out -or $LASTEXITCODE -ne 0) { throw 'Compacted session update failed' }
    $sessMap2 = ((Get-Content -Raw -LiteralPath $sessionsPath) | ConvertFrom-Json).Sessions
    $keys2 = @($sessMap2.PSObject.Properties.Name)
    if ($keys2.Count -ne 1 -or $keys2[0] -ne $keys[0]) { throw 'Orchestrator/compact update duplicated session' }
    $entry2 = $sessMap2.($keys2[0])
    if ($entry2.Model -ne 'Gemini Helium (High)' -or $entry2.UsedPercent -ne 12.1 -or $entry2.UsedTokens -ne 63400 -or $entry2.State -ne 'idle') {
        throw 'Compacted session values did not update in place'
    }
    Write-Output 'PASS  compact and Orchestrator handoff update the same session in place'
    $old = [DateTimeOffset]::UtcNow.AddDays(-8).ToUnixTimeSeconds()
    $many = @{}
    $entry2.Observed = $old
    foreach ($n in 1..400) { $many[$n.ToString('x16')] = $entry2 }
    $json = @{ Sessions = $many } | ConvertTo-Json -Depth 6 -Compress
    [IO.File]::WriteAllText((Resolve-Path $sessionsPath).Path, $json)
    $ctxFixture | & $exe --fixture
    $saved = (Get-Content -Raw -LiteralPath $sessionsPath | ConvertFrom-Json).Sessions
    if (@($saved.PSObject.Properties).Count -ne 401 -or $saved.'0000000000000001'.Observed -ne $old) {
        throw 'Helper discarded old or numerous contexts'
    }
    Write-Output 'PASS  helper retains old sessions and snapshots larger than 64 KiB'
} finally { Pop-Location }
