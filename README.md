# TrainDeck

TrainDeck turns an Android tablet into a touchscreen cab controller, button box,
and driving deck for Train Sim World and other train simulators.

It has two parts:

- `android/`: native Android tablet app with cab levers, a configurable button deck, throttle readouts, and an emergency-brake gate.
- `windows/TrainDeck.BridgeApp/`: Windows companion app that receives tablet input over UDP and routes cab controls to Train Sim World, Open Rails, or openBVE.
- `windows/TrainDeck.OpenBvePlugin/`: official openBVE input-device plugin used for direct controls and train identity/telemetry.

TrainDeck is an unofficial community project. It is not affiliated with or endorsed by Dovetail Games.

> **Enjoying TrainDeck? Tell me what you'd like next.**
> If there's a feature, a locomotive or an improvement you'd like to see, please
> reach out. [Request a feature](https://github.com/ShaneioCantrai/TrainDeck/issues/new?template=feature_request.yml)
> or [start a discussion](https://github.com/ShaneioCantrai/TrainDeck/discussions/categories/ideas).
> No GitHub account? Email [traindeck@maplevibe.ca](mailto:traindeck@maplevibe.ca).
> I can't promise everything, but I'd like to hear it.

## Current Status

TrainDeck supports Train Sim World 6, Open Rails 1.6+, and openBVE 1.14. TSW 5/7 Steam launch and Steam/Epic key discovery are available for testing on the 0.4 foundation branch; live TSW 7 cab-control acceptance remains pending. TSW remains the reference adapter; openBVE 1.14 has also passed local H4/H5 identity-switching acceptance. Open Rails support is new in 0.3.0 and should be treated as simulator/content-specific until it passes acceptance against a local installation.

See `docs/architecture-roadmap.md` for the broader plan to keep TrainDeck usable
as a portable train-sim control surface with separate game adapters.

The preferred control path is:

```text
Android tablet -> UDP 47331 -> TrainDeck Bridge -> active simulator adapter -> cab controls
```

Keyboard output remains as a fallback for mapped buttons and for sessions where the TSW API is unavailable.

## Features

- Android tablet cab deck with six levers and 24 buttons.
- Automatic cab detection and instant switching to that locomotive's saved four-page deck.
- Independent Driver, Conductor, Engineer, and Easy layouts for every detected train class.
- Direct TSW HTTP API and Open Rails web API control for supported cab controls.
- Direct openBVE notch/button control through the packaged official input-device plugin.
- Foreground-aware simulator selection: a background game cannot steal the active deck.
- Ordered API writes with axis coalescing, serialized button macros, and per-cab capability discovery.
- Combined throttle/brake readout: `Emergency`, `Brake %`, `N`, and `Power %`.
- Hold-to-enter emergency brake gate on the combined throttle.
- TSW API launch-option helper for Steam installs.
- Cab snapshot tool for discovering loaded train controls.
- Run recorder for driving traces that can be analyzed for mapping and assist tuning.
- Editable button labels and command IDs on the tablet.
- One-time pairing, authenticated/replay-protected control traffic, and a token-protected live game view.
- JSON keyboard profile on Windows.

## Quick Start

Download the current tester release from:

```text
https://github.com/ShaneioCantrai/TrainDeck/releases
```

1. Download `TrainDeckBridgeSetup-*-win-x64.exe` and `TrainDeck-android-*-debug.apk` from the release assets.
2. Install and start TrainDeck Bridge on Windows.
3. TrainDeck Bridge ensures Steam's TSW launch options include `-HTTPAPI` while
   preserving any existing options. The **Enable TSW API** button can retry it.
4. Restart Train Sim World from Steam if it was already running.
5. Install and open TrainDeck on the Android tablet.
6. Tap the bridge address in the tablet header and set it to the Windows bridge address shown in the bridge app.
7. Enter the eight-digit pairing code shown in the Windows bridge, then connect. The tablet and bridge remember their per-device secret.
8. Load into a drivable cab. The bridge selects a foreground ready simulator and swaps to that train's saved deck.
9. Confirm the bridge status names the active simulator and vehicle.

### Open Rails

Open Rails 1.6+ exposes its built-in local web API on `127.0.0.1:2150`. Start a driveable activity; TrainDeck discovers the available cab-control schema and publishes a stable Open Rails deck key. Loading/menus do not replace the current tablet layout.

### openBVE

Click **Install openBVE Plugin** in TrainDeck Bridge, approve the Windows elevation prompt, then enable **TrainDeck** once under openBVE's input-device options. The plugin is local-only and releases held input if the bridge disconnects. Load a train to publish its `openbve.train.<sha256>` identity; if exact train identity cannot be read, the bridge deliberately retains the previous deck.

## Feedback And Tester Reports

Please use GitHub Issues for bug reports, feature requests, compatibility notes,
and locomotive profile observations:

```text
https://github.com/ShaneioCantrai/TrainDeck/issues
```

Useful tester reports include the Train Sim World version, route, locomotive,
what worked, what did not, and any bridge log or cab snapshot details requested
by Maple Vibe Inc.

For general questions, comments, setup discussion, and tester notes that are not
ready to become an issue, use GitHub Discussions:

```text
https://github.com/ShaneioCantrai/TrainDeck/discussions
```

## Build Android

Install the Android SDK and ensure `ANDROID_HOME` is set, or use the default SDK location under `%LOCALAPPDATA%\Android\Sdk`.

From `android/`:

```powershell
gradle :app:assembleDebug
```

Install to a connected tablet:

```powershell
..\scripts\install-android.ps1
```

Wireless ADB helper:

```powershell
..\scripts\enable-wireless-adb.ps1
```

## Build Windows Bridge

Install the .NET SDK that supports the target framework in `windows/TrainDeck.BridgeApp/TrainDeck.BridgeApp.csproj`.

From the repo root:

```powershell
dotnet build .\windows\TrainDeck.BridgeApp\TrainDeck.BridgeApp.csproj
dotnet run --project .\windows\TrainDeck.BridgeApp\TrainDeck.BridgeApp.csproj
```

Publish a Windows build:

```powershell
dotnet publish .\windows\TrainDeck.BridgeApp\TrainDeck.BridgeApp.csproj -c Release -r win-x64 --self-contained false -o .\dist\TrainDeckBridge
```

## Build Release Artifacts

TrainDeck release artifacts are built locally into `dist\release\packages`.
The Windows bridge installer uses Inno Setup 6.

```powershell
.\scripts\build-release.ps1 -Version 0.3.0
```

The release package includes:

- `TrainDeckBridgeSetup-*-win-x64.exe`: Windows installer for TrainDeck Bridge.
- `TrainDeckBridge-*-win-x64.zip`: portable Windows bridge folder.
- `TrainDeck-android-*-debug.apk`: Android tablet app for sideload testing.
- `SHA256SUMS.txt`: checksums for the release artifacts.

The Windows artifacts also contain `plugins\openbve\TrainDeck.OpenBvePlugin.dll`; they deliberately do not package or replace openBVE's own `OpenBveApi.dll`.

## TSW HTTP API

TrainDeck Bridge discovers installed Steam versions 5, 6 and 7 from Steam library manifests. It selects the currently running identified Steam version or the newest installed version when no game is running. It does not modify an ambiguous Steam user configuration or a different version when Epic/unknown TSW is running. Alternatively, add `-HTTPAPI` manually in your chosen game's launcher. TSW must be restarted after this option is set.

For unattended setup or repair, the bridge also exposes the same idempotent
operation without opening its UI:

```powershell
& '.\TrainDeck.BridgeApp.exe' --ensure-tsw-api
```

The bridge selects the existing `CommAPIKey.txt` from the running version/store's Documents/My Games configuration (including EGS roots). It rejects conflicting keys instead of guessing, never overwrites an existing key, and creates an initial key only for one unambiguous existing Saved directory of a known running version. It sends the key only to the local game via the `DTGCommKey` header.

On connection, TrainDeck reads `/info` to identify the running game, build, API version, and game instance. It discovers writable cab controls from `/list/CurrentDrivableActor`, caches those capabilities for the current actor/cab/build/session, and invalidates the cache when that context changes.

Tablet commands use an authenticated session with monotonic sequence numbers. Sessions expire after inactivity and immediately revoke their game-view capability token; the protocol details and migration notes are in `docs/protocol.md`.

### Read-only API acceptance catalog

With the selected game running and `-HTTPAPI` enabled, capture a bounded local
endpoint inventory without issuing any writes:

```powershell
.\scripts\catalog-tsw-api.ps1 -GameVersion 7 -Store Steam
```

Use `-Store Epic` for an Epic install. The script does not output the API key or
raw player/route data. See [0.4 foundation acceptance](docs/0.4-foundation-acceptance.md)
for the current verification gates.

## Run Recorder

When the bridge is connected to the TSW HTTP API, the tablet assist panel shows
`START RUN RECORDING`. You can also press `Start Recording` in the Windows
bridge. Start recording before driving a scenario segment, then stop it when
done. The bridge writes CSV traces under:

```text
%APPDATA%\TrainDeck\runs\
```

The trace includes speed, derived acceleration, current and next speed limits,
signal/gradient hints, cab handle state, brake/interlock hints, and TrainDeck
assist state. To summarize the latest run for mapping and training review:

```powershell
.\scripts\analyze-run.ps1
```

To analyze a specific trace:

```powershell
.\scripts\analyze-run.ps1 -Path "$env:APPDATA\TrainDeck\runs\traindeck-run-YYYYMMDD-HHMMSS.csv"
```

## Profiles

The Windows keyboard fallback profile is stored under the user's roaming app data:

```text
%APPDATA%\TrainDeck\profiles\default.keyboard.json
```

Tablet button labels, command IDs, button order, and active page are stored in
Android app preferences. Long-press a tablet button to edit it.

When the TSW API detects a drivable actor, the bridge sends the tablet a stable
identity for that exact train class. The tablet then saves and restores a
separate four-page deck for that class automatically. The front and rear cab of
the same train class share a layout; genuinely different train classes do not,
even when they currently use the same generic Windows control mapping.

On the first run of this version, the existing global tablet deck is preserved
and becomes the starting template for newly detected cabs. Existing edits are
not cleared. If cab identity is temporarily unavailable while TSW loads or the
bridge disconnects, TrainDeck retains the current deck rather than replacing it
with a blank or generic layout.

## License

Proprietary. Copyright (c) 2026 Maple Vibe Inc. All rights reserved.

The source code is published for visibility and project coordination only. See
`LICENSE` and `CONTRIBUTING.md` before copying, redistributing, modifying, or
submitting code.
