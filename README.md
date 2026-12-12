# Liquid Glass Taskbar

A Windows 11 desktop mod that brings an iOS/macOS "Liquid Glass" feel to Windows:

- **Glass taskbar** – a fully transparent taskbar (the wallpaper runs to the bottom of the screen) with a real
  refracting glass rim: lens bending at the edge, a hint of colour dispersion and a specular highlight.
- **Dock magnification** – hovered taskbar icons grow up to 2.2× and push their neighbours apart, macOS-dock style.
- **Rounded maximized windows** – smooth anti-aliased corners on maximized/fullscreen windows that show the real wallpaper.
- **Alt+Space search** – a liquid-glass Spotlight-style bar that morphs as results change: apps, open windows,
  files (Windows Search index), browser bookmarks, a calculator and web search. The backdrop is live, so the glass
  reacts to whatever moves behind it.
- **Ask Claude** – type a question and an "Ask Claude" pill appears; press Enter and the bar shrinks into a thinking
  orb, then opens into an answer overlay (iOS 27 Siri flow). Claude sees a screenshot of your screen, can search the
  web, streams its reply with source chips, and you can ask follow-ups.

Everything is drawn by a small native C# app with no NuGet dependencies.

## Requirements

- Windows 11, .NET 10 SDK
- [TranslucentTB](https://github.com/TranslucentTB/TranslucentTB) (`winget install CharlesMilette.TranslucentTB`),
  set to **Clear**: it clears the taskbar background, and this app draws the glass on top
- For **Ask Claude**: the Anthropic CLI [`ant`](https://platform.claude.com/docs), signed in (`ant auth login`)
- Optional: web links open in Opera Neon if it is installed, otherwise in your default browser
- Tip: hide the stock search box (Settings > Personalization > Taskbar > Search > Hide)

## Build and install

```powershell
dotnet build -c Release
.\install.ps1      # copies to %LOCALAPPDATA%\LiquidGlassTaskbar and starts it at login
```

Each part can be switched off in `%LOCALAPPDATA%\LiquidGlassTaskbar\features.ini` (restart the app after editing):

```ini
glass=off     # refracting glass rim on the taskbar (the taskbar stays plainly transparent via TranslucentTB)
dock=off      # dock-style icon magnification
corners=off   # rounded corners on maximized windows
```

The overlays also hide automatically whenever a fullscreen app (game, video, F11 browser) is in front.

To switch everything off for the rest of the day, run
`%LOCALAPPDATA%\LiquidGlassTaskbar\LiquidGlassTaskbar.exe --pause-today`: it stops the app and TranslucentTB, stays off
if you reboot, and turns itself back on at midnight (or at your next login).

`undo.cmd` stops the app, restores the stock taskbar, removes autostart and uninstalls TranslucentTB.

## Keys

| Key | Action |
|---|---|
| Alt+Space | Open/close the search bar |
| ↑ / ↓, Tab | Move through results (scroll an answer in Ask mode) |
| Enter | Open the result, ask Claude, or send a follow-up |
| ← → Home End, Ctrl+←/→, Shift+… | Caret movement and selection |
| Ctrl+A / C / X / V, Ctrl+Backspace | Edit the query (Ctrl+C copies an answer) |
| Backspace on an empty follow-up | Leave the conversation |
| Esc / click away | Close (an Ask conversation is kept for 15 minutes) |

## Privacy

Ask Claude sends a screenshot of your main screen and your question to Anthropic's API through your own `ant`
account. The search bar and overlays exclude themselves from screen capture. Nothing else leaves your machine.

## Debug hooks

`--dump`, `--spot-test <query> <png>`, `--ask-test <question> <png> [mid.png|-] [follow-up]`, `--field-test <dir>`;
set `LGT_FPS=<file>` to log frame timings.

## License

[MIT-0](LICENSE)
