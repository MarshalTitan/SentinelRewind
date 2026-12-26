# Sentinel Rewind

Sentinel Rewind records a bounded, local timeline for troubleshooting in Dalamud. You can inspect the last few minutes, freeze an issue and explicitly save a shareable report. Rewind runs independently of Sentinel Hub and never issues gameplay commands.

## 0.6.0.0 · Leves and Workshop diagnostics

Keep **Recording → Sentinel events** enabled. Open **Capture → Report Issue** after a problem and choose **Copy automation report** to copy the last observed steps, known plugin versions, suspected issue, recovery count and up to 32 recent transitions. The button appears when the frozen capture has Leves or Workshop evidence. No screenshot, coordinates, item or NPC names, provider messages, queue labels or character identifiers enter this clipboard report. It stays local until you share it.

Rewind observes the read-only Leves Live and Workshop Production channels once per second while recording. It recognizes unverified NPCs, acceptance retries, unresolved dialogue and deliveries, item mismatches, missing ingredients, possible intermediate production stalls, synthesis quality and progress problems, navigation ownership conflicts, inventory capacity, recovery loops, missing rewards and inconsistent allowance charges. Separate acceptance and delivery counts keep triple and six-order hand-ins distinct from spending. The regular navigation and synthesis detectors still run when the newer channels are unavailable.

Review **Recording → Automatic bookmarks** to adjust Levequest delivery and Production orders, delay and repeat thresholds. Old default masks include the new bookmarks. Custom choices are retained. A stall is a reason to inspect the timeline, not proof of a game failure. Pauses, unavailable samples and loading interrupt the stall clock. Diagnostic state is bounded to the last observation per provider and the existing rolling timeline. No background files are created. Supervised testing is still needed for actual game timing, add-on layouts and provider handoffs.

## 0.5.0.1 · MappingTheRealm dependency card

During recording with plugin monitoring enabled, **Dependencies** offers the Puni.sh repository only when Dalamud confirms MappingTheRealm is missing. Installed copies show **Open Settings** and guidance if you need to update or enable the plugin. A paused recording still shows the last scan without live controls.

## 0.5.0.0 · MappingTheRealm diagnostics

Keep **Recording → Sentinel events** enabled to include movement events from participating plugins. After a failed route, use **/srewind capture 5 → Capture → Copy navigation report**. The button appears when a capture includes navigation events. The report shows the last 64 transitions with relative timing, plugin, workflow category, MTR and IPC versions, readiness, movement mode, ownership, approximate distance, retry count and recognized reasons. Unrecognized errors have a generic label.

The recording includes requests, changed destinations, mesh status, path failures, stalls and loops, mount and landing problems, recovery attempts, cancellations and competing owners. Review the travel timeline, issue summary and local ZIP preview. The dedicated navigation report excludes coordinates, raw workflow or destination text, chat and names. The wider ZIP can include separate game positions and any screenshot you approved.

