# Auto Language Interpreter (ALI)

[한국어](README.md) | English

A Windows desktop application that captures PC audio (Microsoft Teams meetings, YouTube, online lectures, etc.) and displays live captions with real-time translation. Built with **Tauri v2 (Rust) + React 19 / TypeScript**.

- **Side-by-side live transcript**: Original speech on the left and translation on the right, sentence by sentence.
- **Floating Caption Bar**: Frameless translucent always-on-top overlay with smooth top-edge drag resizing.
- **Real-time Glossary & Click-to-Edit**: Click any misrecognized word directly in the transcript or caption bar, edit it inline, and press `Enter` to add it to your glossary and immediately fix both current and future captions.
- **Auto MP3 Recording & Minutes**: Automatically records meeting audio to MP3 while interpreting and exports timestamped TXT and Excel (`.xlsx`) minutes.

> Note: The application UI is currently in Korean.

---

## Key Features

### 1. Live Captions & Caption Bar Mode
- **Main Window**: Two-column source/translation feed with live status badges (`인식 중` / `확정` / `번역 중` / `번역 완료`), font size controls, fullscreen toggle (`F11`), and smart auto-follow (`↓ 최신`).
- **Caption Bar Mode (`[자막바]`)**:
  - Borderless, translucent overlay docked at the bottom of your display so you can read captions over meetings or videos.
  - Resize height smoothly (`84–420px`) by dragging the top edge handle or clicking `H−` / `H+`, and adjust text size with `A−` / `A+`.
  - Quick controls for language switching, always-on-top pinning, the right-side `[용어사전]` (Glossary) button, and returning to the full window (`Esc` or `[전체 창]`).

### 2. Real-Time Custom Glossary & Inline Word Correction
- **Click-to-Edit in Transcript & Caption Bar**:
  - Click any word in the main transcript or caption bar to turn it into an inline editor.
  - Press `Enter` to save the rule (`wrong → correct`), retroactively correct all matching occurrences in the current captions, and push the update live to an active Cohere remote session without reconnecting.
  - Press `Esc` or click outside to cancel. Drag-to-select text copy and Korean/CJK IME composition are safely preserved.
- **Dedicated Always-On-Top Glossary Window (`[용어사전]`)**:
  - Openable from both the main header bar and the right side of the Caption Bar.
  - Manage up to 200 replacement rules (`wrong → correct`) and domain/proper-noun hint terms.
  - **Engine integration**: Replacement rules apply immediately on incoming captions (0 ms) and sync live to the Cohere remote server (`glossary` WebSocket message). Hint terms are passed to Soniox `context.terms` and Cohere translation refinement prompts.
  - Use `[현재 자막 일괄 교정]` to retroactively apply all saved rules to the current transcript at any time.

### 3. Speech Recognition & Translation Engines
| Engine | Source STT | Translation | Requirements | Notes |
|---|---|---|---|---|
| **Cohere Transcribe 2 Nano (Remote Server)** | Yes | Yes (2-stage refine) | Remote server URL + Bearer token | Real-time partial streaming and live glossary sync without reconnect |
| **Soniox (Real-Time Translation)** | Yes | Yes | Soniox API key | Low-latency streaming, automatic reconnect, `context.terms` vocabulary hints |
| **Fake Engine (Demo/Test)** | Demo captions | Demo captions | None | Offline UI/workflow verification |

- **Language Controls**: Change source language hint (`Auto`, English, Japanese, Chinese, Korean, etc.) and target language directly from the main header or Caption Bar, even during an active session.
- **Credential Security**: Soniox API keys and remote server tokens are stored exclusively in **Windows Credential Manager** and are never written to `settings.json`.

### 4. Audio Routing & Idle Passthrough
- **Output Modes**: Choose between `자막만` (Captions Only), `스피커만` (Speakers Only), and `둘 다` (Both).
- **Idle Audio Passthrough**: When `스피커만` or `둘 다` is selected, captured audio continuously passes through to your chosen speaker/headset **even while interpretation is stopped** (without streaming audio to STT or recording MP3).
- **Automatic VB-CABLE Switching**: If VB-CABLE is installed, ALI can optionally switch the Windows default playback device to `CABLE Input` on launch and automatically restore your original speaker on exit.

