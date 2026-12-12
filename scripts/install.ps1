# DualSync installer. Builds the app on this PC and installs it for the current user (no administrator rights needed,
# except for the optional firewall rule). Run it by double-clicking Install-DualSync.bat in the folder above.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Split-Path -Parent $PSScriptRoot
$installDir = Join-Path $env:LOCALAPPDATA 'Programs\DualSync'
$sdkDir = Join-Path $env:LOCALAPPDATA 'DualSync\dotnet-sdk'
$buildDir = Join-Path $env:TEMP 'DualSync-build'

function Step($text) { Write-Host ""; Write-Host "== $text" -ForegroundColor Cyan }

try {
    Write-Host ""
    Write-Host "  DualSync installer" -ForegroundColor White
    Write-Host "  ------------------"
    if (-not [Environment]::Is64BitOperatingSystem) { throw "DualSync needs 64-bit Windows 10 or 11." }
    if (-not (Test-Path (Join-Path $root 'src\DualSync.Gui\DualSync.Gui.csproj'))) { throw "Source files not found next to this script. Extract the whole ZIP first." }

    Step "1/5  Looking for the .NET 8 SDK (needed once, to build the app)"
    $dotnet = $null
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) {
        $found = @(& $cmd.Source --list-sdks 2>$null | Where-Object { $_ -match '^8\.' })
        if ($found.Count -gt 0) { $dotnet = $cmd.Source }
    }
    if (-not $dotnet) {
        $local = Join-Path $sdkDir 'dotnet.exe'
        if (Test-Path $local) {
            $found = @(& $local --list-sdks 2>$null | Where-Object { $_ -match '^8\.' })
            if ($found.Count -gt 0) { $dotnet = $local }
        }
    }
    if (-not $dotnet) {
        Write-Host "Not found. Downloading it from Microsoft (about 200 MB, one time only)..."
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        $installer = Join-Path $env:TEMP 'dotnet-install.ps1'
        Invoke-WebRequest -UseBasicParsing -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installer
        & powershell -NoProfile -ExecutionPolicy Bypass -File $installer -Channel 8.0 -InstallDir $sdkDir -NoPath
        if ($LASTEXITCODE -ne 0) { throw "Downloading the .NET SDK failed. Check your internet connection and run the installer again." }
        $dotnet = Join-Path $sdkDir 'dotnet.exe'
    }
    Write-Host "Using $dotnet"
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    $env:DOTNET_ROOT = Split-Path -Parent $dotnet

    Step "2/5  Building DualSync (the first build takes a few minutes and needs internet)"
    if (Test-Path $buildDir) { Remove-Item $buildDir -Recurse -Force }
    & $dotnet publish (Join-Path $root 'src\DualSync.Gui\DualSync.Gui.csproj') -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None -p:DebugSymbols=false -o $buildDir
    if ($LASTEXITCODE -ne 0) { throw "The build failed. Scroll up for the error message, and send me that text if you need help." }
    if (-not (Test-Path (Join-Path $buildDir 'DualSync.exe'))) { throw "The build finished but DualSync.exe was not produced." }

    Step "3/5  Installing to $installDir"
    Get-Process -Name DualSync -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
    New-Item -ItemType Directory -Force -Path $installDir | Out-Null
    Copy-Item (Join-Path $buildDir 'DualSync.exe') $installDir -Force
    Copy-Item (Join-Path $PSScriptRoot 'uninstall.ps1') $installDir -Force

    Step "4/5  Creating shortcuts and the Windows 'Apps' entry"
    $shell = New-Object -ComObject WScript.Shell
    $targets = @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Desktop'))
    foreach ($dir in $targets) {
        $lnk = $shell.CreateShortcut((Join-Path $dir 'DualSync.lnk'))
        $lnk.TargetPath = Join-Path $installDir 'DualSync.exe'
        $lnk.WorkingDirectory = $installDir
        $lnk.IconLocation = (Join-Path $installDir 'DualSync.exe') + ',0'
        $lnk.Description = 'Play the same audio on two laptops'
        $lnk.Save()
    }
    $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\DualSync'
    New-Item -Path $key -Force | Out-Null
    Set-ItemProperty -Path $key -Name DisplayName -Value 'DualSync'
    Set-ItemProperty -Path $key -Name DisplayVersion -Value '1.2.2-preview.1'
    Set-ItemProperty -Path $key -Name Publisher -Value 'DualSync'
    Set-ItemProperty -Path $key -Name InstallLocation -Value $installDir
    Set-ItemProperty -Path $key -Name DisplayIcon -Value (Join-Path $installDir 'DualSync.exe')
    Set-ItemProperty -Path $key -Name UninstallString -Value ('powershell -NoProfile -ExecutionPolicy Bypass -File "' + (Join-Path $installDir 'uninstall.ps1') + '"')
    Set-ItemProperty -Path $key -Name NoModify -Value 1 -Type DWord
    Set-ItemProperty -Path $key -Name NoRepair -Value 1 -Type DWord

    Step "5/5  Windows Firewall (only matters on the laptop that will be the HOST)"
    Write-Host "Windows must allow DualSync to receive connections from the other laptop."
    Write-Host "Windows may also ask this itself the first time you press Start Streaming."
    $answer = Read-Host "Add the firewall rule now? You will see one administrator prompt. [Y/n]"
    if ($answer -eq '' -or $answer -match '^[Yy]') {
        try {
            $rule = 'netsh advfirewall firewall delete rule name=DualSync-UDP-47800 >nul 2>&1 & netsh advfirewall firewall add rule name=DualSync-UDP-47800 dir=in action=allow protocol=UDP localport=47800 profile=any remoteip=localsubnet'
            Start-Process -FilePath cmd.exe -ArgumentList '/c', $rule -Verb RunAs -Wait -WindowStyle Hidden
            Write-Host "Firewall rule added."
        } catch {
            Write-Host "Skipped (administrator prompt declined). You can do it later in DualSync: Settings > Allow through Windows Firewall." -ForegroundColor Yellow
        }
    }

    Remove-Item $buildDir -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host ""
    Write-Host "DualSync is installed." -ForegroundColor Green
    Write-Host "Open it from the Start menu or the desktop shortcut. Starting it now..."
    Start-Process -FilePath (Join-Path $installDir 'DualSync.exe')
}
catch {
    Write-Host ""
    Write-Host "INSTALLATION FAILED" -ForegroundColor Red
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
}
