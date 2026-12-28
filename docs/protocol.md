# TrainDeck UDP Protocol

TrainDeck sends newline-free UTF-8 JSON datagrams to the Windows bridge.

Default port: `47331`.

## Pairing and authenticated sessions

The bridge does not accept controls from an unknown LAN sender. On first use,
start the Windows bridge and read the setup code shown in the bridge window
(also logged as `Tablet pairing code`). Enter that code in the tablet's Options dialog
and reconnect. The bridge stores a DPAPI-protected per-device secret under
`%APPDATA%\TrainDeck\pairing.dat`; the tablet keeps the matching secret in its
private preferences. The code is only a bootstrap credential and is not a
control credential.

Every subsequent hello and control datagram includes the tablet `device`,
`session`, monotonically increasing `seq`, and an HMAC-SHA256 `auth` value. The
HMAC covers the complete control envelope and the bridge rejects a wrong
sender, wrong session, invalid HMAC, duplicate/out-of-order sequence, or a
session that has been silent for 15 seconds. A reconnect hello is authenticated
with the stored device secret and receives a fresh session. Existing version-1
packets without pairing/authentication are intentionally rejected; clear the
tablet's saved bridge secret and enter the current pairing code to migrate an
older install.

Bridge-to-tablet commands, capabilities, and telemetry are authenticated in a
signed envelope: the complete inner JSON message is base64-encoded as
`payload`, and the envelope HMAC covers that payload plus its type, device,
session, and sequence. The tablet validates the bridge source address, verifies
the HMAC, then decodes and delivers only the signed inner message; it rejects
invalid or replayed messages. `pair` is the only unauthenticated response and
is accepted only for the tablet's own persisted device id and pairing code.

## Hello

```json
{
  "app": "TrainDeck",
  "version": 1,
  "type": "hello",
  "device": "Galaxy Tab"
}
```

## Button

```json
{
  "app": "TrainDeck",
  "version": 1,
  "type": "button",
  "command": "horn",
  "label": "Horn",
  "state": "down",
  "at": 17823499123
}
```

`state` is `down` or `up`.

Known high-level button commands include normal controls such as `horn`,
combo/toggle controls such as `door_left`, `door_right`, and `afb`, explicit
halves such as `afb_on` and `afb_off`, plus API-backed helper macros such as
`power_change_ctrl` and `power_change_dc` for the Class 395 power changeover
sequence.

## Axis

```json
{
  "app": "TrainDeck",
  "version": 1,
  "type": "axis",
  "control": "throttle",
  "value": 0.72,
  "at": 17823499123
}
```

Axis `value` is normalized:

- `0.0` to `1.0` for ordinary levers.
- `-1.0` to `1.0` for reverser-style controls.

## Pointer

```json
{
  "app": "TrainDeck",
  "version": 1,
  "type": "pointer",
  "action": "move",
  "dx": 12.5,
  "dy": -4.0,
  "at": 17823499123
}
```

Pointer deltas are relative mouse movement from the walk deck touchpad.
For menu navigation, the tablet may also send `action: "scroll"` with `dy` as
a relative touchpad scroll delta. Touchpad taps are sent as normal
`mouse_left` or `mouse_right` button commands.

## Bridge Commands

The Windows bridge may send UTF-8 JSON datagrams back to the tablet source port
seen in the latest tablet packet.

### Reset Axes

```json
{
  "app": "TrainDeck",
  "version": 1,
  "type": "reset_axes",
  "reason": "not connected: Response status code does not indicate success: 403.",
  "at": 17823499123
}
```

The tablet resets local lever positions to their safe defaults. For the combined
throttle, the safe default is the neutral `N` line.

### Capabilities

```json
{
  "app": "TrainDeck",
  "version": 1,
  "type": "capabilities",
  "simulatorId": "tsw",
  "simulatorName": "Train Sim World",
  "vehicleId": "RVM_Class375_C",
  "vehicleName": "Class 375",
  "actorClass": "RVM_Class375_C",
  "cab": "front",
  "deckKey": "tsw.actor.a6ba3d38dec31d6765b20aaee60bf45c82612f8bca276df0f0fc2b065a78d187",
  "profileId": "class_375",
  "profileName": "Class 375",
  "axes": ["reverser", "throttle"],
  "buttons": ["door_left", "door_right"],
  "at": 17823499123
}
```

