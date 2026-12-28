# What JARVIS stores and sends

You can try typed commands such as **“Which available drive has the most free space?”** without entering an AI key. Speech recognition, cloud AI and web requests have separate data flows. Skipping AI setup still allows online speech recognition when Google is selected.

## Before you use a feature

| Feature | What happens |
| --- | --- |
| Windows controls | Commands can read window titles, file paths and requested content, or change the desktop. Check the target before approving an action. |
| Wake word and speech | Wake detection uses a local model. Google recognition sends command audio to Google. Vosk recognizes speech locally. Windows voices read replies aloud. Check Voice Settings before speaking. |
| Cloud AI | A provider can receive your request, recent conversation and relevant saved memories. A fallback provider can receive a request if configured. Check which providers have keys. |
| Screen analysis | Cloud analysis can send a screenshot to an AI provider. Close private windows and hide notifications before asking about your screen. |
| Searches and weather | Queries and network lookups contact external services. Name a city or set `Weather:DefaultLocation` to specify a location. |
| Browser Bridge | The optional extension asks for access to tabs, scripting, storage and HTTP/HTTPS sites. Use a separate profile with synthetic data. The host bridge defaults to off. |

Local recognition controls how speech becomes text. The resulting request can still use an online service. Read the [first-launch notice](../backend/src/JARVIS.Host/PrivacyNotice.cs) and [speech guide](../backend/python_voice/README.md) before enabling voice.

## On this PC

The default profile is `%APPDATA%\JARVIS`. It can contain a SQLite database, memories, reminders, logs, backups and a credential vault. Logs may reveal commands, paths, outcomes and errors. A deleted memory may remain in a backup for a while. Uninstalling the app leaves this profile in place.

The key setup tool uses Windows DPAPI for saved credentials. Keep the entire profile private, including database copies and exported records. Set up keys separately when moving to another Windows account or machine.

## Asking for help

Reproduce the issue with made-up data. Share the version, steps and observed behavior. Omit audio, screenshots of private windows, full logs, profile folders, API keys and pairing tokens. [Report security concerns privately](../SECURITY.md).

[First launch](getting-started.md) · [Back to JARVIS](../README.md)
