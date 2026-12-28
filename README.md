# JARVIS 2.0

![JARVIS voice waveform and orb illustration](docs/orb.svg)

**A Windows desktop assistant you can try without an AI key.** Press **Win + J** to bring up the orb. Type a question about your PC, manage a window or set a reminder. You can also speak a command using the microphone.

[**Download for Windows x64**](https://github.com/keshavyadavdb1-stack/JARVIS-2.0/releases/tag/v0.8.0) · [First launch](docs/getting-started.md) · [Privacy](docs/privacy.md) · [Build from source](ENVIRONMENT_PREREQUISITES.md) · [Roadmap](ROADMAP.md)

## Try it on your PC

Start with **“Which available drive has the most free space?”** Open **This PC** in File Explorer and compare the free space on your fixed drives. JARVIS reads the figures from Windows and compares them locally. Try a narrower question next.

| Type this into the orb | What to check |
| --- | --- |
| Which of C and D has the most free space? | The comparison uses the drives you named. Choose letters that exist on your PC. |
| Show drives with free space over 200 GB | Each match should clear the threshold. Try a smaller number if none do. |
| How much memory do I have free? | Compare the reading with Task Manager → Performance → Memory. Usage changes as apps run. |
| Show desktop | Check the effect on your open windows. Save your work first. |
| Remind me to stretch in 10 minutes | Check the scheduled time and leave JARVIS running for delivery. |

**Try another language.** For the memory question, type “कितनी मेमोरी है” or “kitni memory bachi hai”. For the two-drive comparison, try “C aur D mein kis drive mein zyada free space hai?” These are examples of supported wording. Speech recognition adds a separate transcription step.

## Install v0.8.0

| Windows 10 or 11 · x64 | Choose this if… |
| --- | --- |
| [**Setup.exe**](https://github.com/keshavyadavdb1-stack/JARVIS-2.0/releases/download/v0.8.0/JARVIS-0.8.0-Setup.exe) | You want a per-user installation with an optional start-at-sign-in shortcut. |
| [**ZIP**](https://github.com/keshavyadavdb1-stack/JARVIS-2.0/releases/download/v0.8.0/JARVIS-0.8.0-win-x64.zip) | You prefer manual setup. Extract everything, run `Install Requirements.cmd`, then open `JARVIS.exe`. |

The builds are **unsigned**. [Check the download](docs/getting-started.md#check-your-download) before running it. Both packages include .NET. Setup needs internet for prerequisites and the speech model. Windows may ask for administrator approval for the Visual C++ runtime.

Read the first-launch privacy notice. Press **Enter** at each API key prompt to skip it. Use the tray menu to reopen JARVIS or choose **Exit** to shut it down.

## What runs locally?

| Feature | How it works |
| --- | --- |
| Familiar text commands | JARVIS identifies the request, checks permissions and uses Windows results to answer. If the target is unclear, it can ask which item you mean. |
| [Voice](backend/python_voice/README.md) | Wake detection runs locally. Google recognition sends speech online. Vosk offers local recognition with the downloaded model. Windows voices read replies. |
| AI assistance | Optional providers can receive your request, relevant history and saved memories. Cloud screen analysis can send a screenshot. [Review data handling](docs/privacy.md). |
| [Browser Bridge](backend/browser-extension/README.md) | **Experimental, off by default.** In a Brave test, pairing worked but page commands returned no content. Check the visible page before relying on a result. |

## Explore the code

The desktop app uses C#, .NET 10 and WPF. Follow a request from the [orb](backend/src/JARVIS.Shell/OrbWindow.xaml) through [language processing](backend/src/JARVIS.Understanding/), [orchestration](backend/src/JARVIS.OrchestrationKernel/) and [permission checks](backend/src/JARVIS.PolicyAndTrust/) to [Windows actions](backend/src/JARVIS.CapabilityPlatform/Handlers/) and [result comparisons](backend/src/JARVIS.ResultIntelligence/).

See the [drive comparison tests](backend/tests/JARVIS.OrchestrationKernel.Tests/D008DiskFilterIntegrationTests.cs) and [multilingual memory examples](backend/tests/JARVIS.Understanding.Tests/D031NaturalMemoryTests.cs). The [Windows test workflow](https://github.com/keshavyadavdb1-stack/JARVIS-2.0/actions/workflows/tests.yml) runs the .NET suite and extension pairing tests. Live microphone, browser and provider behavior also depend on your setup.

**Found a command that behaves differently?** [Open an issue](https://github.com/keshavyadavdb1-stack/JARVIS-2.0/issues/new) with your Windows version, JARVIS version, a made-up example and what happened. Leave private data out. [Report security concerns privately](SECURITY.md).

[Contribute](CONTRIBUTING.md) · [Release notes](CHANGELOG.md) · [MIT license](LICENSE)
