# Developer helper: produce a portable DualSync.exe in .\dist (no installer, no shortcuts). Needs the .NET 8 SDK.
$ErrorActionPreference = "Stop"
Set-Location (Join-Path $PSScriptRoot "..")
dotnet publish src/DualSync.Gui -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None -p:DebugSymbols=false -o dist
Write-Host "Done: dist\DualSync.exe"