This integration requires neither Hub nor a navigation provider to use Rewind. Get [MappingTheRealm 2.0+](https://github.com/PunishXIV/MappingTheRealm) for travel through the Puni.sh repository at https://love.puni.sh/ment.json. Use the owning Sentinel plugin or Hub for route control. Rewind observes only.

Recording uses the existing memory and retention limits. The event listener accepts at most 48 calls per second and coalesces duplicate observations for 750 ms per sender. No new background file writes or navigation polling are required. Automated coverage exercises the event projection, retention, privacy and report generation. Confirm a real handoff and travel failure in a live client.

## Getting started

1. In Dalamud Settings, open Experimental → Custom Plugin Repositories and add the [Sentinel catalog](https://raw.githubusercontent.com/MarshalTitan/Sentinel/main/repo.json).
2. Open `/xlplugins`, install **Sentinel Rewind** and enter `/srewind`.
3. In **Recording**, choose how long to retain events and which sources to monitor. The initial retention is 30 minutes. In **Appearance**, adjust the text size, opacity and theme. New installations start with Modern 3 Obsidian. Modern 2 remains available.
4. After an incident, click **Report Issue** or enter `/srewind capture 5`. The number selects the preceding minutes. Available durations are 1, 5, 10, 15 and 30, up to your retention limit. Omitting the number uses your selected range. The initial capture duration is five minutes.
5. Review the frozen report in **Capture**. Use **Next** and **Previous** to inspect all pages. If you need an image, choose **Preview screenshot**, inspect the timeline and enable **Include this screenshot in the ZIP**. Every new capture starts without approval.
6. Choose **Export ZIP**. When it finishes, **Copy folder path** copies the location of the local Captures folder inside Rewind's plugin configuration directory. Inspect the ZIP before sharing it yourself. **Discard** releases the preview. No file is created by the capture command, Hub shortcut or screenshot preview.

## Reviewing combat

Use **Visual Timeline** to inspect local actions from left to right, with time markers above them. Click a tick, an action icon or an event row for details and the last sampled resources and statuses. The graphs show HP and MP percentages, average FPS, peak frame time and instant action response delay. Each series has its own scale. Gaps indicate missing samples. Dense sections retain local minima for HP, MP and FPS and maxima for times. The event list below the graphs preserves the full sequence in reverse chronological order.

**Zoom +** and **Zoom −** adjust the window from 10 seconds to your retention limit. **Earlier** and **Later** scroll through time. **All time** shows the full window. **Live** returns to the most recent minute. Category filters combine matching events. Select **All** to clear them. Resource graphs remain visible for context. **Detailed Events** expands the event list. **Raw Data** displays the recorded fields for the selected event. **Open frozen timeline** in Capture lets you inspect a snapshot after the live window advances. Display filters do not affect exported data.

The **Marked** filter and star buttons navigate incidents. In Recording you can turn each kind on or off for future events. Automatic marks include deaths, wipes, navigation failures, workflow errors and reported unexpected stops. By default, three matching rejections within 30 seconds produce a single bookmark. Frame drops include a peak of at least 150 ms, an average of at least 50 ms or a 75% rise in average frame time. Latency spikes include response times of at least 300 ms or twice the running baseline with an increase of at least 80 ms. Marks expire with their events.

The Enemy filter covers a hostile selected target and optionally up to 32 nearby hostile NPCs within 45 yalms, sampled every 200 ms while in combat outside PvP. Disable **Nearby enemy casts** to restrict this to the selected target. Disappearing NPCs are discarded without an end event. Rewind flags a possible interruption when the sampled bar ends more than 350 ms before the expected remaining duration. It records movement during local casts separately and never assumes movement caused a cancellation. Direct incoming effect amounts reflect the local player’s portion only. Total action effects can include additional targets. Status lists depend on available samples within retention. A status already active when the recording starts may have an unknown start time. Brief transitions can be missed.

Action latency uses instant local skills with matching request and effect sequence, action and timing. No raw sequence values are stored in history or exported. The displayed delay includes client processing and does not measure network ping alone. There are no network probes. Disabling action latency stops new measurements. Missing observers, unsupported skills or unmatched responses leave a gap.

## Recording and privacy

The rolling queue holds at most 32,768 events. Older events expire even while recording is paused. A shorter retention setting removes older entries immediately. Disabling a source stops future collection from that source. **Actions and statuses** and **Record XYZ coordinates** start enabled and require **Game activity**. Clear prior data before creating a report without those details. The **Clear memory** action also removes the frozen preview. Logout and plugin unload clear session data. These actions leave previously exported ZIPs on disk.

| Source | What enters the timeline | Limits |
| --- | --- | --- |
| Game | Territory, map, duty, job, level, HP, MP, CP, GP, combat, death and revival. Movement, mount, jump and hard target changes, target distance and session aliases. Duty start, wipe, restart and completion. | The 100 ms sampling interval can miss brief transitions. A jump stall means the jumping state persisted without observed motion for over 1.5 seconds. It does not establish a cause. |
| Duty windows | Visibility changes for `AOZContentBriefing`, `AOZContentResult` and `ContentsFinderConfirm` | Reads only a visible flag. A hidden window alone does not prove that a stage completed. |
| Actions and statuses | Local requests, selected target and local cast bars, action effects for the player and selected target, direct incoming effects, and local status changes. Names come from game sheets. | A submitted request was accepted by the client. A confirmed action means an effect was observed, including instant actions and off-global-cooldown abilities. Auto-attacks, queues and multi-hit actions can produce different totals. An ended cast can have been cancelled. |
| Coordinates | In-game XYZ position, facing direction and sampled movement speed | Captures the current position on entry and twice per second while moving, with the latest sample attached to related events. Disabling coordinates retains zone, map, duty, movement and distance information. |
| Sentinel events | Known source and event codes for decisions, queues, travel, navigation, failures and recovery across participating plugins | Depends on the installed plugin and its instrumentation. Events are local diagnostics, not authenticated evidence. Rewind cannot reconstruct unreported decisions. |
| Frame timing | Count, mean and peak framework update intervals and counts at or above 100 ms, batched over five seconds | Each batch is timestamped at completion. Capture flushes the current batch. A slow interval can include game loading and does not identify a cause. |
| Plugin availability | Version and load state for known Sentinel plugins including Workshop and Azure, and selected providers, plus transitions | Initial scan, plugin changes and a one-minute refresh. The Dependencies page shows loaded plugins in emerald. Inactive and missing plugins are optional to Rewind and stay neutral. Check readiness in the individual plugin. While paused the last scan is shown. |

Rewind uses optional read-only action observers for requests, ground requests and effect receipts. They forward game calls unchanged. The timeline and report show which observers are available. Sampled cast bars remain available if callbacks cannot be attached, so instant actions can be missed in that case. Up to 512 action observations wait for the next sample. Drops are reported. Damage and healing totals describe observed effects before any adjustments for overheal or overkill.

Incoming Sentinel events use SentinelCore's process-local `Sentinel.SentinelCore.Signal.v1` integer channel. Only state codes below 256, queue length, upcoming window minutes, territory row and slow-frame duration can carry numeric values into an external event record. The recorder excludes free-form text, raw logs, character and target names, chat, account information, credentials, world names, file paths and raw actor identifiers. Target labels such as Player 1 and Target 1 are session aliases. Coordinates enter the history only when enabled. No settings files from other plugins are read. Times, locations, installed versions and event sequences can still reveal play patterns. Review them before sharing.

When available, Hub can read warning counts and recording state through `Sentinel.SentinelRewind.Summary.v1` and request a frozen preview through `Sentinel.SentinelRewind.Capture.v1`. Hub, Azure and hunting history can request a timeline jump through `SentinelRewind.Focus.v1` with a UTC Unix millisecond timestamp. A true result means a matching retained death within two seconds or gameplay or workflow evidence within 1.5 seconds was found and queued. On the next framework update Rewind rechecks that evidence and opens the timeline. Missing, expired and future timestamps return false. A focus request never replaces a pending report or creates a new capture. This searches live memory and the current frozen preview only. Logout clears both. No endpoint exports a file. There are no remote uploads or telemetry.

## ZIP contents

| File | Contents |
| --- | --- |
| `report.txt` | Local clock with milliseconds, time relative to capture end, events, gameplay counts, issue summary and capacity evictions since reset |
| `events.json` | Structured timestamps, source labels, action codes, severity and approved numeric data |
| `gameplay.json` | UTC and relative times, areas, jobs, pseudonymous actions, game-sheet row numbers, effects, movement, statuses and optional positions |
| `diagnostics.json` | Schema 3, relative workflow events and bookmarks, game and Dalamud versions, client language, local UTC offset, available action observers, gameplay counts, recording preferences, selected minutes, plugin and Core versions, known dependency states, error totals and performance summaries |
| `timeline.png` | Optional screenshot of the sanitized Rewind timeline panel showing up to five recent captured events |

The screenshot comes from an isolated ImGui draw list. It never reads the game viewport, chat, desktop or other windows. It requires a working Dalamud texture provider and PNG encoder. The text and JSON reports remain available if imaging fails.

## Development and in-game checks

Use .NET 10 and Dalamud API 15 development files. Build with `dotnet build -c Release` and run the test console with `dotnet run --project tests/Tests.csproj -c Release`. The tests exercise retention boundaries, concurrent writers, input validation, privacy filters, frozen reports, ZIP contents, source preferences and command handling. The populated demonstration fixture lives in the test project only.

For a two-person check, have one player run a normal session with a participating Sentinel plugin while the second monitors their own Rewind timeline. Compare a known event such as a territory change, a mount or a reported navigation failure. Freeze the same range on both clients. Verify each report contains only that client's observations, check that an unapproved image is absent, and repeat with a reviewed screenshot. Test pause, reload, logout, all built-in themes and independent use with Hub disabled. A report from one client never appears automatically on the other.

## Report Issue and compare attempts · 0.4.0.3

Choose **Report Issue** or use `/srewind report`. Inspect the suspected issue, local effect and rejection, recent steps, dependencies and measured timings. The summary distinguishes observations from causes. Open the affected plugin when supported, select **Show incident**, copy either summary or explicitly export a local ZIP. Screenshots still require review. Nothing is sent automatically.

Other plugins may request one local report while logged in. Requests made while drawing the UI are handled on the next framework update. Duplicate requests cannot replace a pending request. Changing characters, clearing the recording or unloading cancels a pending request. A report never changes recording settings, shares statistics, captures an image or exports a file. Each new capture requires fresh screenshot approval.

Use **Recording** to set the repeat count, repeat window and stall delay. Wipes use 20 repeat windows, long loads and unchanged crafting use twice the stall delay, and dependency waits use three times the delay. Queueing, gathering, fishing, casting, confirmations and some cutscenes suspend the relevant stall timers. A combat hint requires an effect feed and targetable NPC. Encounter downtime, deliberate farming or repeated vendor visits can still resemble problems. NPC checks observe reopened dialogues with a selected event NPC. Navigation needs workflow or navigation signals. Synthesis requires a compatible Workshop production reading. Only allowlisted phase labels and measured counters enter the workflow report.

Choose a capture range containing both attempts. A success and failure for the same duty or matching workflow from one provider in the recording produce a comparison of timing, movement starts, action rows and possible interruptions. Workflow comparisons require matching task labels and skip ambiguous sessions involving different tasks. Identical labels can describe different orders. Only the client compares those labels. Reports omit label contents and comparison tokens. The optional **Share duty action rows and observed totals via local IPC** setting allows local plugins to request a bounded time range with the game open outside PvP. It defaults off. Enabling it makes those metrics available to other installed plugins. Missing amounts remain unknown. Keep it off to restrict analysis to Rewind.
