# MidiControl

A Windows tray app that maps a MIDI controller to Windows audio: faders set per-app volume,
buttons toggle mute (e.g. the microphone), and controller LEDs show the mute state.

## Build & run

```powershell
dotnet build
dotnet test
dotnet run --project src/MidiControl.App            # real mode
dotnet run --project src/MidiControl.App -- --demo  # fake audio/MIDI, for UI work
```

Flags: `--minimized` (start in tray), `--log-level=debug|info|warning|error` (overrides the level chosen in the settings), `--demo`, `--demo-broken` (every service fails, to test error UI), `--theme=light|dark`.

Config: `%APPDATA%\MidiControl\config.json` · Log: `%APPDATA%\MidiControl\log.txt` (level: Debug/Info/Warning/Error, set in the settings window)

## Installer

```powershell
.\installer\build.ps1     # -> artifacts\MidiControl-<version>-x64.msi
```

The script publishes the app self-contained for win-x64, so the .NET runtime is bundled. It then packs it into a per-user MSI with
WiX 6 (`WixToolset.Sdk` from NuGet; nothing to install). The MSI:

- installs to `%LOCALAPPDATA%\Programs\MidiControl` without an admin prompt;
- adds a Start menu shortcut and starts the app;
- stops the running app before an upgrade (`MidiControl.exe --exit`) and restarts it minimized afterwards;
- on uninstall, also removes the "Start with Windows" entry (`--uninstall`). Settings and the log are kept.

Bump `<Version>` in `src/MidiControl.App/MidiControl.App.csproj` for each release. Rebuilding the same version also
installs over the old one. The MSI and the exe are unsigned, so SmartScreen / Smart App Control may warn on other PCs.

The app icon (`src/MidiControl.App/AppIcon.ico`) is drawn by `TrayIconRenderer`. Regenerate it with `dotnet run tools/make-icon.cs`.

## Projects

| Project | Role |
|---|---|
| `src/MidiControl.Core` | Contracts (`IAudioService`, `IMidiService`, `IMappingEngine`), config model/store, `MappingEngine`, `AppLog`. No Windows dependencies. |
| `src/MidiControl.Audio` | `AudioService`: Core Audio (WASAPI) via its own COM interop. Per-app sessions across all output devices, master volume, mic mute, change notifications with event-context GUIDs. One MTA worker thread owns all COM objects. |
| `src/MidiControl.Midi` | `MidiService`: DryWetMIDI 9 endpoints (Windows MIDI Services when available), sticky device selection with auto-reconnect. |
| `src/MidiControl.App` | WPF tray app (H.NotifyIcon): settings window, binding editor with MIDI learn, start-with-Windows. Composition root in `App.xaml.cs` / `Services/AppHost.cs`. |
| `tests/MidiControl.Core.Tests` | xunit tests for config and the mapping engine (fakes for audio/MIDI). |
| `tools/AudioProbe`, `tools/MidiProbe` | Console harnesses that exercise the real services on this machine. Run them with `dotnet <dll>`, because Smart App Control may block freshly built apphost `.exe` files. |

## Data flow

```
MIDI in ─▶ MidiService ─▶ MappingEngine (bindings, curves, soft takeover, coalescing worker) ─▶ AudioService ─▶ Windows
   ▲                                   │                                                          │
   └──────── LED / fader feedback ◀────┴──────────────── StateChanged (incl. external changes) ◀──┘
```
