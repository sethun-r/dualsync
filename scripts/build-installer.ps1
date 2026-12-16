param([string] $Compiler)
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path -Parent $PSScriptRoot)
if (!$Compiler) {
    $Compiler = @(
        (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
        (Join-Path $env:ProgramFiles 'Inno Setup 7\ISCC.exe')
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 7\ISCC.exe')
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
}
if (!$Compiler) { throw 'Install Inno Setup 7 or supply -Compiler with the path to ISCC.exe.' }
$version = ([xml](Get-Content src/DualSync.Gui/DualSync.Gui.csproj -Raw)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$' -or (Get-Item publish/DualSync.exe).VersionInfo.ProductVersion -ne $version) {
    throw 'Publish the current Windows x64 build to publish/ first.'
}
& $Compiler "/DAppVersion=$version" 'installer\DualSync.iss'
if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
