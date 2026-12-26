# Global Subscriptions Monitor

A standalone Windows tray dashboard for Codex and Antigravity CLI. It reads existing local quota data by default. Optional background checks use Antigravity's dedicated quota command. The monitor never submits a prompt or reads account credentials.

## License and commercial use

This project is available under the [PolyForm Noncommercial License 1.0.0](LICENSE). For commercial use outside the license's permitted purposes, obtain separate written permission from [@ginxy](https://github.com/ginxy) before using the software. [Open a commercial licensing request](https://github.com/ginxy/subscriptions-monitor/issues/new?title=Commercial%20licensing%20request) to get in touch. Issues are public, so leave out confidential details.

## First launch

On Windows, install the .NET 8 SDK and clone or download this repository. Double-click **Start Subscriptions Monitor.cmd** to build and launch the app. Codex detection is automatic. For Antigravity, open **Data sources** and choose **Enable status-line capture** for interactive use or **Enable background quota checks** for headless jobs. Both can be enabled together.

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

**Background quota checks** are optional and independent of the status line. While enabled, the running monitor launches the installed `%LOCALAPPDATA%\agy\bin\agy.exe usage --json` without a visible console. This [quota command](https://antigravity.google/docs/cli/commands/usage/) contacts Google using your existing CLI sign-in. There is no prompt or fallback to a model command.

- The monitor checks on first enablement, while the dashboard is open, during recent CLI activity and after known resets. The tray app uses timestamps of the local status-line marker and Antigravity's last-conversations cache to detect activity within 15 minutes. It skips idle checks and persists a 10-minute minimum interval between attempts across restarts.
- Checks time out after 25 seconds. The monitor accepts successful quota responses only when they explicitly report zero model turns and zero token use. If a successful command returns ambiguous or nonzero counters, the monitor pauses automatic checks. Disabling checks in **Data sources** or exiting the app stops further background requests.
- If both automatic sources are unavailable, choose **Data sources → Import Antigravity quota JSON** to read a saved `agy usage --json` report. The importer uses the file's last modified time as the observation time, so use the original, unedited export. It stores quota fields only.

## Reading the estimates

- **pp/h** means percentage points per hour. A move from 42% used to 48% in one hour gives 6 pp/h. With six hours still available at the latest reading, the projected usage is 84% at reset. Count-based limits use units per hour.
- **Measured pace** uses observations at least one minute apart. A flat reading shows zero measurable change, which can also happen when the provider rounds usage. **Sustainable now** divides the last reported remaining allowance by the time left now. The center mark on the meter represents that budget. The fill shows the measured pace up to twice the budget, and the label gives the ratio.
- **Est. full** shows when the current pace would use up the allowance before reset. Forecasts assume the observed pace continues from the last reading, including over long weekly windows. Idle time, bursty work and rounded percentages can change the outcome substantially.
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
