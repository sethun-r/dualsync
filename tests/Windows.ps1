param([switch] $Installer)
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path -Parent $PSScriptRoot)

function Test-Dashboard([string] $Exe) {
    $p = Start-Process -FilePath (Resolve-Path $Exe) -ArgumentList '--check-ui' -PassThru
    if (-not $p.WaitForExit(55000)) { $p.Kill(); $p.WaitForExit() }
    if ($p.ExitCode -ne 0) {
        Get-Content "$env:APPDATA/DualSync/dualsync.log" -Tail 35 -ErrorAction SilentlyContinue
        throw "Dashboard startup or layout failed (exit $($p.ExitCode))"
    }
    Write-Output "Verified dashboard at $Exe"
}

if (!$Installer) {
    Test-Dashboard publish/DualSync.exe
    dotnet run --project tests/DualSync.NativeTest -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Native audio checks failed.' }
    dotnet run --no-build --project tests/DualSync.NativeTest -c Release -- --edge
    if ($LASTEXITCODE -ne 0) { throw 'Edge tab capture failed.' }
    return
}
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'Use a clean Windows runner for installation tests.' }
$folder = Join-Path $env:LOCALAPPDATA 'Programs\DualSync'
$links = @('Desktop','Programs') | ForEach-Object { Join-Path ([Environment]::GetFolderPath($_)) 'DualSync.lnk' }
if (Test-Path $folder) { throw 'Existing installation. Use a clean runner.' }
foreach ($link in $links) { if (Test-Path $link) { throw 'Existing shortcut. Use a clean runner.' } }
$expected = (Get-FileHash publish/DualSync.exe).Hash
$exe = Join-Path $folder DualSync.exe
$shell = New-Object -ComObject WScript.Shell
$options = @('/VERYSILENT','/NORESTART','/SUPPRESSMSGBOXES')
foreach ($pass in 1,2) {
    $p = Start-Process (Resolve-Path publish/DualSync-Setup-win-x64.exe) -ArgumentList $options -PassThru -Wait
    if ($p.ExitCode -ne 0 -or (Get-FileHash $exe).Hash -ne $expected) { throw "Install pass $pass failed" }
    foreach ($link in $links) {
        if (!(Test-Path $link) -or $shell.CreateShortcut($link).TargetPath -ne $exe) { throw "Bad shortcut $link" }
    }
}
Test-Dashboard $exe
$remove = Get-ChildItem $folder -Filter 'unins*.exe' | Select-Object -First 1
$p = Start-Process $remove.FullName -ArgumentList $options -PassThru -Wait
if ($p.ExitCode -ne 0 -or (Test-Path $exe)) { throw 'Removal failed' }
foreach ($link in $links) { if (Test-Path $link) { throw "Shortcut still present $link" } }
Write-Output 'Verified install, reinstall, desktop and Start links, startup and removal.'
