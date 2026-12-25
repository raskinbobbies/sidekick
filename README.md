# Sidekick for Windows

[![CI](https://github.com/raskinbobbies/sidekick/actions/workflows/ci.yml/badge.svg)](https://github.com/raskinbobbies/sidekick/actions/workflows/ci.yml)
[![License MIT](https://img.shields.io/badge/license-MIT-green)](LICENSE)

Sidekick is an independent Windows overlay for [T3 Code](https://t3.codes/). Check agent status, jump between conversations on another monitor and follow important updates while your game stays in front. Thread navigation and monitoring are live. The mic is a simulation. It never records audio, sends a message or approves an action.

## Get started

Build with the .NET 10 SDK on Windows x64. Run `./scripts/package.ps1` from PowerShell. Extract `artifacts/Sidekick-win-x64.zip` into a folder and launch `Sidekick.exe`. Use the .NET 10 Desktop Runtime on machines without the SDK.

Open the T3 Code desktop app, expand its sidebar and leave the window visible. Sidekick uses Windows accessibility actions on the sidebar rows. Tested against T3 Code Beta 0.1.17 with an English sidebar. A collapsed project, virtualized row, ambiguous name, different language or changed layout can make a thread unavailable. Selecting a conversation can mark it read in T3.

| Action | Result |
| --- | --- |
| F9 or right arrow on the overlay | Show the next T3 sidebar conversation. |
| F10 or left arrow on the overlay | Show the previous conversation. Both directions wrap. |
| Threads | Filter by title or project and select a row to switch directly. |
| Star | Watch up to five threads. Without pins, alerts cover sidebar threads. Pins never limit cycling. |
| Inbox | Review recent changes and jump to a conversation. |
| Quiet mode | Hide the overlay, release shortcuts and pause automatic switching. Continue collecting status changes. |

### Follow context

**Follow context** selects a thread when it needs input or approval, reports a failure or requires intervention. Ordinary completions appear in the inbox. Automatic switching pauses while you use T3, switch manually or run the mic test. Manual selections get a 20-second reading window.

To follow a discussion, copy a local T3 thread link and choose **Paste discussion link**. Sidekick checks the latest message in that source about every nine seconds via the installed T3 CLI. It follows a single local thread link, an exact thread title or an unambiguous project name in new messages. Multiple matches and hidden destinations are skipped. It does not listen to your microphone or use a language model. Select **Unlink** to stop reading the discussion.

### Monitoring and privacy

Sidekick checks the desktop sidebar about every three seconds. **Connect read-only** optionally opens a T3 OAuth grant for the local MCP server. Choose read-only to browse the catalog and refresh pinned threads even when they leave the sidebar. This session polls rather than subscribing to events. Opening a hidden thread by link requires explicit confirmation because it can activate T3.

Preferences, pin fingerprints and the linked discussion URL are stored under `%LOCALAPPDATA%\Sidekick`. The inbox, OAuth session and discussion text stay in memory. No cloud account, API key or OAuth login is needed for sidebar switching. The game helper has no access to the T3 integration.

## Overlay and mic test

Open **Sidekick.exe** on Windows x64 with .NET 10 Desktop Runtime. No installation or administrator access is required. Pick an unused function key, then select **Start overlay** and **Hide to tray**. Clicking the tray icon reopens settings. Closing the settings window with × exits. Quiet mode releases shortcuts and hides the overlay.

| Gesture | Result |
| --- | --- |
| Tap F8 or the floating mic | Start simulated listening. |
| Tap either again | Show a simulated send. A tap pair under 300 ms discards instead. |
| Escape, if enabled | Send the simulation during listening only. Windows may reserve Escape from the foreground app for this interval. |
| Small × during listening, or configured discard key | Discard. The test also expires after 30 seconds or when focus changes. |
| Drag the six dots or the floating mic | Move the entire overlay, including between displays. Release to remember the location. Dragging the mic does not toggle it. |

Use **Move** for a placement preview when the overlay is off. Turn off **Clickable microphone** for a fully click-through display with no grip. For mouse-only use set **Start and send** to None.

**Game input** supplements the normal Windows shortcut with Windows Raw Input while the overlay is active. Windows delivers keyboard packets to Sidekick in the background. The app ignores unrelated keys immediately and keeps only the toggle state and counts. It does not store typing. Turn Game input off to use only the normal Windows shortcut. Quiet mode releases both. Escape and discard still use standard shortcuts.

With Game input enabled, the voice key can trigger while holding modifiers and the game may also receive it. Choose a key you do not use in the game. The **Focus test** tab counts accepted presses by input source. A press detected by both paths counts once.

## When MapleStory runs as administrator

If both dragging and F8 fail only while the game has focus, an optional companion can handle those inputs at the same Windows privilege level as the game.

1. Keep both executables in the same folder. Start Sidekick normally, select F8 and Game input, and start the overlay.
2. With the game running, right-click Sidekick in the notification area and choose **Start MapleStory helper…**. Windows asks for approval for **Sidekick.Input.exe**. The overlay will say **Game helper on** once connected.
3. Try F9 and F10, then tap F8 twice about a second apart. Drag the six dots. Other shortcut keys, including Escape, still rely on ordinary Windows delivery.

Only the optional helper requests elevation. It polls F8, F9, F10 and the primary mouse button while the game window has focus and the overlay is active. It passes shortcut and overlay control events to Sidekick and has no T3, audio or network functions. Quiet mode pauses it. Choose **Stop MapleStory helper** in the tray to end it. It also exits when the game window or Sidekick closes. Start it manually again after restarting either app. The normal overlay needs no administrator access.

## Check focus

1. Start the overlay, open **Focus test**, and keep the Sidekick settings window in front. Hold an arrow while alternating the hotkey and floating mic. Try 20 taps spaced about a second apart. Expect ten starts and ten simulated sends, and matching arrow presses and releases after letting go. Arrow counting is limited to the settings window.
2. Try clicking the text area over another application, then the mic itself. Only the mic and discard button should consume clicks. A drag that starts outside a button should do nothing. Try the keyboard-only profile if mouse input is unreliable.
3. Run **100 overlay cycles** to exercise passive notices for one minute. The automated trial turns the interactive overlay and its keys off. A foreground change includes your own window switching. A focus fault counts activation of a Sidekick overlay. After a trial, choose Start overlay to use the keys again.
4. Once the dry run works, try your preferred display mode in the game during a break. Stop if there is missing input, a game warning, unreliable visibility or stutter. Exclusive fullscreen may hide the overlay. Try a second monitor or windowed mode.

## Compare performance

The four five-minute trials separate baseline, cards, local T3 reads, and both together. Keep the game scene and settings comparable. Use the same game performance display for each trial. Sidekick does not measure the game's frame times. Compare p99 frame times if available, with a provisional target of less than 5% increase and no repeatable hitch.

Only the two CLI trials require a thread ID. Use the bare ID of a local top-level thread. Every ten seconds Sidekick runs the installed T3 launcher with `thread show <id> --messages 0 --json`. It displays the latest status and read latency. It never requests message history. Settings are stored under `%LOCALAPPDATA%\Sidekick\controls.json`. The thread ID is not saved.

## Build and verify

From the project root using the .NET 10 SDK on Windows, run

```powershell
dotnet test Sidekick.slnx -c Release
dotnet publish src/Sidekick.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -o artifacts/Sidekick
dotnet publish helper/Sidekick.Input.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -o artifacts/Sidekick
```

Set `SIDEKICK_TEST_THREAD` to opt into the read-only CLI integration test. Launch the executable with `--check` from a writable test directory for an off-screen Windows check. It writes settings snapshots and a check report there. The check queries the overlay's own window policies and runs 100 off-screen visibility cycles. It never injects input or exercises the game.

## Contributing

Changes go through [pull requests](CONTRIBUTING.md) and Windows CI. Sidekick is [MIT licensed](LICENSE) and is unaffiliated with T3 Code or MapleStory.
