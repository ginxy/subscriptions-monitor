# Global Subscriptions Monitor

A standalone Windows tray dashboard for Codex and Antigravity CLI. It reads existing local quota data by default. Optional background checks use Antigravity's dedicated quota command. The monitor never submits a prompt or reads account credentials.

## License and commercial use

This project is available under the [PolyForm Noncommercial License 1.0.0](LICENSE). For commercial use outside the license's permitted purposes, obtain separate written permission from [@ginxy](https://github.com/ginxy) before using the software. [Open a commercial licensing request](https://github.com/ginxy/subscriptions-monitor/issues/new?title=Commercial%20licensing%20request) to get in touch. Issues are public, so leave out confidential details.

## First launch

On Windows, install the .NET 8 SDK and clone or download this repository. Double-click **Start Subscriptions Monitor.cmd** to build and launch the app. Codex detection is automatic. For Antigravity, open **Data sources** and choose **Enable status-line capture** for interactive use or **Enable background quota checks** for headless jobs. Both can be enabled together.

## Open and use

Double-click **Start Subscriptions Monitor.cmd** or run `bin\SubscriptionsMonitor.exe`. A second launch brings the existing dashboard forward.

- Click a quota row to view its usage history. The time selector changes the chart lookback (`Last hour`, `Last 24 hours`, or `Last 48 hours`). Forecasts always use a 48-hour sliding window.
- **Refresh local data** rescans local files. The local scan time is independent of the providers' observation times.
- Close or minimize to hide the window. Click the tray icon to restore it. Right-click for **Open dashboard**, **Refresh local data** or **Exit**. The tooltip summarizes the highest recent usage for each provider.
- Windows sign-in startup is opt-in. It registers the current executable with `--tray` in the current user's Run key.
- **Data sources** shows the capture status and local paths. It can enable or disable Antigravity capture and clear both histories. Use one signed-in profile per provider. Clear history when switching accounts to keep previous readings out of new forecasts.
- **Session context** shows the last reported context-window fullness for top-level interactive Codex and Antigravity sessions so you can see when to run `/compact`.

## How readings arrive

**Codex** writes account quota events into the JSONL files under `%CODEX_HOME%\sessions` or `%USERPROFILE%\.codex\sessions`. The monitor checks the tails of up to 160 recently modified files, watches for new writes including older resumed sessions, and reconciles the directory periodically. It reads up to 512 KiB per changed file per pass. This bounds startup work and can leave gaps in older history. Quota percentages are account observations and are never added across conversations. For interactive sessions (excluding spawned subagents and headless `codex exec` runs), the monitor also reads `turn_context` (`model`, `effort`) and `token_count.info.last_token_usage` / `model_context_window` to display current context fullness. The parser discards unrelated lines.

