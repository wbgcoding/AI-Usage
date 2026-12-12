# Changelog

All notable changes to this project are documented here.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.6.0] - unreleased

### Added
- Settings > System picks what the copied status line shows: which providers, which parts (5h, week, other windows, reset time, account) and whether everything fits on one line. A preview below the choices shows the line with the latest numbers before you copy it.
- Settings > Display > Freshness has "Custom values" again, with its own pickers for local files and online sources.
- Settings > Updates has "When AI-Usage is not visible": while the widget is in the tray, minimized, folded to its title bar, hidden behind other windows, or the screen is locked or off, sources are read at most every 5, 10 (default), 15 or 30 minutes, or at the normal pace; as soon as it is visible again, everything that is due is read at once. This replaces the fixed 5 minutes for a hidden window, which a number in the tray icon used to cancel.
- The tray icon shows a small dot when a provider needs a sign-in or an agent is waiting for you, and the tooltip names which.
- With several Claude accounts, the tile of the account Claude Code is signed in with on this PC shows a small "Active" marker next to its name.
- Settings > Notifications starts with a "Preset" row: "Only the essentials", "Normal" or "Everything" sets all the notification switches below at once; changing a single switch afterwards shows "Custom".
- Settings > Notifications has "Warn about unusually high usage on": per provider with recorded token history (Claude, Codex, Gemini), off by default, one notification per hour when the tokens used in that hour are at least three times the usual for that hour of the day (last 14 days) and clearly high in absolute terms. It needs 14 days of history.
- Settings > Notifications has "Notify when an agent waits for me, on": per provider (Claude, Codex, Gemini), off by default, one notification once an agent has been waiting for your answer for 2 minutes. It works with the waiting mark switched off.
- Settings > System has a new button, "Copy code", beside its hint: it puts the ready entry for the `settings.json` of Claude Code on the clipboard, with this program's real path.
- The statistics window exports through one "Export" button: a small dialog picks CSV or JSON (the same rows; JSON has the numbers as numbers and no columns to guess) and what goes into the file: totals and breakdowns, time series, sessions, single records, and the quota history (every recorded reading of the limit windows; it replaces "Save history as CSV" in Settings). The dialog starts with the range and providers set in the window and can change both for the file (a preset or its own from and to day; all providers or any of them); the model and project filters of the window apply too, except to the quota history. Format and content stay as chosen until the app closes.
- Every setting is also in `settings.ini` in the data folder, one line each with a short note above it ("Open settings.ini" in Settings). A change saved in any text editor applies within two seconds; a line the app cannot use is named in a notification and the old value stays.
- The tray popup lists the providers in the same order as the tiles, also when they are sorted by usage. Settings > Display > Notification area has "Tray popup shows", a list to tick the accounts it lists (all by default); one left out still counts for the tray icon.
- The tile menu has "Token usage of ..." for Claude, Codex and Gemini, which opens the statistics window for that provider only (the saved provider filter stays as it is), and "Open status page" for every provider that has one, not only after a failed read.
- The tile menu has "Density of this tile": "Like all tiles", "Full" or "Small" for that one tile, kept across restarts; the density of the other tiles and the general setting stay as they are.
- A double-click on a tile opens the provider's usage page, for a quick cross-check of the numbers.
- The tray menu has "Pause notifications": for 1 hour or until tomorrow, without stopping the reads. Alerts that fall into the pause are dropped, not shown afterwards; "Resume notifications" ends it early, and a pause survives a restart.
- Settings > Token usage has "Shared folder for other PCs": pick a synced folder (OneDrive or similar) on each PC, and every PC puts a copy of its token history there once a day and reads in the copies of the others. Re-reading a PC replaces its earlier rows, so nothing is counted twice; "Stop sharing" ends it, the imported histories stay.
- An account added in Settings is named after its plan on its first read (for example "Claude · Max", "Max 2" for a second one on the same plan) instead of a number. A name you give it is never replaced.
- Signed updates install on their own right after the screen is unlocked while the daily update check is on: the app checks the signature as for a click, installs, and starts again in the same place. It waits while a backup or import runs, skips an install that would need administrator rights, and tries a failed update only once; the update notice stays for a manual install.
- Settings > Token usage has "Trim data": delete stored token history by time range, provider, project, model or PC. A live count shows what the selection holds and about how much disk space deleting it frees, the question to confirm appears over the form so the selection stays in view, a backup file is saved first (on by default; nothing is deleted if it fails), and "Also stop recording it from now on" keeps new data of the selection out. Every deletion is listed below with "Revoke" (removes only the rule) and the newest one can be undone.
- The title bar has a refresh button that spins while a read runs; it hides together with the layout and statistics buttons while the window is collapsed.
- While the widget is collapsed, the title bar shows the top value, for example the provider, percent, window and time left.
- Ctrl + mouse wheel over the widget changes its size in the steps of the settings (90, 100, 125, 150 percent).
- The taskbar button of the widget can be set to Automatic, Show or Hide in Settings. Automatic shows it only while the widget is a normal window; without a button, minimize sends the widget to the tray.
- Account settings entry in the tile menu: opens the Providers settings and marks that account for a moment
- Hiding a provider from its tile menu asks once whether to also stop reading it; the answer can be remembered and changed in Settings under Providers
- Settings > About has a "Show introduction" button that opens the welcome window again
- The welcome window offers to start AI-Usage with Windows (ticked by default, applied with Done)
- The plan forecast says whether a smaller or larger plan would fit: only with at least four weeks of history and a clear result, never a guess.
- Right-clicking a heading in the statistics window offers "Hide section", and "Hidden sections" brings a hidden one back (the Settings switches follow).
- The statistics can be grouped and filtered by PC (shown once more than one PC's history is imported).
- Statistics: rename a project or merge two projects from its right-click menu; Settings lists these names and merges next to "Trim data" and lets you take them back. The stored usage stays untouched.
- The cost estimate can show pound, yen, yuan, zloty, lira, real and leu besides dollar and euro, converted with the European Central Bank's daily rates; Automatic follows the system region when it is one of these.
- "Help and FAQ" is part of Settings > About: every question is an entry that opens its answer, without any network access, and "More on GitHub" leads to the full page. It is written in English and German; other languages show the English text. The tile menu opens Settings at the answer that fits the tile.
- Settings > About has "Contacted today": the addresses the app talked to since midnight, how often and when last (host names only, kept in memory, cleared when the program ends), sorted under the provider each contact was made for, with the app's own (updates, price lists, exchange rate) last. "Copy all details" moved into a closed "For support" section there.
- Screen readers now hear when a provider needs a sign-in or could not be read ("Claude: sign-in needed"), once per provider and at most every ten minutes; quiet states and hidden tiles say nothing.
- A portable copy keeps its settings and history in a folder named `data` next to the exe when that folder exists, so the copy can move as a whole. Sign-in profiles of the built-in browser stay on the PC; an installed copy ignores the folder.
- Settings > Providers has "Show free credit" under the Claude Console: it hides the free credit row on the tile of that Claude account; the credit is still read and shown in the tile header.

### Changed
- The "Last update ... ago" line on a tile only shows once the last fetch is overdue (the refresh interval, at least two minutes, plus ten seconds), so it appears only when a read is stuck.
- The support copy in About no longer holds usage figures, the last update time or the data folder; it lists the recent warnings and errors from the log instead.
- About is tidier: help, read locations, contacts and support start collapsed, and "MIT" sits next to the copyright under the version.
- A Claude account without an API organization is no longer asked for API credit at all; a Console sign-in, a manual refresh or signing in again asks once more.
- Fewer contacts: a Claude account without API access is checked for prepaid credit about every 6 hours instead of every 30 minutes (signing in to the console or a plan change checks at once), the background pages that Cursor, Gemini and the browser fallbacks read no longer load pictures, clips or fonts, and the fallback price table is fetched at most once a week.
- Settings > Display: arrangement, tile density and tile order sit in one row, and the tray popup list sits right of the tray icon choice.
- Settings > Providers is more compact: name, source and sign-in share one line, the columns line up across accounts, and the Claude Console credit options sit on one line.
- With no internet connection the window shows one line at the top ("No internet connection. Showing the last known values.") and the tiles keep their last values, instead of each tile showing its own network error.
- The bar colours follow your own notification value: red from the value and yellow 25 points before it. While a window keeps its built-in default value, the bar stays yellow above 60 % and red above 85 % as before.
- In the small tile, a reset more than 24 hours away shows only the date; the full day and time are in the tooltip.
- The API balance in the Claude tile header now reads "API balance 18.40 $"; when that no longer fits beside the name, a small wallet icon with the same text in its tooltip stays.
- The tile chart starts on 7 days instead of 24 hours for new installs; a range you picked stays.
- Settings has a new "Data" category that gathers everything about stored data: storage location, back up and restore, other PCs (backup import, shared folder, extra folders) and clean up (retention, trim data, reset). These rows moved out of "Token usage" and "System".
- The Mica switch in Settings now shows only where it has an effect: with the "System" theme, and not in the overlay level or in high-contrast mode. Your choice is kept while it is hidden.
- The two refresh sliders in Settings are replaced by one "Freshness" choice (High, Normal, Saver); the line under it shows how often local files and online sources are read. Values set in the settings file that match no level show as "Custom values" and stay as they are.
- The two kinds of history have fixed names everywhere: "Quota history" for the percentages behind the tile charts and "Token history" for the token statistics. The retention setting is now called "Keep quota history" and says the token statistics are not affected.
- Settings can no longer be exported and imported as a file. Restoring a backup now offers "Only take over the settings": it applies just the settings of the backup and leaves the history and the token index as they are, without a restart.
- Buttons and menu entries no longer end in "…" (for example "Export" instead of "Export…"); a click simply opens what the label names.
- Windows 11 (22H2 or later) is now required. The installer checks the Windows version before installing.
- Claude is read through its signed-in browser session only. The app no longer reads Claude Code's sign-in file on this PC or asks Anthropic's usage address with its token; without a browser sign-in the Claude tile asks you to sign in.
- Gemini now reads live numbers only through the app's own browser sign-in and no longer uses the Antigravity CLI's sign-in or asks Google for a token; without a browser sign-in the Gemini tile asks you to sign in. Token statistics still come from the local conversation files.
- The hidden browsers that read your usage start with fewer parts (no graphics acceleration, no extensions, one page process), which lowers their memory use. The log notes the process count and memory of the whole browser for the first reads of each account.
- Claude and Codex are read without a browser after the first successful read: the app takes the signed-in session's cookies into memory only (never saved, never logged), closes the hidden browser at once and asks the usage addresses directly. A refusal, a challenge page or an answer that is not data drops the cookies and the browser reads again as before.
- Settings has a new checkbox per provider, "Don't read this provider": while it is on, the app makes no read for that provider and shows no values, notifications or history for it, and its hidden browser is closed at once. Switching it off reads again.
- The first build of the statistics index runs in Windows' efficiency mode (on the efficient cores), so the fans stay quiet right after the first start.
- `AI-Usage.exe --status` answers without starting the interface, so the Claude Code status line updates noticeably faster.
- The window level is one list with Normal, Always on top and Overlay (click-through, slightly transparent, always on top). The separate click-through switch is gone: choosing another level in Settings, the tray or the title bar menu, or pressing the hotkey, ends the overlay. A previous click-through setting opens as Overlay.
- The notification threshold now comes as three defaults: one for the 5-hour window, one for the week and one for all other windows (model or monthly limits). The per-provider block in Settings became a list of own thresholds: pick an agent and a window (5-hour, week, other windows or all windows) and set a value for it; "All windows" carries that agent's Notifications and Notify on reset switches. An older setup keeps firing at the same values: the single default applies to all three new defaults, and a provider that had own values keeps them as own thresholds.
- Side-by-side tiles wrap onto a new line once they no longer fit the window or the screen, instead of a row wider than the screen with a sideways scrollbar.
- In the last five minutes before a reset the countdown also shows the seconds, for example "resets in 4m 32s".
- The Nebula theme is darker, with a stronger violet accent.
- A usage bar glides to a new value in a short moment instead of jumping; with Windows animations off or in high contrast it still jumps.
- A tile dims its values after one hour without a fresh read (later at a long refresh interval: after three missed reads), not only after 12 hours; the age line above them says how old they are.
- In Settings > Providers, "Don't read this provider" and "Use local sources only" sit side by side in one row; in a narrow window or a long translation they stack.
- Own thresholds name each account with its sign-in, for example "Claude · user@example", so two accounts of one provider read apart. Each account and window can have only one own threshold: the lists offer only what is still free, "+ Add own threshold" picks the next free one and turns off once every account has one for each window.
- In Settings > Notifications, the switches for a reached limit, a freed limit and a coming reset stand in two columns; quiet hours stays below them.
- The line under a tile that names a plan change ("Plan changed: Free → Plus") stays for one day instead of a week, or until you hide it.
- The plan forecast in the statistics window no longer shows a plan you have left when it has too little data for an estimate; a past plan with enough data stays for comparison.
- The gap between the title bar and the first tile is smaller.
- The waiting mark has one switch per provider in Settings > Notifications; the duration choice and the common switch are gone. An agent counts as waiting for up to 8 hours. If you had the mark switched off completely, it stays off for every provider.
- A failed read no longer shows a status number in its message; the number is still in "Copy details".
- "Shortly before a reset" is now "Unused quota before a reset" and on by default: 12 hours before the weekly window resets it tells you when at least 40 % is still unused. A new early notice a few days before the reset (2 by default, 1 to 6 per provider in Settings > Notifications) comes when you are on track to use 70 % or less of the week.
- The button for hiding and ordering providers in the title bar now shows an eye instead of sliders, crossed out while a provider is hidden.
- When a provider changes something and the values may be incomplete, the tile now looks for an update at once and offers "Install update", or says a fix is in progress; the log opens from the tile details.
- The tray's pause entry is now a submenu: pause fetching for 1 hour or until tomorrow
- Settings reopens on the category it was left on until the app is closed
- The API balance in the tile header shows a wallet icon and the amount instead of the words "API balance"; the tooltip still names it and splits free and bought credit.
- The eye icon that shows and hides a provider (and the one in the eye menu) is redrawn: an even almond outline with a round pupil, and the crossed-out version has a clear gap around its slash.
- The arrow of every drop-down list is a thin chevron without the speck at its tip; it darkens on hover and takes the accent colour while the list is open.

### Removed
- The window opacity setting is gone: the widget is always fully opaque. The click-through overlay keeps its own fixed transparency.
- The window level "On the desktop" is gone; a widget that used it opens as a normal window.
- The widget no longer remembers a separate place for up to three display setups. It keeps one place and, when its monitor is gone, moves to the main one.
- "Use local sources only" is gone for Claude: its session files on this PC hold no live percentages, so Claude always reads through its signed-in browser session. Codex keeps the switch. A Claude account that had it on is now set to "Don't read this provider", so it starts no web read on its own.
- The separate weekday and hour views of the statistics; the weekday by hour grid shows both, and a window left on either opens on it.

### Fixed
- At some widget widths the scroll bar kept appearing and disappearing and the widget jumped up and down without end. The bar now lies over the edge of the tile list instead of narrowing it.
- A provider whose read failed while the widget was out of sight retries within 10 minutes once the widget shows again, instead of keeping the slower hidden pace.
- After a settings reset or import, the freshness picker shows the matching level instead of staying on "Custom values".
- The plan forecast leaves out the five-hour card for a plan without that window (Claude Ultra); the week card takes the full width.
- Showing or hiding a row (for example the free credit) no longer makes the widget flash too narrow with a scroll bar before it settles.
- The Gemini plan (Pro, Ultra) is recognized again from the badge on the usage page.
- The status line keeps the provider name when every window is hidden instead of saying "no data".
- `AI-Usage.exe --status` no longer crashes when its output goes into a pipe of Git Bash or another MSYS shell; its window names are always English and in the tile's order (5 hours, week, then the rest), and it no longer creates or probes the data folder on each call.
- The window shrinks again when a tile gets shorter (a hidden notice, a cleared error): before, the automatic height kept the old, taller window.
- The warning mark beside a percentage sits at the height of the digits instead of slightly above them.
- Codex Free's 30-day limit is named "Month" instead of "7 days".
- The Gemini tile shows the subscription ("Pro", "Ultra", "Plus") taken from the signed-in Gemini page; a plan Google adds later shows under its own name, and the plan price of Plus and Pro now applies to the forecast.
- After a click on install found an even newer release that could not be installed, the update notice still named the older one.
- A portable copy whose program file cannot be replaced now says so, instead of reporting a failed download.
- The welcome window and the About page say where the numbers come from: live limits through the sign-in in the built-in browser (Codex also from its session files, Copilot through the GitHub CLI), token statistics from the files the tools keep on this PC.
- The number icon in the notification area stays sharp after a change of the display scale: it is drawn again in the size the new scale needs, instead of a blurry enlarged copy of the old one.
- The shared folder for several PCs tries a copy again on the next pass when a sync program held it open, instead of skipping it until that PC writes again; a PC with a clock running ahead no longer blocks its later copies.
- The history chart and its forecast no longer draw a line for a window you hid on the tile (for example a model window, the 5-hour or the weekly limit); showing it again brings the line back. The previous-week line follows the same rule.
- A number and the word it counts now agree in every language, for example "1 token" instead of "1 tokens", "1 day" instead of "1 days" and the right Polish and Romanian forms. Texts with two numbers read as labels, for example "Cycles at the limit: 1 of 2".
- A named window chosen for the tray icon (for example a model limit) no longer shows up as an invalid line of `settings.ini`, and a chart range in `settings.ini` that is longer than the history kept falls back to the longest one that fits.
- The tray popup no longer cuts off the reset time of a window whose label is shorter than the others.
- The ring charts in the statistics window show "1M" instead of "1000K" for a value just under one million (and "1B" just under one billion).
- In the statistics window's project list, the share bar of the "no project" row and of rows without a colour is drawn again instead of staying invisible.
- Settings > About lists an account added while the window is open the next time the page is opened.
- A restore that was interrupted and could not be fully undone is no longer overwritten by a waiting restore; a partial copy of a restore backup left by a crash is removed at the next start.
- "Read session files once" says the folder could not be read when reading it fails, instead of reporting "Session files read: 0, new: 0".

## [1.5.3] - 2026-11-26

More reliable Claude credit and limit reads, easier to read warning colours and a set of fixes.

### Changed
- A tile whose limit is reached keeps its normal frame instead of a red one.
- The Light and Nebula themes use stronger warning and critical colours that are easier to read.
- German durations read Std., Min. and Sek.; Polish and Romanian counts use their correct plural forms.
- The settings export leaves out extra accounts and choices that only fit the PC it came from.
- The sign-in bar, the chart tooltip and long forecast details match the look of the rest of the app.
- The headers and update buttons in About wrap in a narrow window instead of being cut off.
- Screen readers announce whether a settings section is open or closed.
- A few long setting labels in French, Italian, Dutch, Polish, Romanian and Turkish are shorter, so they are no longer cut off.

### Fixed
- The Claude credit is read right after a new Console sign-in, also after a plan change, and reads no longer stop when the clock is set back.
- A fresh five-hour Claude limit is no longer hidden behind a weekly limit that was lifted early.
- Session durations in the statistics are no longer cut off and keep a gap to the token count.
- The loading bar in the sign-in window moves again when it is shown a second time.
- Reading Claude, Cursor and Gemini usage, backups and the global hotkey cope better with rare errors.
- Japanese and Chinese dates no longer show a stray year mark.
- The forecast colours follow a theme switch right away.
- A folder import in the statistics settings that fails now says so.
- A reset that has already passed no longer shows a clock time.

## [1.5.2] - 2026-11-21

Clearer settings and statistics in narrow windows, better contrast and a set of fixes.

### Changed
- Every setting has a tooltip, and long setting labels are shorter or wrap instead of being cut off.
- In a narrow statistics window the breakdown pickers move to a row of their own below the section title.
- The forecast's model caption, the monthly API value and the empty CSV folder note wrap in narrow layouts.
- Selected entries in lists, drop-downs and the calendar have stronger contrast.
- Removing a PC from the statistics names the failure in a message of its own.
- The setup speaks complete Romanian.

### Fixed
- The tray tooltip names the weekday of a later reset in the app's language, like the tiles.
- A tile whose limit is reached shows its red frame again.
- The app no longer freezes while it loads the second API price list.
- The plan forecast compares whole-amount plan prices correctly and also works with the second price list.
- The weekly CSV fills the previous_period column.
- Negative or broken request and cost figures in a provider's answer are skipped instead of shown.
- A new Gemini model listed since mid-November no longer writes a warning to the log.
- The statistics keep catching up on older sessions when a session folder cannot be read for a moment.

## [1.5.1] - 2026-11-14

Shorter tray texts, a first start that shows only the agents found on this PC, and a set of fixes.

### Changed
- The very first start shows only the agents found on this PC. Every other agent stays available through the eye menu.
- The tray popup and tooltip leave out a window your plan has no limit for, instead of showing a dash.
- The tray popup shows a reset as the bare time ("14:30", "Fri 14:30"), without a leading word.

### Fixed
- The tray popup no longer cuts off reset times on the right.
- A press inside the eye popup no longer drags the widget.
- A language switch keeps the current API balance on the tiles.
- The project list keeps its keyboard focus when its rows refresh.
- A project renamed more than once is counted under its latest name.
- A Gemini usage group reported as "none" is no longer logged as an unknown answer.
- Settings are never written over a settings backup that another program holds open.
- Closing the app while the sign-in window is open no longer starts a sign-in follow-up.
- A weekly CSV failure is logged also when it happens before any week is picked.

## [1.5.0] - 2026-11-14

A weekly CSV of your token use, limit resets that start a new period, a tray popup with every reset time, a heads-up before a full window resets, and a settings page of its own for the token usage window.

### Added

- **Token usage settings page:** Settings > Token usage holds the period the window opens with, the first day of the week, the shown sections, the index size, the weekly CSV and the session folders.
- **Weekly CSV:** saves the previous week's token use as a CSV file in a folder you choose, on a day and at an hour you pick. Weeks missed while the PC was off follow on the next start.
- **More session folders:** add folders that are read on every run, or read a folder once, such as an old copy of your Claude Code sessions. Sessions already counted are not counted twice.
- **Limit resets:** a limit reset you used before its time is recognised. The statistics start a new period there, the blocked time ends there, and the limits card shows "1 limit reset used, last …".
- **Limits card:** shows the period its readings cover, how many cycles hit the limit and about how long you were blocked.
- **Tray popup:** hovering the tray icon opens a small popup with every agent's percentages and reset times, without the length limit of a Windows tooltip.
- **Before a reset:** an optional notification ten minutes before a full window (90 % or more) resets.
- **Plan change line:** a tile shows "Plan changed: Max → Ultra" for a week after the account's plan changed, until you dismiss it. The plan forecast keeps the old plan apart and compares both plans.
- An optional API value beside the tokens of a tile's 5 hour and weekly windows.
- The Claude tile and the settings say when the Claude Console sign-in has expired and offer to sign in again.
- Import another PC's backup from Settings > Token usage.
- Claude Mythos models count as Claude and show with short names such as "Mythos 5.1".

### Changed

- In the token usage window the limits card is only as tall as its content, and it picks its agent with the same buttons as the plan forecast.
- Every text, date, list and number follows the app language, also in charts, the sign-in window and the welcome page.
- Chart colours and text sizes follow the theme; the light theme's cache colours have more contrast.
- Long labels in limit rows and figure cards wrap instead of being cut off.
- Exports no longer contain this PC's folder list or plan state.
- Browser caches of the sign-in windows are cleared once a day.

### Fixed

- The widget no longer turns partly see-through after a Windows prompt or a full-screen app closes.
- The tray shows the next window when the one you picked is gone.
- On a narrow token usage window the period and provider buttons wrap instead of slipping under "Save as CSV".
- The token usage window starts faster and skips work while it is hidden.
- Usage windows stay in view when the newest session file is locked by the agent.
- Signing out finishes even when the sign-in session fails to close.
- An update that is being installed is finished before the app quits.
- Gemini readings through Antigravity work without a Gemini quota in the answer.
- Many smaller fixes to sign-in, backup and restore, logging and the token index.

### Security

- The log and the support report mask more kinds of tokens (GitHub, OpenAI, JWT, JWE and form-encoded credentials).
- The sign-in browser is locked down further.
- Project lookups refuse network shares, linked parent folders and oversized files.
- A backup is restored from a local copy, and the uninstaller removes the weekly index copies.

## [1.4.0] - 2026-11-07

See what your subscription is really worth, keep an eye on your Claude Console credit right in the Claude tile, use the app in ten more languages, and work with a tidier token usage window.

### Added

- **Plan forecast:** the token usage window now estimates how many tokens a full 5 hour window and a full week of your plan hold, what they would cost at API prices, and how many times its price your plan is worth in a month. It uses your own usage of the last 12 weeks, counts several accounts of one provider together and shows the plan's list price; its tooltip names the provider's own pricing page and when it was checked. Plans whose exact tier the app cannot tell (ChatGPT Pro, Google AI Ultra) show no price.
- **Claude Console credit:** the Claude tile shows your API credit balance in grey right after the plan name; the tooltip splits it into free and bought credit. Connect it once under Settings > Providers > Claude with "Sign in to platform.claude.com" (Google sign-in works too). Only the balance is read.
- **Free credit bar:** free credit the Claude Console grants, such as the monthly credit of a Max plan, shows as its own bar under the usage bars: what is left, how much is used, when it expires and, after a few readings, when it will run out at your current pace.
- The Claude account in the settings has its own "Claude Console" row to see, start or end the console sign-in on its own.
- **Ten more languages:** Spanish, French, Italian, Dutch, Polish, Portuguese (Brazil), Romanian, Turkish, Japanese and Simplified Chinese. "System language" follows Windows, and so do setup and uninstall.

### Changed

- Claude plans use Anthropic's new names: the former Max 5x is now "Max", the former Max 20x "Ultra".
- In the token usage window, the providers are buttons next to the period: click one to show or hide it. The plan forecast comes before the limits.
- The token usage window makes better use of its space: the rings grow on a wide window, fill their card on a narrow one, and "Colour by" moved onto the breakdown header.
- Warning signs next to a percentage are smaller and softer, so the number stays in focus.
- The widget fits its height to its tiles at every start; a height you drag by hand lasts until you quit.
- The Claude Console balance appears right at start and is remembered across restarts for up to two hours. A balance of $0.00 is not shown.
- Settings are more compact: theme, size and Mica share one row, the bar colours sit in two columns, the refresh interval shows next to its label, and the cost currency sits right beside "Show API cost".
- The About page only speaks up when an update is waiting.
- New Claude models count as Claude everywhere.
- The README is shorter.

### Removed

- The "1 % of the week ≈ ..." line under the limits; the plan forecast shows the same estimate.

### Fixed

- Installing or updating while AI-Usage runs no longer fails with "DeleteFile failed; code 5": setup asks the running copy to save and quit first. The uninstaller does the same.
- Quitting the app while the Claude credit is being read no longer leaves it hanging.
- Opening the widget from the tray shows it at once, before the fresh readings start.
- Signing in to Claude again is recognised right away, and a stored sign-in the site no longer accepts opens the login page instead of claiming "already signed in". A new Claude Code login shows within seconds.
- Right after the start, the Claude tile shows the weekly bar together with the 5 hour bar.
- After signing out of Claude and in again, the credit balance updates without a restart.
- The free credit and the console balance no longer differ by one cent.
- Gemini shows its weekly limit from Google's usage page again, and keeps its plan known for the forecast.
- A project used from two copies of the same repository (for example on two drives) counts once in the token statistics.
- The token usage window shows its Mica background again when it is opened a second time.
- A sign-in page that opens two popups in quick succession no longer leaves a hidden browser behind.
- A model without a public price no longer writes a warning to the log at every start.
- The log is more helpful when something goes wrong: it records when a provider works again, how a sign-in ended and why a reading stopped.

### Security

- The app log masks more kinds of access tokens and keys if one ever ends up in a message, and never writes a blocked address it cannot parse.

## [1.3.0] - 2026-10-23

See what your tokens would cost at API prices, safer token history with weekly copies, notifications that know when to stay quiet, Gemini read from Google's own usage page, and many fixes.

### Added

- **API cost estimate:** the token usage window shows what your tokens would cost at public API prices: next to the totals, in tooltips, under the ring charts, per session, in the top projects list and in the daily usage tile. It shows dollars or euros, or follows your region. Models with "free" in their name count as 0, and a model the main price list lacks is looked up in a second public list before it is left out. Turn it off under Settings > Display > "Show API cost": every cost figure disappears and nothing is downloaded.
- Export all statistics as one CSV file from the header of the token usage window.
- Projects you moved to another folder show as one bar, named after their folder.
- A Windows notification when an account's sign-in expires, once, with a "Sign in" button.
- Usage notifications have a "Not again today" button that silences further notifications for that account until midnight.
- Several notifications for one account that arrive within three seconds come as one.
- The tray tooltip marks old values with the time they were read, or says that a sign-in is needed, and the tray icon turns grey.
- The widget remembers its place for up to three display setups and returns there when you switch, for example when a second monitor is connected.
- The token index is copied once a week (the last three copies are kept), and a damaged index is restored from the newest good copy. It can be switched off under Settings > System.
- The first build of the token index shows how many session logs have been read so far.
- Before a backup is restored, the confirmation says when it was made and which history it holds.
- When a provider changes its answer and a value may be read wrongly, the tile says so and links to the log.
- "Use local sources only" for Claude, Codex and Gemini: the tile then reads only the local tool's data and never the app's web session. Turning it off again needs no new sign-in.
- "Say when usage is below the time" in the settings switches the pace sentence under a bar off.

### Changed

- Gemini is read from Google's usage page through the same answer the Gemini app uses, and that reading wins over the Antigravity CLI when both have numbers.
- Claude's newer limit windows, such as the weekly limit for all models, are recognized and shown.
- When the weekly limit is reached, the five-hour bar shows it as full as well.
- The read interval can be set below five minutes.
- The token usage window always opens centered on the widget, like Settings, instead of where it was last left. It still keeps its size.
- The token usage window computes a new period or grouping in the background instead of freezing for a moment on a large history.
- The texts in the middle of the ring charts grow with the ring.
- Long tooltips wrap at a fixed width instead of running across the screen.
- Shortcut keys show as printed on the keyboard ("Page Down", "1", "/") and a long combination is no longer cut off.
- The settings export leaves out window positions, monitor names, the names of imported PCs and stored provider addresses.
- A settings import refuses files over 16 MB instead of freezing the window.

### Fixed

- Texts in the token usage window no longer jump a pixel up and down while the window is resized, and dragging its top or left edge no longer makes the content twitch.
- The cost estimate found no price for several models that are in the price list, such as MiniMax M3, and for tool aliases like "gemini-pro-default". They are matched now.
- Moved projects no longer merge with unrelated folders of the same name inside other projects (such as two different "android" folders), and older rows that carry only the project name now count toward the moved project.
- A Claude session log that was rewritten instead of extended is read again, so its tokens are neither lost nor counted twice.
- The Codex cache share can no longer exceed the input that actually arrived.
- Google's traffic check during the Gemini sign-in no longer blocks it; when it does appear, the tile asks for a new sign-in instead of showing an error.
- Removing an account while it is still signing out no longer leaves its tile without reads until a restart.
- The "full in" forecast counts from now instead of from the last reading, so an older reading no longer pushes it late.
- Quiet hours with the same start and end time now cover the whole day.
- Tokens per percent is no longer doubled for the hour the clocks go back in autumn.
- A small wobble in a reset time no longer sets off the same notification again.
- The tray number stays current while the widget is hidden.
- Escape closes the provider list in the token usage window.
- The per-active-day figure has a shorter label that fits the narrow window beside its cost.
- Read-only text boxes in dialogs and tiles have a name for screen readers.
- After a damaged statistics file is replaced by its backup, the token usage window opens right away instead of failing once.
- The first opening of the token usage window no longer stutters while the price list loads.
- Cost figures of 100 or more are shown without cents, so they fit their tiles instead of being cut off.

### Security

- The folder an update or runtime setup runs from is locked before it starts with administrator rights, so no other program can place a file beside it, and it is removed without following links.
- A Microsoft installer whose revocation check fails right after its download is refused.
- The app log masks e-mail addresses and access, refresh and id tokens if one ever ends up in a message.
- A new data folder is created readable only by your user, the administrators and the system.

## [1.2.0] - 2026-10-16

Backups, history from a second PC, real Windows notifications and a much deeper token usage window, a far smaller download, and a long list of fixes from a full review of the app.

### Added

- The waiting mark also works for Gemini: the tile marks it when your latest Antigravity conversation ends with a finished answer you have not replied to yet.
- The main Claude account can sign in through claude.ai in the app; Claude Code's own sign-in still comes first while it has numbers.
- One backup file holds your settings, the usage history and the token index. Restoring it replaces everything and restarts the app; your previous state is kept aside until the restore has finished.
- The token history of a second PC can be imported from its backup. Importing the same backup twice counts nothing twice, and each imported PC can be removed again in the settings.
- Notifications appear as real Windows notifications with a "Show widget" button, grouped in the notification center and respecting Do Not Disturb.
- A warning when the forecast says a window will fill soon, with a lead you choose from 3 minutes to 2 hours (30 minutes by default), and a notification when a limit is reached. Each has its own switch, and both are on.
- Notifications can stay quiet on the weekdays you pick.
- A screen reader announces when a window turns yellow, red or full.
- A short tick on each bar shows how much of the window's time has passed, so you can see at a glance whether you are using it faster than it refills. It appears for every provider and can be switched off in Settings > Display.
- Each window shows the tokens used since its own last reset; a model window such as Fable counts only that model.
- A bar can be colored by model or by main agent and subagents instead of by level, split by each one's share of the window (Settings > Display > Tiles, per provider).
- The token usage window opens almost at once, also right after the app starts.
- An error tile names what went wrong, keeps the last numbers dimmed in view and links to the provider's status page on server errors and timeouts.
- Clicking a provider's name shows its details; "Refresh" and "Hide chart" sit in the tile's right-click menu.
- Tiles can be sorted by how full they are (Settings > Display, off by default).
- Each account can have its own name, such as "Work", shown on the tile, in the tooltip and in notifications.
- Window level "On the desktop": the widget sits behind all windows and survives Win+D.
- The widget hides while a game, video or presentation runs in full screen and comes back afterwards (on by default).
- Widget size 90, 100, 125 or 150 %, on top of the Windows scaling.
- The "System" theme follows your Windows accent color and, on Windows 11, shows a Mica background.
- Battery saver: on battery the widget fetches half as often, and in energy saver mode it reads only local files (on by default).
- "Pause for 1 hour" in the notification area menu stops all network fetches for an hour.
- Keyboard shortcuts Ctrl+T for token usage and Ctrl+L for the layout; the title bar tooltips name them.
- "Help and FAQ" on the About page and "Help" in the menu of a tile with an error.
- The widget keeps `status.json` in its data folder up to date, and `AI-Usage.exe --status` prints the current values for a terminal or a status line.
- Token usage: new groupings by weekday, by hour, a weekday by hour grid and a list of your largest sessions.
- Token usage: color the columns by provider, by model or by main agent and subagents, with a 7 day average line over the days.
- Token usage: the share of Claude tokens spent by subagents, a provider filter and a click on a model or project that filters every section.
- Token usage: a "Limits" section shows how often you hit each provider's limit, with the highest value and the average peak.
- Token usage: an estimate of how many tokens one percent of a window holds for each model, based on your own usage.
- Token usage: Gemini usage from the Antigravity CLI is counted too.
- Token usage: periods "This month", "Last month" and a custom range with a calendar.
- A portable exe for ARM64, `AI-Usage-arm64.exe`, joins the downloads.
- Settings > Refresh: each account can read at most every 5, 10, 15, 30 or 60 minutes, or follow the default. The slider under Refresh now applies to every provider read over the internet; a browser session is never read more often than every 5 minutes.
- Picking a data folder on a network drive, a removable drive or in a cloud sync folder asks first, since the token index can be damaged there. When the chosen folder is not available at start, the data folder row says so.

### Changed

- The token usage window appears complete instead of as an empty frame first, draws the visible part first and opens again at once after being closed.
- The notification pickers show plain values such as "30 min" and "2 h".
- The forecast warning allows for the time until the next read, so a short lead is never skipped between two reads.
- Long provider names and window labels show their full text as a tooltip, but only when they are cut off.
- A model keeps the same color on every bar of a tile.
- Context menus have no separator lines and are ordered by what belongs together; the notification area menu is shorter, with the window options in a "Widget" submenu.
- Focus rings appear only when you move with the keyboard, not after a mouse click.
- Tooltips that only repeated the visible name are gone.
- The pie charts in token usage grow with the window.
- In Settings the category list stays in place while the page scrolls, and "Read at most every" moved to the Refresh page.
- AI-Usage no longer carries its own copy of .NET, so the downloads shrink from about 136 MB to a fraction of that. It uses the .NET 10 Desktop Runtime installed on your PC: the installer downloads it from Microsoft when it is missing, and a portable copy shows a download link instead of starting. A portable 1.1.0 that updates itself therefore starts only once the runtime is installed. See "Coming from version 1.1.0" in the README.
- Token usage shows one chart instead of a breakdown and a per day chart; the cache share appears once, in the breakdown.
- Token usage remembers its period, grouping and position, and opens at 80 % of the screen the first time, never larger than the screen.
- Unknown model names are shown in a readable form ("GPT-5.1 Codex Max"), and the project list shows folder names with the full path in the tooltip.
- The welcome window lists all five providers, marks the ones already found and explains what Gemini and Copilot need.
- The refresh icon left the title bar; refresh is in the title bar's right-click menu, and F5 still works.
- Autostart waits 10 seconds after you sign in to Windows.
- Plan and email are fetched now and then instead of on every fetch, so the providers see fewer requests.
- The installer texts address you informally, like the app.
- In the small layout the usage per day tile shows as many recent days as fit across its full width, not just the last seven.
- The button that closes the welcome window now reads "Done".
- The "Show tooltips" switch is gone from the settings; tooltips stay on, and `settings.json` can still turn them off.
- The README explains that project colors come from app icons found in your project folders.
- A provider that is signed out or cannot be reached keeps showing its last known 5 hour and weekly numbers, also after a restart. Only signing out in the app clears them.
- Token usage no longer repeats the weekday columns as a table underneath.
- The Mica background is now off by default, with a tooltip in Settings that explains it; a choice you already made stays.
- Token usage no longer ends in a table at the bottom: the session list sits under the session chart, and the "Other projects" bar names the projects it pools when you point at it.
- Token usage opens with its numbers already in place: the app keeps them ready after each scan of your session logs.
- Token usage charts say "Loading data..." while the numbers are on their way, instead of claiming that nothing was counted.
- Token usage: pointing at a slice of the provider, model or effort ring shows its name, tokens and share; the "Other" model slice lists the models it holds.
- Token usage: the provider, model and effort rings keep their size when the cards beside them grow.
- Token usage: importing or removing a PC refreshes an open window at once.
- Token usage: resetting or importing settings while the window is open updates its period, grouping, colors, section arrangement and collapsed sections at once.
- Token usage: a model has the same color in the model ring, the stacked columns and the weekday by hour grid.
- Token usage: the weekday by hour grid is colored by the "Color by" choice; each cell takes the color of what leads it and its hover text names that leader.
- Ctrl+Alt+Arrow keys snap the widget only while it is the active window; they no longer take these keys from other programs.
- Too many requests (HTTP 429) reads as such and no longer offers a sign-in; a moved provider address no longer offers one either.
- While an update downloads, the widget says so beside the install button. A release without a file for your copy and a release that is not newer get their own messages.
- In a narrow widget the reset clock time gives way before a window name is shortened.
- Removing the app with "also remove data" now also removes the browser sign-ins of the providers.

### Fixed

- When Claude reports a reached limit, the tile keeps every bar (5 hours, 7 days and the rest); only the full window shows 100 % with its reset. The single "Limit reached" bar appears only when no usage source answers.
- The welcome window scrolls when it is taller than the screen at high display scaling, so its button stays reachable.
- Token statistics no longer skip a session for good or count it twice when a session file was locked for a moment while it was read; a file that stays unreadable is skipped after five tries.
- Statistics and the Gemini waiting mark read the same three Antigravity folders.
- Starting the app a second time just as the first copy closes no longer leaves no copy running.
- The history chart keeps every point and its time order after the clock was set back.
- Importing settings from another PC keeps this PC's extra accounts; a tray choice naming a tile that no longer exists falls back to Auto.
- The settings and token usage windows read the other-PC list and the quota history in the background, and a missing data drive shows a message instead of an error window.
- Uninstalling with "remove data" also cleans a data folder moved in the settings, removing only the app's own files there and leaving anything else in that folder alone.
- The status file is written safely to disk, so a power cut cannot leave it empty.
- Zoom levels read "125%" in English and "125 %" in German.
- High contrast: the cache share bar uses system colors.
- The sign-in window closes by itself once you are signed in, also on sites such as claude.ai that switch to the app without reloading the page.
- A brief server error (such as HTTP 503) is retried once quietly before the tile shows it; the last numbers stay in view meanwhile.
- Signing out of an account no longer leaves its old numbers on the tile.
- The Claude sign-in button no longer does nothing when Claude Code holds no sign-in.
- The token usage window no longer stalls when it opens: it is prepared again after each close and no longer rebuilds its charts a second time on open.
- A refresh during the short pause before a timed-out read is retried now starts the retry at once instead of doing nothing.
- A token figure no longer blanks for a moment when a reset time shifts by a second around the full minute.
- Closing the app no longer waits on saving the prepared statistics.
- Chart tooltips use the theme's font.
- A Gemini read that timed out briefly showed an error although the next read worked; it is now retried once quietly first.
- The widget's taskbar button no longer lights up as if it had a message.
- The threshold line stays hidden on a tile whose notifications are off.
- The minimize button no longer stays highlighted after restoring the window.
- Claude output tokens in the token usage window were about a third too low: Claude Code writes each response several times and only the first copy, with a provisional output count, was counted. The final count is used now, and a one-time pass adds the missing tokens from every session file that still exists.
- A session file is no longer counted twice when the Claude or Codex folder is spelled with different letter case.
- After an in-app update the installed widget starts again on its own.
- With an auto-hiding taskbar a maximized window no longer counts as full screen, so the widget stays visible.
- A weekly-only Codex limit is shown as the weekly window instead of "5 h".
- A lost network connection no longer signs Gemini out on the tile.
- Claude reads the organization with chat access when the account belongs to several.
- Pause and energy saver also hold back the web reads of Claude, Codex and Gemini, while their local files are still read.
- "Limit reached" appears once per period, also when the first reading had no reset time.
- An update check cancelled by closing the window no longer counts as done for the day.
- Reset and import apply thresholds and the tile order at once; the notification area icon no longer follows a removed account.
- Lowering the history retention keeps the longest chart range it still covers.
- A tile that has been silent for a day no longer shows a forecast.
- The weekly token count on a tile is right straight after start and after an import.
- The token usage window no longer breaks on a custom range far in the past, keeps the "No project" filter across a language switch and colors every day's projects.
- Moving the data folder into the temp folder is refused, since Windows empties it.
- An unknown Copilot quota shows a readable name, Antigravity calls with extra fields are counted, `--status` skips a damaged entry instead of crashing, and autostart is repaired after a move also when the setup turned it on.
- Claude and Gemini no longer time out on networks that announce IPv6 without a working IPv6 route: connections try IPv4 first.
- Drop-down lists, menus and tooltips are fully opaque again with the Mica background.
- Settings changed just before closing the app are no longer lost, and saving them no longer stutters while you drag a slider or the window.
- The app starts next to a copy running as administrator and with a broken data folder pointer, and closes without an error message.
- Claude no longer shows "waiting for you" right after you send a prompt, and a reached limit stays visible while a log file rotates.
- Codex shows a real limit as 100 % at once, and a stray "429" in an error message no longer counts as one.
- Implausible reset times are dropped for every provider, and Cursor no longer shows 0 % without a known limit.
- Gemini keeps reading after an Antigravity CLI update without a restart.
- Cancelling a sign-in no longer shows an error, and a signed out Gemini web session offers "Sign in".
- Token usage lists a model with and without a date in its name only once, and a half written Codex log line no longer counts everything twice.
- The token usage window no longer clips text in its smallest size, and its charts use the "Terminal" theme's font.
- Dates use the same month abbreviations everywhere.
- The 1.1.0 weekday or hour chart choice carries over into the new groupings.
- A hidden browser that crashed or was ended in Task Manager is replaced at the next read instead of leaving every web tile without numbers until a restart.
- A failed web read keeps the last numbers while they are fresh and no longer blocks the next attempt.
- No hidden browser starts for a provider nobody signed into, and Pause also holds Cursor, Copilot and the Gemini sign-in check.
- The sign-in window no longer closes when a link on the login page (privacy, pricing) is clicked.
- A brief provider error no longer reads as signed out, and a provider that changes one of its addresses is still found.
- Web tiles refresh as soon as the network is back after sleep, also with a VPN or virtual network adapter.
- Hotkeys, hiding during full screen and click-through work right after a start into the tray.
- Changing monitors or the Windows color mode can no longer crash the widget, and the widget returns to the right monitor.
- Token usage at its narrowest width shows every legend entry, the weekday labels of the year grid and full session times.
- "This month" compares with the same number of days of the previous month.
- Project colors stay the same when the period changes, model colors are distinct, and one broken project icon no longer removes the colors of all projects.
- Chart tooltips no longer stay on screen after switching to another program.
- A failed write to the token index is logged and retried without reading the same files again; one damaged line no longer stops the rest.
- Data files are flushed to disk before they replace the old copy, and leftover backup and corrupt copies no longer pile up.
- History export and removing an imported PC no longer freeze the settings window.
- Keyboard focus is visible on every button, check box and radio button, and screen readers name both quiet-hours boxes.
- Setup no longer hangs forever on a stalled .NET download.
- Closing after a crash or restarting to restore a backup no longer leaves a dead tray icon behind, and the window position is saved.
- A second instance keeps its own data folder setting and stays a second instance through an update.
- A Claude folder that is linked to another one is no longer counted twice.
- Signing out clears that account's numbers from the status file and stops forecast alerts for it.
- A changed time zone applies at once instead of after a restart.
- A limit that has reset no longer shows last period's token count.
- Setting the clock back no longer pauses the refresh.
- A settings file briefly locked by a sync tool or virus scanner no longer starts the app on default settings.
- A Claude response that Claude Code copies into a resumed session is counted once; tokens already counted twice are taken off once from the session files that still exist (the token index is backed up first).
- The Claude limit of a long-running session is found again in very large project folders.
- Moving the data folder refuses a folder that already holds AI-Usage data, so it can never overwrite another copy's data; moving back to the default folder asks before it replaces the older copy there.
- Token usage also counts logs of older Codex versions, which carry no cache write total; such logs read so far without a single counted line are read once more.
- Codex reads its sessions from `CODEX_HOME` when that is set.
- Started into the notification area, the widget fetches at the slower hidden-window pace, and the first time it is shown it fetches right away.
- A quick double click on "Add account" for Copilot no longer adds the same GitHub account twice.
- Dragging the top edge of the widget stops at the content and the screen height like the bottom edge, instead of sliding the window off the screen.
- A settings file with an empty entry in the hidden windows no longer stops the app from starting, and a backup with a damaged token index is refused instead of closing the app.
- The widget no longer hides itself as if a full-screen app were running when no window has the focus.
- The update notice, the chart legend of a tile and the percentages in the top projects follow a language and number format change at once.
- Hovering or clicking the value labels of a token usage chart no longer picks the first column.
- A custom token usage range longer than a year is drawn per week, like the whole history.
- The history export names each window, so several Cursor bars can be told apart.
- An account name cut to its maximum length no longer ends in half an emoji.
- Uninstalling removes the desktop shortcut of a per-machine install.
- The portable setup no longer writes a setup log to the PC.

### Security

- The sign-in window no longer saves form entries or passwords and grants no site permissions that a later hidden read would inherit.
- The prepared statistics file is kept in the machine-local cache folder, so the list of your sessions and projects no longer roams with the profile.
- Project colors (keyed by your local project folders) also move to the machine-local cache and no longer roam or go into backups.
- The log no longer records the text of an invalid account entry from a hand-edited settings file.
- Antigravity conversation databases are opened so that nothing declared inside the file can run.
- Every update downloads into its own new folder and is checked from the same bytes it installs. A portable copy accepts only a portable file of its own architecture, an installed copy only a setup, and an older or equal version is refused.
- An installation for all users starts the verified setup with administrator rights directly, and the previous program file is kept until the new one has started.
- Dialogs on a provider's page can no longer block the hidden browser, and the sign-in window shows the address of any page that is not the provider's own.
- The key file created for signing updates is readable only by your user and the system.
- A restored backup is cleaned of anything the app did not create itself before its token index is used.
- The address found for reading a provider is stored without account ids.
- The WebView2 installer runs from its own new folder, its signer must chain to a pinned Microsoft root, and the sign-in window allows no downloads.
- The build refuses a release whose signature does not match the key built into the app.

## [1.1.0] - 2026-10-08

A calmer, tighter widget, a token usage window you can arrange yourself and a day grid that reaches back further, plus many fixes that make the app faster, lighter and more reliable.

### Added

- A small legend under each tile chart names the 5 hour and the 7 day line.
- A yellow level now shows a warning sign too, not just a colour.
- The selected day in the token usage window opens in its own box with a close button.
- The year grid dims the days outside the chosen period.
- Removing an account asks first, deletes its sign-in in AI-Usage and, if you tick it, its history.
- The token usage window can be rearranged: drag a section by its heading above, below or beside another one, or use Alt+Up/Down; the layout is remembered and can be reset.

### Changed

- Each window shows its percentage on its own ("42%"); the countdown and clock sit smaller and grey beside it.
- Token counts and the "full in about 3h" forecast sit small and grey right of the window name; the forecast, then the tokens give way when the tile is narrow.
- The tile header always counts from the last fetch; when the data itself is older, its tooltip says so.
- The statistics button shows a rising zigzag chart, the providers and layout button a slider icon.
- Dragging a section in the token usage window is smoother: a picture of it follows the pointer, the drop line glides, auto-scroll runs at frame rate and the sections slide into their new places.
- With the app icon or "Automatic" chosen for the notification area, the window list next to it is hidden; the About page links "GitHub"; the About page drops its tagline.
- Windows are named by their length ("7 days"), Copilot buckets are translated and Cursor's second group is called "API models".
- Resets more than six days away show a date instead of a weekday, and countdowns drop zero units ("9h", "19d").
- The data source moved from the tile header into the name's tooltip.
- Tiles are tighter, the bar track has no outline, and the density "Compact" is gone (a saved Compact becomes Automatic).
- The tile chart draws the weekly line in the accent colour, keeps its dates below the curves and leaves out the year.
- The usage per day grids reach back as far as the window is wide, beyond one year, at least the last twelve months in the token usage window; a day keeps its shade while resizing, and January shows its year once the grid spans more than one.
- Token figures keep three digits ("33.5 M", "1.00 B"), with the exact count in the tooltip; chart axes use round steps and the hour axis shows four marks (0, 6, 12 and 18 o'clock).
- Bars in the day detail carry their model and project colours, and "Save as CSV" sits next to "Group by".
- New title bar icons for the layout menu and the statistics; a second click on the layout icon closes its menu.
- The Nebula theme is clearly violet.
- Error messages name the cause (no answer in time, HTTP code, no connection), and a turned away request offers to sign in again.
- The welcome text says exactly which services AI-Usage talks to.
- Smaller download: the program file is about 9 MB smaller.
- The usage per day grids no longer outline today.
- Less work in the background: the token index checks thousands of unchanged session files in a fraction of the time and reads new log lines with far less memory, the Claude limit check and the tile charts only read what was added since the last look, and the hidden browser rests between reads and is released after 15 idle minutes.
- A locked screen counts as away: the widget slows down until you are back and then catches up.

### Fixed

- A token index that could not be read for a moment no longer makes a session file count twice.
- Claude no longer asks to sign in again while Claude Code's sign-in is only waiting to be renewed: the tile keeps its last numbers with their age until Claude Code renews it.
- Escape closes an open dropdown list first instead of the whole window.
- Signing out while a web session is still starting no longer leaves a hidden browser running that blocks deleting its sign-in.
- "Reset to defaults" and settings import now include the token usage window's layout; a broken layout in the settings file no longer discards the other settings.
- Moving a section up or down skips hidden sections, and releasing a drag outside every section changes nothing.
- The day grid tile loads off the UI thread, so the widget no longer stalls after each index pass.
- A stalled WebView2 download reports a failure instead of looking cancelled, and the sign-in window explains that plain http pages are never loaded.
- A usage row whose label is cut off shows the full label as a tooltip.
- The table at the bottom of the token usage window shows again when grouped by week, model or project.
- The token usage window no longer crashes on Windows set to a week that starts on Sunday, such as English (United States).
- The numbers in the tray icon now sit exactly in the middle.
- The day grid on the widget tile keeps moving after midnight instead of stopping at the day the app started.
- The About page shows an available update and its Install button even when no check is due that day.
- An update now runs exactly the file whose signature was checked.
- A further Copilot account's GitHub token no longer appears in a process command line.
- A settings file that could not be read for a moment is no longer replaced with defaults.
- Indexing the session logs can no longer close the app, skips folder loops and oversized log lines.
- The threshold mark on a bar moves as soon as the threshold changes, and a row at its limit no longer shows a forecast.
- A language switch updates an open token usage window and the About page.
- A day picked in the token usage window stays selected when the index refreshes.
- Long project names no longer run into the next row.
- The refresh interval moves in 15 second steps and its label shows the exact time.
- An all-users installation updates in place instead of adding a second copy for one user; installs in a custom folder are recognised.
- Codex finds its newest sessions again on machines with very many session files.
- Gemini and Claude reads no longer freeze the widget, and an expired Gemini sign-in shows "not signed in".
- A large Codex jump appears after 15 quiet minutes instead of waiting for the next reset.
- Claude tokens of a line that was still being written are counted once it is complete.
- The app closes at once even while the first statistics pass is running.
- A custom Claude folder (CLAUDE_CONFIG_DIR) is used for the tile and the statistics alike.
- The token usage window opens without a pause, and "12 months" follows calendar months.
- Moving the data folder no longer freezes the app and shows that it is working.
- The statistics and settings windows always open fully on screen, also next to a widget at a screen edge.
- The widget stays in place when moved between screens with different scaling.
- The week starts on Monday everywhere, also on English Windows.
- An invalid value in the settings can no longer close the app when saving.
- A day-long tile chart names the day at its start, so its two times no longer look alike; a chart still loading shows no times.
- A refresh still running while you sign out no longer fills the signed-out tile or its history.
- Signing out or removing an account no longer shows a timeout or slows the next refresh.
- Empty lists or a mislabelled account entry in the settings file no longer stop the app from starting.
- A collapsed section in the token usage window keeps its title and shortens its summary instead.
- While Claude's sign-in waits for renewal, the kept numbers no longer add flat points to the history.
- A data folder placed in a shared folder such as Documents no longer loses other programs' old .tmp files at startup.
- An update download that stops arriving for a minute ends with the usual failure message instead of waiting forever; slow connections still finish.
- A global shortcut now needs Ctrl, Alt or Win (Shift alone only with an F key); Shift with a letter would have swallowed that letter in every program.
- Resizing the settings window at full screen width no longer pushes it off the screen.
- A locked settings backup no longer stops the settings from being saved.
- Autostart turned off in Task Manager shows as off in the settings, and turning it on there works again.
- A failed refresh keeps the running browser session instead of restarting it.
- The About page names the Claude folder that is actually read, also with a custom folder.
- An update no longer turns autostart back on after it was switched off in Task Manager, and no longer brings back a deleted desktop shortcut.
- Signing out during a refresh no longer leaves the loading indicator spinning.
- Gemini no longer adds the same cached reading to the history twice.
- A download that is not newer than the running version says so instead of calling it unverified.

### Security

- Sign-in requests no longer follow redirects and refuse oversized answers.
- The hidden browser session blocks popups, downloads and permission prompts.
- The WebView2 installer check also rejects revoked certificates.
- The log file masks account IDs and user paths in every line.
- Project icons in the statistics are read only from inside the project folder, never from network paths.
- A temporary copy of Antigravity's database stays local and is always deleted.
- CSV exports quote every field correctly and defuse text that a spreadsheet would run as a formula.
- `--new-instance` works only in development builds.
- An update is installed only when the signed file itself carries a newer version than the running app.

## 1.0.0 - 2026-10-03

The first release of AI-Usage: everything below is new.

### Added

**Quotas at a glance**
- One tile per agent: Claude, OpenAI Codex, Cursor, Google Gemini (Antigravity) and GitHub Copilot.
- Every usage window an agent reports (5 hours, week, month, model groups) as a bar with a plain
  reset countdown, the plan tier next to the name and, for Claude and Codex, the tokens of the
  running session.
- More than one account per agent, each with its own tile, history and sign-in.
- A history chart per tile over 24 hours, 7 days, 30 days, a year or everything, kept locally for
  up to ten years.
- An optional "Usage per day" tile with the year grid of the token usage window.

**Alerts and tray**
- Threshold alerts per agent and window, plus a notice when a window is free again.
- A mark when an agent is waiting for you, switchable per agent.
- A tray icon showing the busiest quota as a number, or the agent and window you pick.

**Token usage window**
- A local index of the Claude Code and Codex session logs: total tokens, averages, busiest day and
  the change against the previous period.
- A year grid with one square per day; a click on a day shows its agents, models, projects, hours
  and cache share.
- Breakdowns by day, week, model, project or effort level, usage per weekday and hour, and CSV
  export.
- A response that Claude Code logs several times is counted once.

**Window and settings**
- Tiles below each other or side by side; the window sizes itself and switches between full,
  compact and small layouts.
- Always on top, a click-through overlay mode, adjustable opacity, snapping to screen edges and a
  global shortcut to bring the window back.
- Themes: System (follows Windows live), Nebula, Terminal, Dark, Light and high contrast.
- English and German, switchable without a restart.
- Autostart, settings export and import with an automatic backup, and a movable data folder.
- An About page listing exactly where each agent's numbers are read from, with a "copy all
  details" button for bug reports.

**Install and update**
- An installer for x64 and ARM64, and a portable single-file exe for x64.
- An optional daily update check; updates install only after their signature has been verified.
- The WebView2 runtime is offered for installation when a browser sign-in needs it.

### Security
- Reads usage numbers only: a test guards that the app never calls a chat or completion endpoint
  and so never spends any of your quota.
- Never writes to another tool's files and never stores the sign-in of your CLI tools.
- The WebView2 installer runs only after Windows confirms a valid Microsoft signature; the download
  talks to Microsoft hosts only.
- Downloaded updates are checked against a signature made with the maintainer's key; a file that
  fails the check is deleted and never run.
- The release link of the update check must be an https page on github.com.

[1.5.3]: https://github.com/wbgcoding/AI-Usage/compare/v1.5.2...v1.5.3
[1.5.2]: https://github.com/wbgcoding/AI-Usage/compare/v1.5.1...v1.5.2
[1.5.1]: https://github.com/wbgcoding/AI-Usage/compare/v1.5.0...v1.5.1
[1.5.0]: https://github.com/wbgcoding/AI-Usage/compare/v1.4.0...v1.5.0
[1.4.0]: https://github.com/wbgcoding/AI-Usage/compare/v1.3.0...v1.4.0
[1.3.0]: https://github.com/wbgcoding/AI-Usage/compare/v1.2.0...v1.3.0
[1.2.0]: https://github.com/wbgcoding/AI-Usage/compare/v1.1.0...v1.2.0
[1.1.0]: https://github.com/wbgcoding/AI-Usage/releases/tag/v1.1.0
