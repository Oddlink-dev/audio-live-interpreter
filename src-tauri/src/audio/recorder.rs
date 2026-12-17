use std::fs::{self, File, OpenOptions};
use std::io::{BufWriter, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{mpsc as std_mpsc, Arc};
use std::thread::{self, JoinHandle};
use std::time::Instant;

use chrono::Utc;
use mp3lame_encoder::{Bitrate, Builder, FlushNoGap, MonoPcm, Quality};

use crate::audio::{AudioFormat, EngineFormatConverter, TARGET_CHANNELS, TARGET_SAMPLE_RATE};
use crate::minutes::{build_default_prefix, resolve_minutes_directory, MAX_COLLISION_ATTEMPTS};

pub const RECORDER_CHANNEL_CAPACITY: usize = 256;

pub type RecorderErrorCallback = Box<dyn FnOnce(String) + Send>;

#[derive(Debug, Clone)]
pub struct RecorderChunk {
    pub format: AudioFormat,
    pub data: Vec<u8>,
}

enum RecorderMsg {
    Audio(RecorderChunk),
    Finish,
    Abort,
}

/// Non-blocking capture sink backed by a bounded `sync_channel(256)`.
/// Calling `try_push` from the WASAPI capture thread never blocks.
#[derive(Clone)]
pub struct RecorderSink {
    tx: std_mpsc::SyncSender<RecorderMsg>,
    dropped_chunks: Arc<AtomicU64>,
    active: Arc<AtomicBool>,
}

impl RecorderSink {
    pub fn try_push(&self, format: &AudioFormat, data: &[u8]) {
        if data.is_empty() || !self.active.load(Ordering::Acquire) {
            return;
        }
        let chunk = RecorderChunk {
            format: format.clone(),
            data: data.to_vec(),
        };
        match self.tx.try_send(RecorderMsg::Audio(chunk)) {
            Ok(()) => {}
            Err(std_mpsc::TrySendError::Full(_)) => {
                self.dropped_chunks.fetch_add(1, Ordering::Relaxed);
            }
            Err(std_mpsc::TrySendError::Disconnected(_)) => {}
        }
    }

    pub fn dropped_chunks(&self) -> u64 {
        self.dropped_chunks.load(Ordering::Relaxed)
    }
}

/// Background streaming MP3 recorder writing 16kHz mono 64kbps CBR MP3 files.
pub struct Mp3Recorder {
    path: PathBuf,
    tx: Option<std_mpsc::SyncSender<RecorderMsg>>,
    thread: Option<JoinHandle<Result<Option<PathBuf>, String>>>,
    active: Arc<AtomicBool>,
    failed: Arc<AtomicBool>,
    aborted: Arc<AtomicBool>,
    written_samples: Arc<AtomicU64>,
    dropped_chunks: Arc<AtomicU64>,
    started_at: Instant,
}

impl Mp3Recorder {
    /// Resolves the target directory via `resolve_minutes_directory` and starts recording
    /// into `ALI_YYYYMMDD_HHMMSS.mp3` (with atomic collision suffixing if needed).
    pub fn start(
        minutes_folder_path: Option<&str>,
        on_error: Option<RecorderErrorCallback>,
    ) -> Result<Self, String> {
        let resolved =
            resolve_minutes_directory(minutes_folder_path).map_err(|e| e.to_string())?;
        let prefix = build_default_prefix(Utc::now());
        Self::start_in_dir(&resolved.path, &prefix, on_error)
    }

    pub fn start_in_dir(
        directory: &Path,
        prefix: &str,
        on_error: Option<RecorderErrorCallback>,
    ) -> Result<Self, String> {
        let encoder = build_mp3_encoder()?;
        let (path, file) = create_unique_mp3_file(directory, prefix)?;

        let (tx, rx) = std_mpsc::sync_channel::<RecorderMsg>(RECORDER_CHANNEL_CAPACITY);
        let active = Arc::new(AtomicBool::new(true));
        let failed = Arc::new(AtomicBool::new(false));
        let aborted = Arc::new(AtomicBool::new(false));
        let written_samples = Arc::new(AtomicU64::new(0));
        let dropped_chunks = Arc::new(AtomicU64::new(0));
        let started_at = Instant::now();

        let thread_path = path.clone();
        let thread_active = active.clone();
        let thread_failed = failed.clone();
        let thread_aborted = aborted.clone();
        let thread_samples = written_samples.clone();

        let thread = thread::Builder::new()
            .name("ali-mp3-recorder".to_string())
            .spawn(move || {
                run_recorder_loop(
                    rx,
                    thread_path,
                    file,
                    encoder,
                    thread_active,
                    thread_failed,
                    thread_aborted,
                    thread_samples,
                    on_error,
                )
            })
            .map_err(|e| {
                let _ = fs::remove_file(&path);
                format!("녹음 스레드 시작 실패: {e}")
            })?;

        Ok(Self {
            path,
            tx: Some(tx),
            thread: Some(thread),
            active,
            failed,
            aborted,
            written_samples,
            dropped_chunks,
            started_at,
        })
    }

    pub fn sink(&self) -> RecorderSink {
        RecorderSink {
            tx: self
                .tx
                .as_ref()
                .expect("Mp3Recorder sender must exist before finish/abort")
                .clone(),
            dropped_chunks: self.dropped_chunks.clone(),
            active: self.active.clone(),
        }
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    pub fn is_recording(&self) -> bool {
        self.active.load(Ordering::Acquire) && !self.failed.load(Ordering::Acquire)
    }

    pub fn has_failed(&self) -> bool {
        self.failed.load(Ordering::Acquire)
    }

    pub fn elapsed_sec(&self) -> u64 {
        if self.is_recording() {
            self.started_at.elapsed().as_secs()
        } else {
            0
        }
    }

    pub fn written_samples(&self) -> u64 {
        self.written_samples.load(Ordering::Relaxed)
    }

    pub fn dropped_chunks(&self) -> u64 {
        self.dropped_chunks.load(Ordering::Relaxed)
    }

    /// Closes the sink, drains queued audio, joins the encoder thread, flushes LAME + BufWriter,
    /// and syncs the file. Deletes the empty file and returns `Ok(None)` when zero samples were captured.
    pub fn finish(mut self) -> Result<Option<PathBuf>, String> {
        self.active.store(false, Ordering::Release);
        if let Some(tx) = self.tx.take() {
            let _ = tx.send(RecorderMsg::Finish);
        }
        let Some(handle) = self.thread.take() else {
            return Ok(None);
        };
        match handle.join() {
            Ok(result) => result,
            Err(_) => Err("녹음 인코더 스레드가 비정상 종료되었습니다.".to_string()),
        }
    }

    /// Signals abort, wakes the background thread immediately, joins it, and deletes the file.
    pub fn abort(mut self) {
        self.aborted.store(true, Ordering::Release);
        self.active.store(false, Ordering::Release);
        if let Some(tx) = self.tx.take() {
            let _ = tx.try_send(RecorderMsg::Abort);
        }
        if let Some(handle) = self.thread.take() {
            let _ = handle.join();
        }
        let _ = fs::remove_file(&self.path);
    }
}

impl Drop for Mp3Recorder {
    fn drop(&mut self) {
        self.active.store(false, Ordering::Release);
        if let Some(tx) = self.tx.take() {
            let _ = tx.send(RecorderMsg::Finish);
        }
        if let Some(handle) = self.thread.take() {
            let _ = handle.join();
        }
    }
}

fn build_mp3_encoder() -> Result<mp3lame_encoder::Encoder, String> {
    let mut builder =
        Builder::new().ok_or_else(|| "MP3 인코더 초기화 실패 (메모리 부족)".to_string())?;
    builder
        .set_sample_rate(TARGET_SAMPLE_RATE)
        .map_err(|e| format!("MP3 샘플레이트 설정 실패: {e}"))?;
    builder
        .set_num_channels(TARGET_CHANNELS as u8)
        .map_err(|e| format!("MP3 채널 설정 실패: {e}"))?;
    builder
        .set_brate(Bitrate::Kbps64)
        .map_err(|e| format!("MP3 비트레이트 설정 실패: {e}"))?;
    builder
        .set_quality(Quality::Good)
        .map_err(|e| format!("MP3 품질 설정 실패: {e}"))?;
    // CBR streaming without seeking back to rewrite the Xing/Info tag frame.
    builder
        .set_to_write_vbr_tag(false)
        .map_err(|e| format!("MP3 VBR 태그 설정 실패: {e}"))?;
    builder
        .build()
        .map_err(|e| format!("MP3 인코더 빌드 실패: {e}"))
}

fn create_unique_mp3_file(directory: &Path, prefix: &str) -> Result<(PathBuf, File), String> {
    fs::create_dir_all(directory)
        .map_err(|e| format!("녹음 폴더를 생성할 수 없습니다: {e}"))?;
    for attempt in 1..=MAX_COLLISION_ATTEMPTS {
        let filename = if attempt == 1 {
            format!("{prefix}.mp3")
        } else {
            format!("{prefix}-{attempt}.mp3")
        };
        let path = directory.join(filename);
        match OpenOptions::new().write(true).create_new(true).open(&path) {
            Ok(file) => return Ok((path, file)),
            Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => continue,
            Err(e) => return Err(format!("녹음 파일을 생성할 수 없습니다: {e}")),
        }
    }
    Err("녹음 파일 이름 충돌이 너무 많아 저장 경로를 생성할 수 없습니다.".to_string())
}

fn fail_recorder(
    failed: &AtomicBool,
    active: &AtomicBool,
    on_error: &mut Option<RecorderErrorCallback>,
    msg: String,
) -> String {
    failed.store(true, Ordering::Release);
    active.store(false, Ordering::Release);
    if let Some(cb) = on_error.take() {
        cb(msg.clone());
    }
    msg
}

#[allow(clippy::too_many_arguments)]
fn run_recorder_loop(
    rx: std_mpsc::Receiver<RecorderMsg>,
    path: PathBuf,
    file: File,
    mut encoder: mp3lame_encoder::Encoder,
    active: Arc<AtomicBool>,
    failed: Arc<AtomicBool>,
    aborted: Arc<AtomicBool>,
    written_samples: Arc<AtomicU64>,
    mut on_error: Option<RecorderErrorCallback>,
) -> Result<Option<PathBuf>, String> {
    let mut writer = BufWriter::new(file);
    let mut converter_state: Option<(AudioFormat, EngineFormatConverter)> = None;
    let mut pcm_i16: Vec<i16> = Vec::new();
    let mut mp3_buf: Vec<u8> = Vec::new();
    let mut first_error: Option<String> = None;

    while let Ok(msg) = rx.recv() {
        if aborted.load(Ordering::Acquire) {
            break;
        }
        let chunk = match msg {
            RecorderMsg::Audio(chunk) => chunk,
            RecorderMsg::Finish => break,
            RecorderMsg::Abort => {
                aborted.store(true, Ordering::Release);
                break;
            }
        };
        let needs_reinit = match converter_state.as_ref() {
            Some((prev_fmt, _)) => prev_fmt != &chunk.format,
            None => true,
        };
        if needs_reinit {
            match EngineFormatConverter::new(chunk.format.clone()) {
                Ok(conv) => {
                    converter_state = Some((chunk.format.clone(), conv));
                }
                Err(e) => {
                    first_error = Some(fail_recorder(
                        &failed,
                        &active,
                        &mut on_error,
                        format!("오디오 포맷 변환기 초기화 실패: {e}"),
                    ));
                    break;
                }
            }
        }

        let Some((_, converter)) = converter_state.as_mut() else {
            continue;
        };
        let pcm_bytes = converter.convert(&chunk.data);
        let sample_count = pcm_bytes.len() / 2;
        if sample_count == 0 {
            continue;
        }

        pcm_i16.clear();
        pcm_i16.reserve(sample_count);
        for pair in pcm_bytes.chunks_exact(2) {
            pcm_i16.push(i16::from_le_bytes([pair[0], pair[1]]));
        }

        mp3_buf.clear();
        mp3_buf.reserve(mp3lame_encoder::max_required_buffer_size(pcm_i16.len()));
        match encoder.encode_to_vec(MonoPcm(&pcm_i16), &mut mp3_buf) {
            Ok(encoded_len) => {
                if encoded_len > 0 {
                    if let Err(e) = writer.write_all(&mp3_buf[..encoded_len]) {
                        first_error = Some(fail_recorder(
                            &failed,
                            &active,
                            &mut on_error,
                            format!("MP3 파일 쓰기 실패: {e}"),
                        ));
                        break;
                    }
                }
                written_samples.fetch_add(pcm_i16.len() as u64, Ordering::Relaxed);
            }
            Err(e) => {
                first_error = Some(fail_recorder(
                    &failed,
                    &active,
                    &mut on_error,
                    format!("MP3 인코딩 실패: {e}"),
                ));
                break;
            }
        }
    }

    active.store(false, Ordering::Release);

    if aborted.load(Ordering::Acquire) {
        drop(writer);
        let _ = fs::remove_file(&path);
        return Ok(None);
    }

    if let Some(err_msg) = first_error {
        drop(writer);
        if written_samples.load(Ordering::Relaxed) == 0 {
            let _ = fs::remove_file(&path);
        }
        return Err(err_msg);
    }

    if written_samples.load(Ordering::Relaxed) == 0 {
        drop(writer);
        let _ = fs::remove_file(&path);
        return Ok(None);
    }

    mp3_buf.clear();
    mp3_buf.reserve(mp3lame_encoder::max_required_buffer_size(0));
    if let Err(e) = encoder.flush_to_vec::<FlushNoGap>(&mut mp3_buf) {
        let msg = fail_recorder(
            &failed,
            &active,
            &mut on_error,
            format!("MP3 플러시 실패: {e}"),
        );
        drop(writer);
        return Err(msg);
    }
    if !mp3_buf.is_empty() {
        if let Err(e) = writer.write_all(&mp3_buf) {
            let msg = fail_recorder(
                &failed,
                &active,
                &mut on_error,
                format!("MP3 파일 쓰기 실패: {e}"),
            );
            drop(writer);
            return Err(msg);
        }
    }
    if let Err(e) = writer.flush() {
        let msg = fail_recorder(
            &failed,
            &active,
            &mut on_error,
            format!("MP3 파일 플러시 실패: {e}"),
        );
        drop(writer);
        return Err(msg);
    }
    if let Err(e) = writer.get_ref().sync_all() {
        let msg = fail_recorder(
            &failed,
            &active,
            &mut on_error,
            format!("MP3 파일 동기화 실패: {e}"),
        );
        drop(writer);
        return Err(msg);
    }

    drop(writer);
    Ok(Some(path))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn has_valid_mp3_sync_or_id3(bytes: &[u8]) -> bool {
        if bytes.starts_with(b"ID3") {
            return true;
        }
        bytes
            .windows(2)
            .any(|w| w[0] == 0xFF && (w[1] & 0xE0) == 0xE0)
    }

    fn make_sine_48khz_stereo_f32(seconds: f32, freq_hz: f32) -> Vec<u8> {
        let frames = (48_000.0 * seconds) as usize;
        let mut buf = Vec::with_capacity(frames * 8);
        for i in 0..frames {
            let s = ((i as f32 * freq_hz * 2.0 * std::f32::consts::PI) / 48_000.0).sin() * 0.4;
            buf.extend_from_slice(&s.to_le_bytes());
            buf.extend_from_slice(&s.to_le_bytes());
        }
        buf
    }

    fn make_sine_16khz_mono_i16(seconds: f32, freq_hz: f32) -> Vec<u8> {
        let frames = (16_000.0 * seconds) as usize;
        let mut buf = Vec::with_capacity(frames * 2);
        for i in 0..frames {
            let s = ((i as f32 * freq_hz * 2.0 * std::f32::consts::PI) / 16_000.0).sin() * 0.4;
            let sample = (s.clamp(-1.0, 1.0) * 32767.0).round() as i16;
            buf.extend_from_slice(&sample.to_le_bytes());
        }
        buf
    }

    #[test]
    fn encodes_sine_wave_48khz_stereo_and_16khz_mono_to_valid_mp3() {
        let dir = std::env::temp_dir().join(format!("ali_rec_test_{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();

        // 1) 48kHz stereo f32 (1 second)
        let rec48 = Mp3Recorder::start_in_dir(&dir, "sine48", None).unwrap();
        assert!(rec48.is_recording());
        let sink48 = rec48.sink();
        let fmt48 = AudioFormat {
            sample_rate: 48_000,
            channels: 2,
            bits_per_sample: 32,
            is_float: true,
        };
        let pcm48 = make_sine_48khz_stereo_f32(1.0, 440.0);
        for chunk in pcm48.chunks(480 * 8) {
            sink48.try_push(&fmt48, chunk);
        }
        let path48 = rec48.finish().unwrap().expect("expected mp3 path");
        assert!(path48.exists());
        let bytes48 = fs::read(&path48).unwrap();
        assert!(bytes48.len() > 500, "unexpected small mp3 size: {}", bytes48.len());
        assert!(has_valid_mp3_sync_or_id3(&bytes48));

        // 2) 16kHz mono i16 (1 second)
        let rec16 = Mp3Recorder::start_in_dir(&dir, "sine16", None).unwrap();
        let sink16 = rec16.sink();
        let fmt16 = AudioFormat::target_pcm16();
        let pcm16 = make_sine_16khz_mono_i16(1.0, 440.0);
        for chunk in pcm16.chunks(320 * 2) {
            sink16.try_push(&fmt16, chunk);
        }
        let path16 = rec16.finish().unwrap().expect("expected mp3 path");
        assert!(path16.exists());
        let bytes16 = fs::read(&path16).unwrap();
        assert!(bytes16.len() > 500, "unexpected small mp3 size: {}", bytes16.len());
        assert!(has_valid_mp3_sync_or_id3(&bytes16));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn zero_samples_captured_deletes_empty_file_and_returns_none() {
        let dir = std::env::temp_dir().join(format!("ali_rec_empty_{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();

        let rec = Mp3Recorder::start_in_dir(&dir, "ALI_empty", None).unwrap();
        let created_path = rec.path().to_path_buf();
        assert!(created_path.exists());

        let finished = rec.finish().unwrap();
        assert_eq!(finished, None);
        assert!(!created_path.exists(), "empty mp3 file must be deleted");

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn collision_safety_appends_suffix_without_overwriting_existing() {
        let dir = std::env::temp_dir().join(format!("ali_rec_coll_{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();

        let existing = dir.join("ALI_test.mp3");
        fs::write(&existing, b"ORIGINAL-DATA").unwrap();

        let rec = Mp3Recorder::start_in_dir(&dir, "ALI_test", None).unwrap();
        assert_eq!(rec.path(), dir.join("ALI_test-2.mp3"));
        let sink = rec.sink();
        let pcm16 = make_sine_16khz_mono_i16(0.5, 440.0);
        sink.try_push(&AudioFormat::target_pcm16(), &pcm16);

        let saved = rec.finish().unwrap().expect("expected collision-free file");
        assert_eq!(saved, dir.join("ALI_test-2.mp3"));
        assert_eq!(fs::read(&existing).unwrap(), b"ORIGINAL-DATA");
        assert!(fs::read(&saved).unwrap().len() > 500);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn mid_session_format_change_finishes_cleanly_into_single_valid_mp3() {
        let dir = std::env::temp_dir().join(format!("ali_rec_switch_{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();

        let rec = Mp3Recorder::start_in_dir(&dir, "ALI_switch", None).unwrap();
        let sink = rec.sink();

        let fmt48 = AudioFormat {
            sample_rate: 48_000,
            channels: 2,
            bits_per_sample: 32,
            is_float: true,
        };
        let pcm48 = make_sine_48khz_stereo_f32(0.6, 440.0);
        for chunk in pcm48.chunks(480 * 8) {
            sink.try_push(&fmt48, chunk);
        }

        let fmt16 = AudioFormat::target_pcm16();
        let pcm16 = make_sine_16khz_mono_i16(0.6, 880.0);
        for chunk in pcm16.chunks(320 * 2) {
            sink.try_push(&fmt16, chunk);
        }

        let saved = rec.finish().unwrap().expect("expected combined mp3");
        assert!(saved.exists());
        let bytes = fs::read(&saved).unwrap();
        assert!(bytes.len() > 1000);
        assert!(has_valid_mp3_sync_or_id3(&bytes));

        let _ = fs::remove_dir_all(&dir);
    }
}