**Antigravity** calls `bin\capture\QuotaCapture.exe` through its [custom status line](https://antigravity.google/docs/cli/statusline/) in normal interactive CLI sessions. The helper reads standard input, keeps the reported quota bucket IDs, balances, reset times and disabled flags in `antigravity.json`, and keeps sanitized active session context metadata (hashed conversation ID, workspace folder leaf name, active model, context fill percentage/tokens, and activity state) in `antigravity-sessions.json` without storing prompts, titles, email addresses, or full paths. It returns no terminal text, and the built-in display remains enabled. Duplicate snapshots or terminal redraws do not advance observation timestamps. Existing CLI processes may retain the previous configuration until the next ordinary launch. Other surfaces and headless jobs may not invoke this hook.

The **Data sources** toggle manages only the monitor's `statusLine` entry in `%USERPROFILE%\.gemini\antigravity-cli\settings.json`. It leaves an existing custom command alone. **Disable capture before moving or deleting the program folder**, then enable it again from the new location. Exit from the tray stops the dashboard. The helper remains available to the CLI until the integration is disabled.

**Background quota checks** are optional and independent of the status line. While enabled, the running monitor launches the installed `%LOCALAPPDATA%\agy\bin\agy.exe usage --json` without a visible console. This [quota command](https://antigravity.google/docs/cli/commands/usage/) contacts Google using your existing CLI sign-in. There is no prompt or fallback to a model command.

- While enabled, the monitor checks once immediately at application start and then once every hour (including while minimized to the tray). If no readings exist from the past 5 days (for example on first setup, after clearing history, or after discarding >5-day-old data), it makes a one-hour exception and checks every 10 minutes for 1 hour before returning to the normal hourly schedule.
- Checks time out after 25 seconds. The monitor accepts successful quota responses only when they explicitly report zero model turns and zero token use. If a successful command returns ambiguous or nonzero counters, the monitor pauses automatic checks. Disabling checks in **Data sources** or exiting the app stops further background requests.
- If both automatic sources are unavailable, choose **Data sources → Import Antigravity quota JSON** to read a saved `agy usage --json` report. The importer uses the file's last modified time as the observation time, so use the original, unedited export. It stores quota fields only.

## Reading the estimates

- **pp/h** means percentage points per hour. Count-based limits use units per hour.
- **Dual pace meter** compares two aligned bars against the same **Sustainable now** center mark (`1×` = remaining allowance divided by time left to reset, scale up to `2×`):
  - **Live pace** (top bar) shows your current short-term burn rate (`HOURLY PACE`, decaying smoothly during multi-hour idle stretches) in a calm tint, since active coding bursts naturally exceed average sustainable pace.
  - **Forecast pace** (bottom bar) shows the effective non-linear hourly burn rate to reset (`Burn(H) / H` from the 48-hour Boost / Stale model) alongside the non-linear **Next 1h** and **Reset** projections, turning warning orange only when projected to exhaust quota before reset.
- **Est. at reset** (`% used`, or units `left` for count-based limits) uses a **48-hour sliding window** and a two-state **Boost / Stale** model (`U_reset = U_now + r_avg * H + (r_now - r_avg) * tau * (1 - e^(-H / tau))`, `tau = 1.2h`) rather than pure linear extrapolation. Active bursts add short-term momentum without projecting peak sprint speed across an entire week, and idle gaps or window resets do not erase past usage.
- **Est. full** solves the same Boost / Stale curve for when usage would reach 100% before reset.
- **Gemini weekly** can receive conflicting balances from different terminals for the same reset time. A change of 5 percentage points or more waits for a direct quota report or two distinct new readings within 5 points of each other over two hours. Hover over a row marked **Conflicting reading** to see the pending value. A confirmed drop updates the balance while preserving previously measured consumption in the 48-hour pace. A new reset time takes effect immediately. This check uses local history and adds no requests.
- Quota history is stored under `%LOCALAPPDATA%\SubscriptionsMonitor` and retained for **5 days** at one observation per minute per bucket. Readings older than 5 days are discarded completely; until at least ~10 minutes of fresh data are collected, forecasts display **Need new data to calculate predictions**. While the dashboard is off, the Antigravity helper retains only the latest changed snapshot. The dashboard never copies chat text or raw status-line input into its history.

## Session context

- Tracks each top-level interactive conversation (`conversation_id` / `session_id`) rather than grouping globally by model name, so separate open terminals keep independent context meters while Antigravity **Orchestrator** planner/executor handoffs stay unified under one row.
- Spawned subagents and headless `codex exec` jobs are excluded from the context list (while their Codex rate-limit headers still feed account quota history).
- Compaction hints follow three tiers: **Healthy** (`< 60%`), **Consider `/compact`** (`60%–79%`), and **Compact recommended** (`>= 80%`).
- Sessions stay visible when idle, closed or sharing a workspace. Click **×** to hide one. Choose **Show hidden sessions** and **Restore** to bring it back. Hidden rows continue to receive readings and are excluded from the tray peak.
- The monitor checks local data every 8 seconds when visible and every 25 seconds in the tray. No terminal focus, input, model requests or extra quota checks are needed. **Last reading** shows the age of the last reported observation. Hover for its timestamp. If the CLI produces no new measurement, the previous value remains. Idle does not confirm that a terminal is still open.
- The latest sanitized reading and visibility for each known session are saved in `%LOCALAPPDATA%\SubscriptionsMonitor\session-contexts.json` across restarts, independently of the five-day quota history. Antigravity capture also retains its latest readings while the monitor is off. **Clear usage history** resets both providers' stored sessions and visibility settings along with quota history.
- Click a session row to focus its terminal when available (Windows Terminal, classic console hosts and persistent `pterm` sessions on `PATH`).
- During an update, launching with `--resume-schedule` keeps the existing optional quota check schedule without an extra startup check. Normal launches retain the startup check.

## Build, test and shortcuts

Requires Windows and the .NET 8 Desktop Runtime. Building requires the .NET 8 SDK. Exit the running monitor from the tray before republishing.

```powershell
.\build.ps1
.\test.ps1
.\install-shortcut.ps1
```

The last command optionally creates Desktop and Start Menu shortcuts. Run `dotnet run --project tests -c Release -- --visibility` for an additional offscreen hide and restore test. The offline checks use synthetic files, a temporary settings file and separate helper fixtures. They do not launch either provider. No sibling project, Python installation, separate daemon or administrative permission is required at runtime.

## Validation on 26 December 2026

An idle Antigravity CLI 1.6.4 startup supplied four quota buckets without a submitted prompt. The startup log showed two quota refreshes and three credit checks, matching comparable prior launches without the integration. No model turn was observed. This comparison covers that client version and startup, and cannot establish how future client versions will behave. The helper itself has no provider or network code.

The published dashboard displayed the local Codex window and all four Antigravity buckets. The five-hour Gemini window expired during validation and switched to waiting for a new reading. The tray process remained active after closing the window, and a second launch restored that instance.
