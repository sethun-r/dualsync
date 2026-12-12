# Removes DualSync from this PC. Started from Windows Settings > Apps, or by Uninstall-DualSync.bat in the install folder.
$ErrorActionPreference = 'Continue'
$installDir = Join-Path $env:LOCALAPPDATA 'Programs\DualSync'

Write-Host ""
Write-Host "  Uninstalling DualSync" -ForegroundColor White
Get-Process -Name DualSync -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

foreach ($dir in @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Desktop'))) {
    Remove-Item (Join-Path $dir 'DualSync.lnk') -Force -ErrorAction SilentlyContinue
}
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\DualSync' -Recurse -Force -ErrorAction SilentlyContinue
Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name DualSync -ErrorAction SilentlyContinue

$answer = Read-Host "Also remove the Windows Firewall rule? (administrator prompt) [y/N]"
if ($answer -match '^[Yy]') {
    try {
        Start-Process -FilePath cmd.exe -ArgumentList '/c', 'netsh advfirewall firewall delete rule name=DualSync-UDP-47800' -Verb RunAs -Wait -WindowStyle Hidden
    } catch { Write-Host "Firewall rule left in place." }
}
$answer = Read-Host "Also delete your DualSync settings and logs? [y/N]"
if ($answer -match '^[Yy]') {
    Remove-Item (Join-Path $env:APPDATA 'DualSync') -Recurse -Force -ErrorAction SilentlyContinue
}

# This script lives inside the folder it deletes, so remove the folder from a separate process a moment after we exit.
Start-Process -FilePath cmd.exe -ArgumentList '/c', ('ping -n 3 127.0.0.1 >nul & rmdir /s /q "' + $installDir + '"') -WindowStyle Hidden
Write-Host "DualSync has been removed."
Start-Sleep -Seconds 2
