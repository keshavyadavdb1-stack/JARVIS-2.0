# JARVIS 2.0

A Windows desktop assistant for everyday tasks. Press **Win + J** to open the orb, then type a request or use the microphone. JARVIS understands common commands in English, Hindi and Hinglish.

[Windows releases](https://github.com/keshavyadavdb1-stack/JARVIS-2.0/releases/latest) · [Build from source](ENVIRONMENT_PREREQUISITES.md) · [Privacy](docs/privacy.md) · [Roadmap](ROADMAP.md)

## Get started on Windows 10 or 11 (x64)

Open **Releases → Assets** and choose the package for your PC. If the release lists only source archives, follow the [source setup guide](ENVIRONMENT_PREREQUISITES.md).

| Package | Steps |
| --- | --- |
| Setup.exe | Run the installer for your Windows account. Choose whether to start JARVIS at sign-in. |
| win-x64.zip | Extract the entire folder, run `Install Requirements.cmd` once, then open `JARVIS.exe`. Keep the app subfolder beside the launcher. |

The packages include the .NET runtime. Setup uses the internet to fetch prerequisites including the wake model. The Windows builds are unsigned. Check the release source and any published SHA-256 checksums before running a download.

On first launch, press **Enter** to skip provider setup and try a local command. Use the tray icon to reopen JARVIS or choose **Exit** to shut it down.

## Try a command

| Task | Ask JARVIS |
| --- | --- |
| Check available memory | “How much RAM is free?” |
| Compare storage | “Which drive has more free space, C or D?” |
| Control a window | “Open Notepad” followed by “Maximize Notepad” |
| Set a reminder | “Remind me to stretch in 15 minutes” |
| Ask in Hindi or Hinglish | “अभी कितने बजे हैं?” or “Kitne baje hain?” |
| Keep a detail for the conversation | “Remember temporarily that my project code is Delta 42.” Then ask “What is my project code?” |

Keep JARVIS running for reminder delivery. Check the target in a confirmation prompt before approving changes to files or windows.

## How it works

JARVIS matches familiar requests to Windows actions, checks permissions for each step and uses the results to compose a reply. For example, a drive comparison reads the named drives and compares available space locally. An ambiguous request can prompt a follow-up question.

- **Voice** uses a local wake detector and Windows speech output. The Google recognition path sends spoken commands to an online service. See [speech setup](backend/python_voice/README.md).
- **AI** is optional for local commands. Configure a provider for conversation and planning using `JARVIS.exe --setup` after exiting the app.
- **Browser Bridge** is an optional extension for Chromium browsers. It starts disabled. See the [pairing guide](backend/browser-extension/README.md).
- **Data** lives under `%APPDATA%\JARVIS`. Read [data handling](docs/privacy.md) before connecting services or enabling the microphone.

## For developers

The desktop runs on C#, .NET 10 and WPF. Start with the [host](backend/src/JARVIS.Host/), [shell](backend/src/JARVIS.Shell/), [request classifier](backend/src/JARVIS.Understanding/) and [command execution](backend/src/JARVIS.OrchestrationKernel/).

[Contributing](CONTRIBUTING.md) · [Release notes](CHANGELOG.md) · [Security](SECURITY.md) · [MIT license](LICENSE)
