# Global Subscriptions Monitor

A standalone Windows tray dashboard for Codex and Antigravity CLI. It displays quota readings already produced by the clients. Neither the monitor nor its capture helper starts an AI client, sends prompts, runs quota commands, reads credentials or makes network requests.

## License and commercial use

This project is available under the [PolyForm Noncommercial License 1.0.0](LICENSE). For commercial use outside the license's permitted purposes, obtain separate written permission from [@ginxy](https://github.com/ginxy) before using the software. [Open a commercial licensing request](https://github.com/ginxy/subscriptions-monitor/issues/new?title=Commercial%20licensing%20request) to get in touch. Issues are public, so leave out confidential details.

## First launch

On Windows, install the .NET 8 SDK and clone or download this repository. Double-click **Start Subscriptions Monitor.cmd** to build and launch the app. For Antigravity, open **Data sources**, choose **Enable Antigravity capture**, and start your next normal interactive CLI session. Codex detection is automatic.

## Open and use

Double-click **Start Subscriptions Monitor.cmd** or run `bin\SubscriptionsMonitor.exe`. A second launch brings the existing dashboard forward.

- Click a quota row to view its usage history. The time selector changes the lookback for the chart and pace calculations across all rows.
- **Refresh local data** rescans local files. The local scan time is independent of the providers' observation times.
- Close or minimize to hide the window. Click the tray icon to restore it. Right-click for **Open dashboard**, **Refresh local data** or **Exit**. The tooltip summarizes the highest recent usage for each provider.
- Windows sign-in startup is opt-in. It registers the current executable with `--tray` in the current user's Run key.
- **Data sources** shows the capture status and local paths. It can enable or disable Antigravity capture and clear both histories. Use one signed-in profile per provider. Clear history when switching accounts to keep previous readings out of new forecasts.

## How readings arrive

**Codex** writes account quota events into the JSONL files under `%CODEX_HOME%\sessions` or `%USERPROFILE%\.codex\sessions`. The monitor checks the tails of up to 96 recently modified files, watches for new writes including older resumed sessions, and reconciles the directory periodically. It reads up to 512 KiB per changed file per pass. This bounds startup work and can leave gaps in older history. Quota percentages are account observations and are never added across conversations. The parser discards unrelated lines.

**Antigravity** calls `bin\capture\QuotaCapture.exe` through its [custom status line](https://antigravity.google/docs/cli/statusline/) in normal interactive CLI sessions. The helper reads standard input, keeps the reported bucket IDs, balances, reset times and disabled flags, and returns no terminal text. The built-in display remains enabled. Duplicate snapshots do not advance the observation time. Existing CLI processes may retain the previous configuration until the next ordinary launch. Other surfaces and headless jobs may not invoke this hook.

The **Data sources** toggle manages only the monitor's `statusLine` entry in `%USERPROFILE%\.gemini\antigravity-cli\settings.json`. It leaves an existing custom command alone. **Disable capture before moving or deleting the program folder**, then enable it again from the new location. Exit from the tray stops the dashboard. The helper remains available to the CLI until the integration is disabled.

## Reading the estimates

- **pp/h** means percentage points per hour. A move from 42% used to 48% in one hour gives 6 pp/h. With six hours still available at the latest reading, the projected usage is 84% at reset. Count-based limits use units per hour.
- **Sustainable pace** divides the remaining allowance by time left at the observation. **Est. full** shows when the current pace would use up the allowance before reset. Forecasts assume the observed pace continues, including over long weekly windows. Idle time, bursty work and rounded percentages can change the outcome substantially.
- Estimates need at least 15 minutes of observations in a consistent window. A downward correction restarts the interval. Unknown reset times, insufficient data and no measurable change suppress the projection. After an hour without a new observation, the app marks the reading as last known and pauses projections. After a reset it waits for confirmation instead of displaying a guessed balance.
- Local history is stored under `%LOCALAPPDATA%\SubscriptionsMonitor`. The dashboard retains up to 30 days of quota data at one observation per minute per bucket. While the dashboard is off, the Antigravity helper retains only the latest changed snapshot. The dashboard never copies chat text or raw status-line input into its history.

## Build, test and shortcuts

Requires Windows and the .NET 8 Desktop Runtime. Building requires the .NET 8 SDK. Exit the running monitor from the tray before republishing.

```powershell
.\build.ps1
.\test.ps1
.\install-shortcut.ps1
```

The last command optionally creates Desktop and Start Menu shortcuts. The offline checks use synthetic files, a temporary settings file and separate helper fixtures. They do not launch either provider. No sibling project, Python installation, separate daemon or administrative permission is required at runtime.

## Validation on 26 December 2026

An idle Antigravity CLI 1.6.4 startup supplied four quota buckets without a submitted prompt. The startup log showed two quota refreshes and three credit checks, matching comparable prior launches without the integration. No model turn was observed. This comparison covers that client version and startup, and cannot establish how future client versions will behave. The helper itself has no provider or network code.

The published dashboard displayed the local Codex window and all four Antigravity buckets. The five-hour Gemini window expired during validation and switched to waiting for a new reading. The tray process remained active after closing the window, and a second launch restored that instance.
