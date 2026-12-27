# Data handling

JARVIS can work with information from your Windows session. What it handles depends on your commands and the services you enable.

| Feature | Data to consider |
| --- | --- |
| Window and file commands | Window titles, paths, file names and requested contents |
| Reminders and memory | Text you supply, times and saved records |
| Speech recognition | Microphone audio and recognized words. Online recognition can send audio to a speech provider. |
| AI services | Requests and context selected for processing by the configured provider |
| Browser integration | Information available to the paired extension under its granted permissions |
| Diagnostics | Command history, application events, action outcomes and error details |

## Where information goes

The default Windows profile is `%APPDATA%\JARVIS`. It contains a SQLite database, logs and a vault. The API key setup tool uses Windows DPAPI for saved credentials. Treat other files such as transcripts and exported memory records as sensitive in their own right.

Wake-word detection uses a local model. The Google speech path sends spoken commands for recognition. AI requests use the configured provider and can use a fallback provider. Web searches and network lookups contact their respective services. For weather, name a city or set `Weather:DefaultLocation` to specify the location explicitly.

## Before you enable an integration

- Check the provider, account, permissions and usage terms. Use a dedicated test profile for experiments.
- Keep microphone access limited to intended sessions. Start with typed input when working around other people.
- Review the requested target before approving file, window or browser operations.
- Treat local databases, application logs, crash dumps and exported settings as private. They may contain details about your activity.

## Sharing a bug report

Reproduce the issue with a synthetic file and a short, invented command. Include the build, expected outcome and actual outcome. Redact account names, absolute paths, tokens and personal content. For sensitive reports, follow [security reporting](../SECURITY.md).

[Back to JARVIS](../README.md)
