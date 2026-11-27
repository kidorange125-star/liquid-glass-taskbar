# Installs (or updates) Liquid Glass Taskbar to a stable folder and makes it start at login.
# Run after building:  dotnet build -c Release ; .\install.ps1
$ErrorActionPreference = 'Stop'
$src  = Join-Path $PSScriptRoot 'bin\Release\net10.0-windows'
$dest = Join-Path $env:LOCALAPPDATA 'LiquidGlassTaskbar'
$exe  = Join-Path $dest 'LiquidGlassTaskbar.exe'

Get-Process LiquidGlassTaskbar -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item (Join-Path $src '*') $dest -Recurse -Force

# Startup-folder shortcut -> the installed copy (not the build folder)
$lnkPath = Join-Path ([Environment]::GetFolderPath('Startup')) 'LiquidGlassTaskbar.lnk'
$lnk = (New-Object -ComObject WScript.Shell).CreateShortcut($lnkPath)
$lnk.TargetPath = $exe; $lnk.WorkingDirectory = $dest; $lnk.Description = 'Liquid glass taskbar, dock zoom, rounded corners, Ctrl+Space search'
$lnk.Save()

# make sure Windows hasn't marked the startup entry as disabled
$approved = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder'
if (Test-Path $approved) { Remove-ItemProperty $approved -Name 'LiquidGlassTaskbar.lnk' -ErrorAction SilentlyContinue }

Start-Process $exe
Write-Host "Installed to $dest and set to start at login."
