# Audio Live Interpreter (ALI)

[한국어](README.md) | English

A Windows desktop app that listens to the sound playing on your PC (a Teams meeting, a YouTube video, and so on) and shows live captions with translation. Built with WPF on .NET 10.

- The original text appears on the left and the translation on the right, sentence by sentence.
- You pick the source and target languages in the main window header, and you can change them while a session is running.
- You choose whether to only read captions or also hear the captured sound through your speakers.

The user interface is in Korean.

## Requirements

- Windows 10/11, 64-bit
- A virtual audio device such as [VB-CABLE](https://vb-audio.com/Cable/). It is not included in this repository.
- A [Soniox](https://soniox.com) API key if you want translation. No key is included; get your own.
- To build from source: the [.NET 10 SDK](https://dotnet.microsoft.com/download)

## Download

Get the zip from the [Releases](../../releases) page, extract it, and run `Tli.App.exe`. The release build is self-contained, so you do not need to install .NET.

The executable is not code-signed. If Windows shows a warning, choose "More info" and then "Run anyway".

## Build and run from source

```powershell
dotnet build Tli.sln -c Release
dotnet test Tli.sln -c Release
.\src\Tli.App\bin\Release\net10.0-windows\Tli.App.exe
```

## Routing the sound

The app only hears what arrives at its capture device. Send the output of the program you want to follow to the virtual audio device.

1. Install VB-CABLE.
2. Set the output of the sound source to `CABLE Input`.
   - Teams: Settings > Devices > Speaker
   - A browser (YouTube and so on): Windows Settings > System > Sound > Volume mixer, then the output device of that app
3. In the app, open [설정] (Settings) and choose `CABLE Output` as the capture endpoint.
4. Press [통역 시작] (Start).

If VB-CABLE is installed, the app asks on startup whether to set the Windows default output to `CABLE Input`. If you agree, you can skip steps 2 and 3: all PC sound is routed to the interpreter, and your original speaker is restored when you close the app. In this state, the `둘 다` (both) output mode plays the sound through your original speaker. Programs with their own device settings, such as Teams, follow along only if their speaker is set to the default device.

Your own voice from the microphone does not go to the virtual audio device, so it does not appear in the captions.

## Using the window

| Control | What it does |
|---|---|
| 엔진 (Engine) | Selects the speech engine. It cannot be changed while a session is running. |
| 출력 (Output) | `자막만` (captions only), `스피커만` (speakers only), or `둘 다` (both). The default is captions only. |
| Source combo (left header) | The source language hint. `자동` means automatic detection. |
| Target combo (right header) | The language to translate into. It only has an effect with the Soniox engine. |
| 설정 > 재생 endpoint (Playback endpoint) | The device that plays the sound in `스피커만` or `둘 다` mode. It is not used in captions-only mode. |

To listen and read at the same time, set the output to `둘 다` and choose a real speaker or headset as the playback endpoint. If the playback device is the virtual audio device itself, the sound loops back.

## Engines

| Engine | Original text | Translation | You need | Notes |
|---|---|---|---|---|
| Fake engine (default) | Demo captions | Demo captions | Nothing | For checking the screen. |
| Soniox | Yes | Yes | API key | Audio is sent to an external service. |
| Whisper | Yes | No | GGML model file | Runs entirely on your PC. |
| Compare mode | Both engines side by side | No | Both key and model | Also shows per-engine latency and drop counters. |

### Verification status

| Engine | Status |
|---|---|
| Soniox | Verified in real use. This is the recommended engine for now. |
| Whisper | Implemented and selectable, but not yet verified in real use. Verification is planned. |
| Cohere Transcribe | Listed in the engine menu by name only and cannot be selected. Support is planned after verification. |

Compare mode uses Whisper, so it is also pending verification.

- **Soniox**: open [설정] > Soniox, enter the API key, and press [저장] (Save). The key is stored only in Windows Credential Manager and is never shown again after saving. Check your usage and charges in the Soniox console.
- **Whisper**: download a GGML model file (`.bin`) yourself and select it under [설정] > Whisper > [찾아보기…] (Browse). The app never downloads models on its own.

## Privacy and external transmission

- With the Soniox engine, captured audio is sent to Soniox servers. The status bar always shows whether audio is being sent externally while a session is running. Make sure you are allowed to send the meeting content to an external service.
- Settings are saved in `%AppData%\TLI\settings.json`. The API key is not stored in that file.
- On startup the app asks whether to change the audio settings. If you agree, it sets the Windows default output to `CABLE Input` and restores the original device when you close the app. If you decline, it does not change any system audio settings.

## Repository layout

| Path | Contents |
|---|---|
| `src/Tli.Core` | Caption store, output mode and device rules, the engine contract (`ISpeechProvider`), the settings model. No WPF dependency. |
| `src/Tli.App` | The WPF app: main window, settings window, and `AudioSession`, which connects capture, playback, and the engine |
| `src/Tli.Engines` | Soniox, Whisper, and compare mode adapters, and the API key store |
| `tests/` | Unit tests. They run without real audio devices or network access. |
## Known limitations

- Soniox is the only engine verified in real use. Whisper and Cohere Transcribe are planned for later verification.
- Long-running stability in real meetings and Soniox reconnection behavior have not been verified enough.
- Changing a language during a session reconnects the engine, so captions can pause for a few seconds.
- The compare mode screen has no language combos. Change the source language hint in [설정].
- The Whisper engine does not provide translation.

## License

[MIT License](LICENSE). The libraries used (NAudio, Whisper.net) are covered by their own licenses.
