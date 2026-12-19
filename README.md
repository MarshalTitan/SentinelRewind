# Sentinel Rewind

Sentinel Rewind records a bounded, local timeline for troubleshooting in Dalamud. You can inspect the last few minutes, freeze an issue and explicitly save a shareable report. Rewind runs independently of Sentinel Hub and never issues gameplay commands.

## Getting started

1. In Dalamud Settings, open Experimental → Custom Plugin Repositories and add the [Sentinel catalog](https://raw.githubusercontent.com/MarshalTitan/Sentinel/main/repo.json).
2. Open `/xlplugins`, install **Sentinel Rewind** and enter `/srewind`.
3. In **Recording**, choose how long to retain events and which sources to monitor. The initial retention is 30 minutes. In **Appearance**, adjust the text size, opacity and theme. New installations start with Modern 3 Obsidian. Modern 2 remains available.
4. After an incident, click **Capture Issue** or enter `/srewind capture 5`. The number selects the preceding minutes. Available durations are 1, 5, 10, 15 and 30, up to your retention limit. Omitting the number uses your selected range. The initial capture duration is five minutes.
5. Review the frozen report in **Capture**. Use **Next** and **Previous** to inspect all pages. If you need an image, choose **Preview screenshot**, inspect the timeline and enable **Include this screenshot in the ZIP**. Every new capture starts without approval.
6. Choose **Export ZIP**. When it finishes, **Copy folder path** copies the location of the local Captures folder inside Rewind's plugin configuration directory. Inspect the ZIP before sharing it yourself. **Discard** releases the preview. No file is created by the capture command, Hub shortcut or screenshot preview.

The live timeline uses local time, newest first. Reports use UTC, oldest first. The Travel, Issues and Frames filters affect the display only. The saved report always covers all recorded categories in the frozen window. Capturing again replaces the previous preview.

## Recording and privacy

The rolling queue holds at most 8,192 events. Older events expire even while recording is paused. A shorter retention setting removes older entries immediately. Disabling a source stops future collection from that source. The **Clear memory** action also removes the frozen preview. Logout and plugin unload clear session data. These actions leave previously exported ZIPs on disk.

| Source | What enters the timeline | Limits |
| --- | --- | --- |
| Game | Territory row numbers, Teleport and Return casts, movement starts and stops, target changes, mount, combat and unconscious state changes | Movement, cast and hard-target changes are sampled four times per second. Short events may be missed. Returning to consciousness can include respawning. A cast does not prove arrival. |
| Sentinel events | Known source and event codes for decisions, queues, travel, navigation, failures and recovery across participating plugins | Depends on the installed plugin and its instrumentation. Events are local diagnostics, not authenticated evidence. Rewind cannot reconstruct unreported decisions. |
| Frame timing | Count, mean and peak framework update intervals and counts at or above 100 ms, batched over five seconds | Each batch is timestamped at completion. Capture flushes the current batch. A slow interval can include game loading and does not identify a cause. |
| Plugin availability | Version and load state for the 16 Sentinel plugins, including Spoils, Farms and Reset, and selected providers, plus transitions | Initial scan, plugin changes and a one-minute refresh. The Dependencies page shows loaded plugins in emerald. Inactive and missing plugins are optional to Rewind and stay neutral. Check readiness in the individual plugin. While paused the last scan is shown. |

Incoming events use SentinelCore's process-local `Sentinel.SentinelCore.Signal.v1` integer channel. Only state codes below 256, queue length, upcoming window minutes, territory row and slow-frame duration can carry numeric values into an external event record. The recorder excludes free-form text, raw logs, character and target names, chat, account information, credentials, world names, file paths and coordinates. Position and target identifiers are compared transiently on the framework thread and never enter the history. No settings files from other plugins are read. Times, territory numbers, installed versions and event sequences can still reveal play patterns. Review them before sharing.

When available, Hub can read warning counts and recording state through `Sentinel.SentinelRewind.Summary.v1` and request a frozen preview through `Sentinel.SentinelRewind.Capture.v1`. Neither endpoint exports a file. There are no remote uploads or telemetry.

## ZIP contents

| File | Contents |
| --- | --- |
| `report.txt` | Chronological report, summary by issue type and capacity evictions since reset |
| `events.json` | Structured timestamps, source labels, action codes, severity and approved numeric data |
| `diagnostics.json` | Recording preferences, selected minutes, plugin and Core versions, known dependency states, error totals and performance summaries |
| `timeline.png` | Optional screenshot of the sanitized Rewind timeline panel showing up to five recent captured events |

The screenshot comes from an isolated ImGui draw list. It never reads the game viewport, chat, desktop or other windows. It requires a working Dalamud texture provider and PNG encoder. The text and JSON reports remain available if imaging fails.

## Development and in-game checks

Use .NET 10 and Dalamud API 15 development files. Build with `dotnet build -c Release` and run the test console with `dotnet run --project tests/Tests.csproj -c Release`. The tests exercise retention boundaries, concurrent writers, input validation, privacy filters, frozen reports, ZIP contents, source preferences and command handling. The populated demonstration fixture lives in the test project only.

For a two-person check, have one player run a normal session with a participating Sentinel plugin while the second monitors their own Rewind timeline. Compare a known event such as a territory change, a mount or a reported navigation failure. Freeze the same range on both clients. Verify each report contains only that client's observations, check that an unapproved image is absent, and repeat with a reviewed screenshot. Test pause, reload, logout, both themes and independent use with Hub disabled. A report from one client never appears automatically on the other.
