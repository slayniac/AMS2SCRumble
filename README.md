# AMS2SCRumble

A small Windows app that turns **Automobilista 2** telemetry into rumble and trackpad haptics on the **Steam Controller**.

It reads the game's shared memory (Project CARS 2 format) and plays effects such as engine hum, gear shifts, suspension bumps, kerbs, wheel lock/spin, ABS, impacts and landings. Left/right follows the car where it makes sense: a kerb under the right wheels rumbles on the right.

## Supported controllers

- **Steam Controller (2026)**: rumble motors and trackpad haptics. Tested through the wireless puck; USB and Bluetooth are supported but untested.
- **Steam Controller (2015)**: trackpad haptics only (it has no rumble motors). Untested.

## Setup

1. In Automobilista 2, go to **Options → System** and set **Shared Memory** to **Project CARS 2**.
2. Download `AMS2SCRumble.exe` from [Releases](../../releases) and run it. No installation or .NET runtime is needed.
3. Connect the controller and start driving. The status area shows whether the game and the controller were found.

## Settings

- **Rumble / Trackpads**: global on/off switches and strength sliders, plus swap boxes in case left and right are reversed.
- **Effects table**: per effect, a rumble strength, a side (Directional/Both, Left or Right), a trackpad strength, a live meter and a **Test** button.
- **Pad max RPM / Hz**: the engine's trackpad tone rises in pitch with RPM, reaching *Pad max Hz* at *Pad max RPM*.

Settings are saved automatically to `%APPDATA%\AMS2SCRumble\settings.json`.

NOTE: The default settings are set up to be used alongside the game's native rumble! That's why many "Rumble" settings are set to 0%. If you want, you can disable the ingame rumble completely and use these settings instead.

## Building

Requires the .NET 10 SDK on Windows.

```
dotnet build
dotnet publish AMS2SCRumble/AMS2SCRumble.csproj -p:PublishProfile=SingleExe
```

The second command creates a self-contained `publish/AMS2SCRumble.exe`.

## Notes

The 2026 Steam Controller's haptics protocol is undocumented. The report layouts follow SDL's driver and were verified by testing on real hardware.

This is a fan project, not affiliated with Valve or Reiza Studios.

<img width="874" height="1051" alt="screenshot" src="https://github.com/user-attachments/assets/2f967cdc-2fa0-4122-bda7-2a875deb661b" />

