# TrainDeck openBVE input plugin

This project targets the exact official input-device API shipped with the audited openBVE installation:

- openBVE executable: `1.14.0.3`
- `OpenBveApi.dll`: `1.5.5.0`, .NET Framework 4.8
- API reference: `C:\Program Files (x86)\openBVE\OpenBveApi.dll`

Build with:

```powershell
dotnet build .\windows\TrainDeck.OpenBvePlugin\TrainDeck.OpenBvePlugin.csproj -c Release
```

The resulting `TrainDeck.OpenBvePlugin.dll` is intended for:

`C:\Program Files (x86)\openBVE\Data\InputDevicePlugins\TrainDeck.OpenBvePlugin.dll`

After copying it there, enable **TrainDeck openBVE Input** in openBVE's Input Device Plugin options. Installation and enablement are intentionally separate from source validation because both change the simulator installation or user configuration.

The plugin accepts current-user-only named-pipe traffic on `TrainDeck.OpenBVE.v1`. It reads the loaded train folder from the installed simulator's internal `OpenBve.Loading.CurrentTrainFolder` field using version-tolerant reflection, canonicalizes that path, and emits `openbve.train.<sha256>` plus the folder leaf as its stable deck identity. If the verified member or directory is unavailable, identity remains empty and the bridge must withhold cab switching. It supports direct power, brake, and reverser positions, common cab buttons, neutralization on disconnect, and 10 Hz telemetry back to the bridge.
