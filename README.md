<div align="center">

<h1><img src=".github/images/banner.png" width="820" alt="AI-Usage: your AI coding quotas, live in one small window"></h1>

Claude, Codex, Cursor, Gemini and Copilot side by side, with a countdown to every reset,<br>
so the next "usage limit reached" never catches you mid-flow.

[![Release](https://img.shields.io/github/v/release/wbgcoding/AI-Usage?label=release&color=2EA043)](../../releases/latest)
![Windows 11](https://img.shields.io/badge/Windows-11-0078D4?logo=windows&logoColor=white)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![x64 | ARM64](https://img.shields.io/badge/arch-x64%20%7C%20ARM64-555555)
[![License: MIT](https://img.shields.io/badge/license-MIT-2EA043)](LICENSE)

<img src=".github/images/home-claude-full.png" width="420" alt="AI-Usage showing Claude in the full layout, dark theme">

</div>

AI-Usage sits in a corner of your screen (or just in the tray), reads the numbers straight from each
provider's own pages and the tools you already use, and shows them as bars, countdowns and history
charts. No accounts to create, no API keys to paste.

## Get started

1. Download the installer or a portable exe from the [latest release](../../releases/latest).
2. Run it. Agents installed on this PC show up on their own.
3. For the rest, open **Settings > Providers** and sign in through the built-in browser.

| File | What it is |
|---|---|
| `Setup-AI-Usage-<version>.exe` | Installer for x64 and ARM64, for everyone or just for you, with optional autostart and desktop shortcut |
| `AI-Usage.exe`, `AI-Usage-arm64.exe` | Portable for x64 or ARM64, no installation |
| `SHA256SUMS.txt`, `*.exe.sig` | Checksums, and the signatures the in-app update checks |

**Portable data folder:** create a folder named `data` next to the portable exe and that copy keeps its settings and history there, so the whole folder can move to another PC. The sign-in profiles of the built-in browser stay on the PC, outside that folder. An installed copy ignores it.

**Requirements:** Windows 11 (22H2 or later), x64 or ARM64, and the .NET 10 Desktop Runtime (the
installer sets it up; the portable exe shows a download link). Browser sign-in uses the WebView2
runtime, which the app offers to install when missing. Copilot needs `gh` signed in.

**Updates:** a notice bar offers each new release; the installer updates the installed copy, the
portable copy swaps its own exe. While the daily update check is on, a signed update installs on its
own right after you unlock the screen. The check is under **Settings > System**. Changes per version:
[changelog](CHANGELOG.md).

Uninstalling asks whether to remove your data too (settings, history and saved sign-ins); answer no
and it stays.

## Supported agents

| Agent | What you see | Where the numbers come from |
| --- | --- | --- |
| **Claude** (Claude Code) | 5-hour and weekly limits, every extra window, token statistics, the Claude Console credit balance | A signed-in browser session (claude.ai), afterwards direct reads with that session, the Console credit included; token statistics from Claude Code's local session logs |
| **OpenAI Codex** | 5-hour and weekly limits, token statistics | Codex's local session files, and a signed-in browser session (chatgpt.com), afterwards direct reads with that session |
| **Cursor** | Monthly plan usage, split into Cursor's own models and API models | A signed-in browser session |
| **Google Gemini** (Antigravity) | Quota windows with their reset times, token statistics | A signed-in browser session; token statistics from the local Antigravity conversation files |
| **GitHub Copilot** | Monthly premium requests | The GitHub CLI (`gh`) you are already signed in with |

More than one account per agent? Add it, and it gets its own tile, named after its plan, and its own
history.

<div align="center">
<img src=".github/images/home-overview.png" width="820" alt="AI-Usage with the usage per day tile above the Claude and Codex tiles; beside it every supported agent in the small layout, and the Claude tile in the light theme">
</div>

## Private by design

- **Usage numbers only.** AI-Usage calls each agent's usage pages and endpoints, never a model, so
  reading your quota spends none of it. A test checks every endpoint the app can call.
- **Leaves your tools alone.** It never writes to an agent's files and never copies or stores your
  CLI sign-ins. Browser sign-ins live in AI-Usage's own profile per agent; signing out only
  disconnects AI-Usage.
- **Stays on your machine.** Settings, history and index live in `%APPDATA%\AI-Usage\`, browser
  profiles in `%LOCALAPPDATA%\AI-Usage\webview\`. No telemetry. Beyond the usage pages it only
  checks for updates and, while the cost estimate is on, downloads a public price list and the ECB exchange rates
  once a day.

## Features

- Every usage window as a bar with percentage, countdown (in seconds for the last five minutes),
  tokens and a "full in about 3h" forecast; colored by level, with a warning sign, never colour alone
- History chart per tile with a dotted previous-week line, kept locally for up to ten years
- Tray icon with the busiest quota or the one you pick; its hover popup lists the agents in tile
  order, and each account can be left out of it
- Notifications at three default thresholds (5-hour, week, other windows) or your own per
  agent and window, before a window fills, at the limit and when it is free again; quiet hours, Do
  Not Disturb, and **Pause notifications** for an hour or until tomorrow in the tray menu; a
  **Preset** (Only the essentials, Normal, Everything) sets all notification switches at once
- Optional alerts when an agent has waited two minutes for your reply, and when an hour's token use
  is far above your usual for that time of day
- A waiting mark on Claude, Codex and Gemini when the agent waits for your reply; the tray icon
  shows a dot when a sign-in is needed or an agent waits
- With several Claude accounts, an **Active** marker on the one Claude Code uses on this PC
- Values dim once they are an hour old; errors keep the last numbers and link to the status page
- Tile menu: token usage of that agent, its status page, its own density; a double-click opens its
  usage page
- Tiles stacked or side by side (wrapping onto new lines); the window sizes itself; folded to its
  title bar it still shows the top value
- Window level Normal, Always on top or Overlay (click-through); hides during full-screen apps
- Widget size 90 to 150 % (also Ctrl + mouse wheel); themes System (with Mica), Nebula, Terminal, Dark, Light, high contrast
- Per account: **Don't read this provider**, its own refresh interval, **Use local sources only**
  (Codex)
- Every preference also in `settings.ini` (**Settings > System > Open settings.ini**); edits apply
  within two seconds
- One backup file for settings, history and token index; a **shared folder** keeps the token history
  of all your PCs in sync
- **Trim data** in Settings > Data deletes stored token history by range, provider, project, model
  or PC, with a backup first, an optional rule that keeps new data of that selection out, and an undo
  for the last deletion
- Light on your PC: reads less often while the widget is not visible (tray, minimized, covered,
  screen locked) and on battery, and catches up the moment you look again; after the first read,
  Claude and Codex are read without a browser; hidden browsers start lean and close after 15 idle
  minutes
- **Help and FAQ** built into Settings > About, readable offline; **Contacted today** there lists
  every address the app talked to since midnight
- 12 languages: English, German, Spanish, French, Italian, Dutch, Polish, Portuguese (Brazil),
  Romanian, Turkish, Japanese and Simplified Chinese

## Token usage window

Quotas tell you how much is left; the token usage window shows where it went. It reads the local
session logs of Claude Code, Codex and the Antigravity CLI into its own index and shows any period:
activity grid, key figures, breakdowns by day, week, model, project or effort, shares, weekday and
hour patterns, a plan forecast against list prices, limit hits and an optional API cost estimate.
Filter by agent, model, project or PC, rename or merge projects, arrange or hide the sections, and
**Export** totals, time series, sessions, single records or the quota history as CSV or JSON. The
cost estimate can show dollar, euro, pound, yen, yuan, zloty, lira, real or leu.
Cursor and Copilot keep no token counts on your PC, so the
window says so instead of guessing.

<div align="center">
<img src=".github/images/token-usage.png" width="820" alt="The whole token usage window: activity grid, selected day, figures, breakdown, share rings, plan forecast, limits and top projects, dark theme">
</div>

## Keyboard shortcuts

| Where | Keys | What it does |
| --- | --- | --- |
| Widget | F5 | Refresh now |
| Widget | Ctrl+, | Settings |
| Widget | Ctrl+T | Token usage window |
| Widget | Ctrl+L | Providers and layout |
| Widget | Alt+Space | Window menu |
| Anywhere | Ctrl+Alt+U | Show or hide the widget (off until you turn it on in the settings; keys changeable) |
| Anywhere | Ctrl+Alt+Left, Ctrl+Alt+Right, Ctrl+Alt+Up, Ctrl+Alt+Down | Snap the widget to a half of the screen |
| Token usage window | Esc | Close (first cancels a running drag) |
| Token usage window | Alt+Up, Alt+Down | Move the focused section |
| Token usage window | Arrow keys, Home, End | Move through the bars and days of a chart |

## Use it in your terminal

While AI-Usage runs, it keeps `status.json` in its data folder (`%APPDATA%\AI-Usage\` by default)
up to date: per provider its status and every window with `usedPercent`, `resetsAt` and `tokens`,
never an e-mail address. `AI-Usage.exe --status` prints one line per provider and exits
(`--status --json` prints the file; exit code 1 without one). As a Claude Code status line:

```json
{ "statusLine": { "type": "command", "command": "C:/path/to/AI-Usage.exe --status" } }
```

**Settings > System > Copy code** puts this entry with the real path on the clipboard. The same
section picks which providers and parts the line shows, with a live preview.

```text
Claude (Work) 42% 5h (2h 14m) · 63% week (3d 4h)
Codex 7% 5h (45m)
```

## Build from source

Requires the .NET 10 SDK and, for the installer, Inno Setup 6. `build.bat` compiles, runs the
tests, publishes x64 and ARM64 single-file executables, builds the installer and writes everything
plus `SHA256SUMS.txt` to `dist\`. With a signing key (`.signing\ai-usage-update.pem` or
`AIUSAGE_SIGNING_KEY`) it signs each exe; the in-app update refuses unsigned builds. The build never
starts the app; `build.bat --force` rebuilds, `AIUSAGE_NOPAUSE=1` never waits.

Contributing: [CONTRIBUTING.md](CONTRIBUTING.md). Security issues: [SECURITY.md](SECURITY.md).

## FAQ

**Another tool shows far more tokens than AI-Usage. Which one is right?**
Claude Code often writes the same response to its log several times. AI-Usage counts each response
once; tools that add up every line count the repeats too.

**An agent shows no numbers.**
Sign in under **Settings > Providers**. Copilot needs `gh auth login`.

**A tile says an agent is not answering or having problems.**
AI-Usage keeps the last numbers, dimmed, and retries on its own. If it lasts, pick **Check Claude
status** (or your agent's name) under the reason.

**Numbers update less often on battery.**
With **Save energy on battery** on, AI-Usage fetches half as often on battery and reads only local
sources in energy saver, with no price list or update downloads either. Switch it off under
**Settings > Refresh**.

**My token history starts later than I expected.**
Only session logs that still exist can be read. Claude Code deletes them after 30 days by default;
raise `cleanupPeriodDays` in its settings. Whatever AI-Usage has read once stays in its index.

**Windows warns before the first start.**
The downloads carry no paid code-signing certificate, so SmartScreen may show "Windows protected your
PC". Compare the file with `SHA256SUMS.txt`, then pick **More info > Run anyway**. Updates inside the
app install only with a valid signature.

**Coming from 1.1.0?**
Downloads no longer carry their own .NET. The installed copy fetches the runtime during the update;
a portable copy without it shows a download link
(https://dotnet.microsoft.com/download/dotnet/10.0). Check with `dotnet --list-runtimes`.

## License

[MIT](LICENSE). Third-party components:
[CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) (MIT),
[Microsoft.Data.Sqlite](https://github.com/dotnet/efcore) (MIT),
[SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw) (Apache 2.0),
Microsoft Edge WebView2 (Microsoft's own redistributable licence).

Claude, Codex, Cursor, Gemini, Antigravity and GitHub Copilot are trademarks of their respective
owners. AI-Usage is an independent project and not affiliated with any of them.

<p align="right">© 2026 BGCoding · Made with Claude</p>
