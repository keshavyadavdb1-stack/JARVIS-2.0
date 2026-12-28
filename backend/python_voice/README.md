# Speech input and spoken replies

The wake word uses Vosk locally. After activation, the speech recognizer turns your command into text. Windows SAPI reads replies aloud. You can also start a command with the orb microphone.

## Choose a recognizer

| Voice Settings option | Where speech goes | Requirements |
| --- | --- | --- |
| Google | Command audio goes to Google over the internet. | Python and the speech packages below |
| Vosk | Recognition runs on this PC. Accuracy varies with the model, language and microphone. | Downloaded Vosk model |

At startup the [host](../src/JARVIS.Host/Program.cs) selects Vosk if the Google helper dependencies are missing. If the internet drops during a Google session, switch to typed input or choose Vosk. The bundled setup downloads a small English model, so try typing Hindi and Hinglish examples first.

**Installed the Windows app?** Setup already attempts to install speech requirements. Check the selected input device and Voice Settings. If setup was interrupted, run `Install Requirements.cmd` beside `JARVIS.exe` and restart the app. The checkout steps below are for developers.

## Set up speech from source

1. Allow desktop apps to use the microphone. Select the input device and speakers you intend to use.
2. From the repository root, download the wake model into `backend\models\vosk`. Running the script from the backend directory keeps the model in the host’s search path.

   ```powershell
   Push-Location .\backend
   try {
       .\download-vosk-model.ps1
       Test-Path .\models\vosk\vosk-model-small-en-us-0.15\am\final.mdl
   } finally {
       Pop-Location
   }
   ```

3. For Google recognition, install the dependencies into the Python environment available to JARVIS on PATH.

   ```powershell
   python -m pip install pywin32 pyaudiowpatch SpeechRecognition
   ```

4. Follow the [host launch instructions](../../ENVIRONMENT_PREREQUISITES.md). In a quiet room, use the orb mic to ask “What time is it?” Check the transcript and spoken reply. Then try “Hey JARVIS,” wait for listening to start and repeat the question.

## Isolate a speech problem

| Observation | Check |
| --- | --- |
| Mic button works but the wake phrase does not trigger | Wake model location and selected microphone |
| Listening starts but the transcript differs | Input device, speech language and recognition service |
| Text appears but the reply is silent | Windows playback device, volume and SAPI voice |

Treat transcripts, audio and logs as private. Review [data handling](../../docs/privacy.md) before recording or sharing a sample.

## Development

The [Google helper](google_stt_service.py) and [lifecycle manager](../src/JARVIS.VoiceRuntime/SttServiceLifecycleManager.cs) implement the online recognition path.

From the repository root, run `dotnet test backend/tests/JARVIS.VoiceRuntime.Tests -c Release` for voice runtime coverage. Use the two short listening checks above for end-to-end audio verification.