### 5. Auto MP3 Recording & Meeting Minutes (TXT / Excel)
- **Automatic MP3 Recording**: Built-in static LAME encoder (`mp3lame-encoder`, 16 kHz mono 64 kbps) records audio automatically when interpretation starts and saves `ALI_yyyyMMdd_HHmmss.mp3` alongside minutes (configurable in `[설정]`, enabled by default), with a live recording badge and elapsed timer in the footer.
- **Auto-Saved Minutes**: Stopping a session or closing the app while captions exist automatically saves minutes to `Documents\ALI\Minutes` (configurable in `[설정]`).
- **Separate TXT Files by Language**:
  - Bilingual sessions save two paired files: original (`<name>_<lang>.txt`) and translation (`<name>_ko.txt`).
  - Korean-only sessions save a single file (`<name>_ko.txt`).
- **Minutes Toolbar**:
  - `[열기]` (Open): Reopens saved `.txt` minutes and automatically pairs matching source/translation files side by side with synchronized timestamps.
  - `[저장]` (Save): Manually save `.txt` minutes to a chosen folder and prefix.
  - `[엑셀]` (Excel): Export the current transcript to `.xlsx` (`회의록` sheet).

---

## Requirements

- Windows 10/11 64-bit (with WebView2 Runtime)
- A virtual audio device such as [VB-CABLE](https://vb-audio.com/Cable/) (not bundled in this repository)
- Credentials for your chosen engine:
  - **Soniox**: a [Soniox](https://soniox.com) API key
  - **Cohere Remote Server**: a remote WebSocket URL (`wss://...` or local `ws://...`) and Bearer access token
- To build from source:
  - [Rust toolchain](https://rustup.rs/) (`cargo`, `rustc`)
  - [Node.js](https://nodejs.org/) 20+ (`npm`)

---

## Audio Routing Setup

1. Install **VB-CABLE**.
2. Route your audio source output to `CABLE Input`:
   - **Microsoft Teams**: Settings > Devices > Speaker → `CABLE Input`
   - **Browser (YouTube, etc.)**: Windows Settings > System > Sound > Volume mixer → set the app's output device
   - Or accept ALI's startup audio prompt to route system default audio automatically (restored when ALI exits).
3. In ALI `[설정]` (Settings), select `CABLE Output` as the **Capture device**. To hear audio as well, set the **Playback device** to your physical speaker/headset and choose `둘 다` (Both).
4. Click `[통역 시작]` (Start).

> Do not select `CABLE Input` as your playback device, as doing so will create an audio feedback loop.

---

## Build and Test from Source

When building the standalone Release executable (`ali.exe`), always build the `ui/` production bundle **before** running `cargo build --release --features custom-protocol`.

```powershell
# 1. Install frontend dependencies, run unit tests, and build production bundle
cd ui
npm install
npm test -- --run
npm run build

# 2. Run Rust unit tests and build standalone Release executable
cd ..\src-tauri
cargo test --quiet
cargo build --release --features custom-protocol

# 3. Launch
.\target\release\ali.exe
```

---

## Security, Privacy & Diagnostics

- **External Transmission Indicator**: The status footer continuously shows whether audio is local-only or being transmitted to Soniox / a remote Cohere server.
- **Transport Security**: Remote WebSocket endpoints enforce `wss://` for non-local hosts (`ws://` is restricted to localhost / private LAN development).
- **Secret Protection**: API keys and tokens are stored only in Windows Credential Manager and cleared from UI inputs when settings close.
- **Settings & Logs**:
  - Settings: `%AppData%\ALI\settings.json` (backward-compatible with legacy WPF/TLI settings)
  - Daily rotating logs: `%AppData%\ALI\logs\ali-YYYY-MM-DD.log` (7-day retention; zero secrets or transcript text logged)

---

## Repository Layout

| Path | Description |
|---|---|
| `src-tauri/` | Rust backend (WASAPI capture/playback & idle passthrough, MP3 recorder, Soniox/Cohere/Fake providers, glossary replacer, caption store, TXT/Excel minutes exporter, Credential Manager secrets, daily logger, Tauri v2 IPC) |
| `ui/` | React 19 + TypeScript + Tailwind CSS v4 frontend (Main window, Caption Bar, Glossary window, inline click-to-edit captions, Vitest tests) |
| `legacy-wpf/` | Archived previous WPF / .NET 10 implementation |
| `docs/` | Architecture and design notes |

---

## License

[MIT License](LICENSE). Third-party libraries (Tauri, React, wasapi, rubato, mp3lame-encoder, rust_xlsxwriter, tokio-tungstenite, etc.) are governed by their respective licenses.
