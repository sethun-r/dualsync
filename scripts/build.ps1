# Developer helper: build everything and run the self-test. Needs the .NET 8 SDK.
$ErrorActionPreference = "Stop"
Set-Location (Join-Path $PSScriptRoot "..")
dotnet build DualSync.sln -c Release
dotnet run --project tests/DualSync.SelfTest -c Release
