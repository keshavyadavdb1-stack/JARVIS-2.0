# First launch on Windows

[Get v0.8.0](https://github.com/keshavyadavdb1-stack/JARVIS-2.0/releases/tag/v0.8.0) · [Privacy](privacy.md) · [Build from source](../ENVIRONMENT_PREREQUISITES.md)

Use Windows x64. The [installer](../backend/packaging/JARVIS.iss) requires Windows 10 build 17763 or later. Both downloads include the .NET runtime. The GitHub source archives are for developers.

## Check your download

The Windows packages are unsigned. Download the [checksum list](https://github.com/keshavyadavdb1-stack/JARVIS-2.0/releases/download/v0.8.0/SHA256SUMS.txt) from the same release. In the folder containing your download, open PowerShell and run the line for the file you chose.

```powershell
Get-FileHash .\JARVIS-0.8.0-Setup.exe -Algorithm SHA256
Get-FileHash .\JARVIS-0.8.0-win-x64.zip -Algorithm SHA256
```

Compare all 64 characters with the entry for that filename, ignoring letter case. Stop if they differ. A match checks that you received the listed file. It does not authenticate the publisher.

## Install and open

- **Installer** — Run Setup for your Windows account. Start at sign-in is optional and unchecked by default. Open JARVIS from Start.
- **ZIP** — Extract the entire archive. In the JARVIS folder, run `Install Requirements.cmd` once. Open `JARVIS.exe` and keep its `app` folder beside it.

[Requirements setup](../backend/packaging/install-requirements.ps1) may download the Visual C++ runtime, which can prompt for administrator approval. It also downloads the Vosk speech model. If it detects a compatible Python on PATH, it can install speech packages into that Python environment.

## Try a local request

1. Review the [privacy notice](../backend/src/JARVIS.Host/PrivacyNotice.cs). To try local commands, press **Enter** at each provider key prompt. You may see the prompts again on startup if you leave all keys blank.
2. Press **Win + J** and type **How much memory do I have free?** Compare the answer with Task Manager. The numbers may change between readings.
3. To try a reminder, type **Remind me to stretch in 10 minutes**. Check the time in the reply. Leave JARVIS running until the reminder fires.
4. Use the tray icon to reopen the orb. Choose **Exit** in the tray menu when you want to shut down.

## Optional features

- **Speech** — Check the recognition choice in Voice Settings before using the microphone. [Compare Google and Vosk](../backend/python_voice/README.md).
- **Cloud AI** — Exit through the tray. Open PowerShell beside `JARVIS.exe`, run `.\JARVIS.exe --setup`, then relaunch normally. Provider availability, quotas and charges depend on your account.
- **Browser Bridge** — Leave this disabled for normal setup. See the [experimental extension guide](../backend/browser-extension/README.md) for its permissions and known issue.

## If something goes wrong

| Symptom | First check |
| --- | --- |
| The shortcut does nothing | Look for the running app in the tray and try reopening it there. |
| The launcher cannot find the host | Look for `app\JARVIS.Host.exe` inside the folder containing `JARVIS.exe`. Re-extract the full ZIP if needed. |
| A spoken command gives the wrong answer | Type the same words, then compare them with the recognized text. Check the input device and language. |
| The reminder time is right but you get no alert | Check that JARVIS is running and review Windows notification and sound settings. |

The installer leaves your profile under `%APPDATA%\JARVIS` when you uninstall. Keep that folder private. For help, [share a minimal example](../CONTRIBUTING.md) with personal details removed.

[Back to JARVIS](../README.md)
