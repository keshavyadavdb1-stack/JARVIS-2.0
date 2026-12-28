# What’s next for JARVIS

These are proposed improvements. Timing and scope can change. See [v0.8.0](CHANGELOG.md) for the current release.

| Area | What we want to improve | How to tell it works |
| --- | --- | --- |
| Browser Bridge | Resolve the case where Brave connects but page commands return no content. | Read a known value from a test page, fill a disposable field and verify the value stays visible. |
| Follow-up questions | Keep a selection across turns. | After checking several drives, “compare those two” uses the intended pair or asks which pair you meant. |
| Multi-step requests | Resume after a missing detail. | A completed step runs once, even when a later step needs clarification. |
| Voice | Improve switching between English, Hindi and Hinglish. | Compare transcripts with spoken requests and check interruption recovery. |
| Desktop | Make opening, hiding and exiting the orb easier to predict. | The tray and hotkey restore the same session. Exit shuts it down. |
| Performance | Track startup time and idle resource use. | Compare repeat measurements on the same Windows laptop with the same voice settings. |

[Suggest a task](https://github.com/keshavyadavdb1-stack/JARVIS-2.0/issues/new) with an example request and the outcome you would expect. Please use fictional names and files.

[Back to JARVIS](README.md)
