# openBVE integration notes — 2026-08-22

How the plugin talks to openBVE, which versions it supports, and what was tested.

## Compatibility

| openBVE | `OpenBveApi.dll` | Input-plugin compatibility |
| --- | --- | --- |
| 1.14.0.3 | 1.5.5.0, .NET Framework 4.8 | Supported: the assembly exposes `IInputDevice` and `ITrainInputDevice` |
| 1.4.2.0 | 1.3.2.0 | Unsupported: neither input-device interface exists |

The XML API documentation and reflected signatures confirm direct `PowerAnyNotch`, `BrakeAnyNotch`, and `ReverserAnyPosition` controls. The official source uses those direct-notch controls in `DenshaDeGoInput` as well.

## API boundary and integration decision

The official input API provides vehicle specs, current handles, speed, position, doors, signals, and beacons. It does **not** publicly provide the selected train content path or train name. Using only specs as an identity would merge unrelated trains with the same notch counts, so the plugin does not guess.

Static inspection of the 1.14.0.3 executable verified the internal static string field `OpenBve.Loading.CurrentTrainFolder`. The plugin reads that field with version-tolerant reflection after vehicle load and once per second while running, requires the folder to exist, canonicalizes it case-insensitively, and emits `openbve.train.<sha256(canonical path)>` plus the leaf folder name. If the assembly, type, member, value, or directory is unavailable, it clears and withholds identity. The local IPC direction is bridge commands to plugin and plugin identity/telemetry/status back to bridge.

## Physical acceptance

openBVE 1.14.0.3 loaded two different trains with the plugin enabled. The bridge connected over the current-user pipe and published a distinct authenticated tablet identity for each one.

Both advertised reverser, throttle, and train-brake axes plus 33 plugin-backed button commands. Restarting openBVE retained the current tablet layout while train identity was unavailable, then republished the loaded train after the plugin connected.

Official source references used to validate behavior:

- <https://github.com/leezer3/OpenBVE/blob/bdf67e3b1bc79e839b9c07c9fd75328d347489ab/source/OpenBveApi/Interface/Input/InputDevice.cs>
- <https://github.com/leezer3/OpenBVE/blob/bdf67e3b1bc79e839b9c07c9fd75328d347489ab/source/InputDevicePlugins/DenshaDeGoInput/DenshaDeGoInput.cs>
