$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
Push-Location $PSScriptRoot
try {
    foreach ($target in @(@('src\QuotaCapture','bin\capture'), @('src\Monitor','bin'))) {
        dotnet publish $target[0] -o $target[1] -c Release -p:NuGetAudit=false
        if ($LASTEXITCODE -ne 0) { throw "Publish failed. Exit the monitor before rebuilding." }
    }
    Copy-Item -LiteralPath .\LICENSE -Destination .\bin\LICENSE
} finally { Pop-Location }
