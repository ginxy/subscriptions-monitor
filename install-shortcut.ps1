$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot "bin\SubscriptionsMonitor.exe"
if (-not (Test-Path -LiteralPath $exe)) { & "$PSScriptRoot\build.ps1" }
$shell = New-Object -ComObject WScript.Shell
foreach ($name in 'Desktop','Programs') {
    $link = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath($name)) "Global Subscriptions Monitor.lnk"))
    $link.TargetPath = $exe
    $link.WorkingDirectory = $PSScriptRoot
    $link.IconLocation = "$exe,0"
    $link.Save()
}
