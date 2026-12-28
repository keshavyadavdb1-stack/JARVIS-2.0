# Windows setup

For the installer or ZIP, follow [First launch on Windows](docs/getting-started.md). The steps below use a source checkout.

## Build from source

Use Windows x64, PowerShell, the .NET 10 SDK and network access for NuGet restore. From the checkout root, confirm that the SDK is listed and the solution exists.

```powershell
dotnet --list-sdks
Test-Path .\backend\JARVIS.slnx
dotnet build backend/JARVIS.slnx -c Release
.\START_JARVIS.ps1
```

For an additional read-only prerequisite check, run `.\Test-JarvisEnvironment.ps1 -Scope Build -SkipNetwork` from the checkout root.

The launcher looks for Debug and Release outputs and prints its selection. Exit any running copy through its tray menu before switching builds. Keep the checkout’s directory structure intact for model and speech helper discovery.

For a prebuilt framework-dependent host, use the .NET 10 Windows Desktop Runtime and the x64 Visual C++ runtime required by native dependencies.

## Configure features

| Feature | Setup |
| --- | --- |
| Text commands | Press **Win + J**, type “What time is it?” and compare the answer with Windows. |
| Cloud AI | Run `.\START_JARVIS.ps1 -Setup` after building. Enter the desired provider key at the prompt. Press Enter to skip the others. |
| Speech input | Allow desktop microphone access and follow [speech setup](backend/python_voice/README.md). The default Google recognition path requires internet. |
| Spoken replies | Choose a playback device and an installed Windows SAPI voice. |
| Experimental browser integration | Follow [pairing and permissions](backend/browser-extension/README.md) in a dedicated browser profile. |
| Hardware controls | Check for compatible Windows device interfaces. Brightness adjustments depend on the display. |

## Local settings and troubleshooting

- The [host defaults](backend/src/JARVIS.Host/appsettings.json) define the application profile and service settings. Environment overrides use the `JARVIS_` prefix and double underscores between nested sections.
- Local SQLite data, logs and vault files normally live under `%APPDATA%\JARVIS`. Keep this folder private. Set up keys again when moving to another Windows account or machine.
- For speech problems, compare typed input with the transcript and check the audio device, model location and Python environment separately.
- To troubleshoot a provider, verify the configured model and account access with that provider. Keep credentials out of screenshots and shared logs.
- Keep the development HTTP testing interface disabled during normal use.

[Launcher](START_JARVIS.ps1) · [Data handling](docs/privacy.md) · [Development checks](CONTRIBUTING.md) · [Back to JARVIS](README.md)
