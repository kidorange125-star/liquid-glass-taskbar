@echo off
rem Undo: stop the glass overlay, restore the stock taskbar, remove autostart, uninstall TranslucentTB
taskkill /f /im LiquidGlassTaskbar.exe >nul 2>&1
"%LOCALAPPDATA%\LiquidGlassTaskbar\LiquidGlassTaskbar.exe" --restore
del "%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\LiquidGlassTaskbar.lnk" >nul 2>&1
taskkill /f /im TranslucentTB.exe >nul 2>&1
winget uninstall --id CharlesMilette.TranslucentTB
taskkill /f /im explorer.exe & start explorer.exe