The bridge sends this after a tablet hello and whenever the active simulator
adapter has a concrete vehicle identity. The tablet uses it to disable cab-specific controls that
are not mapped for the current loco, such as AFB on trains that do not expose
AFB controls.

The identity fields select the saved tablet deck independently of the Windows
control mapping. `simulatorId`, `simulatorName`, `vehicleId`, and `vehicleName`
identify the source adapter and vehicle. `actorClass` remains a compatibility
alias and, for TSW, is the exact non-empty
`CurrentDrivableActor.ObjectClass`; `cab` is the active cab reported by TSW.
`deckKey` is an opaque, deterministic `tsw.actor.<sha256>` key derived from the
exact actor class only, so the front and back cab share one deck while two actor
classes never share a deck merely because they use the same generic Windows
profile. `profileId` and `profileName` identify the mapping that supplied the
advertised axes and buttons; they must not be used as the tablet persistence
key.

Open Rails uses a deterministic `openrails.vehicle.<sha256>` key derived from
the stable cab-control schema exposed by its API; its scenario-local `CarID` is
display metadata only. openBVE uses `openbve.train.<sha256>` derived from the
canonical loaded train folder through its TrainDeck input plugin.

The bridge withholds the entire capabilities message while an adapter is not ready
or its exact vehicle identity is unknown. A loading-screen or scenario-transition
gap therefore does not select a fallback deck or overwrite the last known cab's
layout. Once a concrete actor is detected, its authenticated capabilities
message selects that actor's deck.

When game view is available, `gameStreamUrl` contains a short-lived capability
query token. The TCP game-view listener returns `401` without a valid, unexpired
token and never exposes the TSW window to an unauthenticated LAN client. Tokens
are refreshed during authenticated hello/capability exchanges. The Android
client rejects multipart frame lengths over 512 KiB and oversized header lines.
Disconnecting, replacing, or expiring a deck session revokes its token
immediately.

### Telemetry

```json
{
  "app": "TrainDeck",
  "version": 1,
  "type": "telemetry",
  "speedKmh": 72.5,
  "speedMph": 45.0,
  "speedLimitKmh": 80.0,
  "speedLimitDistanceM": 0.0,
  "nextSpeedLimitKmh": 40.0,
  "nextSpeedLimitDistanceM": 1232.6,
  "speedHoldArmed": true,
  "speedHoldAutoPilot": true,
  "speedHoldTargetKmh": 80.0,
  "speedHoldOutput": 0.58,
  "speedHoldMode": "power",
  "runRecording": true,
  "runRecordingElapsedSeconds": 34.5,
  "at": 17823499123
}
```

Speed telemetry comes from the active adapter. TSW and Open Rails can supply
speed-limit data; openBVE currently supplies speed. `speedLimitKmh` describes the
current limit TrainDeck should obey. `nextSpeedLimitKmh` and
`nextSpeedLimitDistanceM` describe the upcoming speed limit ahead and are omitted
when the Driver Aid API does not currently report one.

`speedHold*` fields describe TrainDeck's own experimental TSW speed hold assist.
The tablet can send the following high-level button commands to arm, disarm, and
adjust it:

- `td_speed_hold_toggle`
- `td_speed_hold_auto_pilot`
- `td_speed_hold_set_current`
- `td_speed_hold_set_limit`
- `td_speed_hold_set_next`
- `td_speed_hold_minus_5`
- `td_speed_hold_minus_1`
- `td_speed_hold_plus_1`
- `td_speed_hold_plus_5`
- `td_run_record_toggle`

`td_run_record_toggle` starts or stops a bridge-side driver trace. Recordings
are saved as CSV files under `%APPDATA%\TrainDeck\runs\` and include speed,
derived acceleration, current and next limits, signal/gradient data, cab handle
state, brake/interlock hints, and TD Hold/Auto Pilot state.

Use `.\scripts\analyze-run.ps1` from the repo root to summarize the latest trace
for mapping and training review. Pass `-Path` to analyze a specific CSV and
`-Json` when a downstream tool needs machine-readable output.

TD Hold and TD Auto Pilot use the first TrainDeck driver trace as a conservative
assist profile: strong acceleration when there is room below the governing
target, staged feathering near the limit, and brake-curve targets for upcoming
lower limits or stop signals instead of crawling early.
