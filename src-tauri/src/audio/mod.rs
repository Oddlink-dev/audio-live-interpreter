pub mod devices;
pub mod policy_config;
pub mod recorder;
pub mod session;
pub mod wasapi_io;

use std::collections::VecDeque;
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use rubato::{
    Resampler, SincFixedIn, SincInterpolationParameters, SincInterpolationType, WindowFunction,
};
use tokio::sync::Notify;

pub const TARGET_SAMPLE_RATE: u32 = 16_000;
pub const TARGET_CHANNELS: u16 = 1;
pub const TARGET_BITS_PER_SAMPLE: u16 = 16;
pub const ENGINE_QUEUE_CAPACITY: usize = 300;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AudioFormat {
    pub sample_rate: u32,
    pub channels: u16,
    pub bits_per_sample: u16,
    pub is_float: bool,
}

impl AudioFormat {
    pub fn target_pcm16() -> Self {
        Self {
            sample_rate: TARGET_SAMPLE_RATE,
            channels: TARGET_CHANNELS,
            bits_per_sample: TARGET_BITS_PER_SAMPLE,
            is_float: false,
        }
    }

    pub fn is_supported(&self) -> bool {
        self.sample_rate > 0
            && self.channels > 0
            && ((self.is_float && self.bits_per_sample == 32)
                || (!self.is_float && self.bits_per_sample == 16))
    }

    pub fn block_align(&self) -> usize {
        self.channels as usize * (self.bits_per_sample as usize / 8)
    }

    pub fn avg_bytes_per_sec(&self) -> u64 {
        self.sample_rate as u64 * self.block_align() as u64
    }
}

#[derive(Debug, Clone)]
pub struct AudioChunk {
    pub sequence: u64,
    pub captured_at: Duration,
    pub data: Vec<u8>,
}

/// 캡처 콜백이 데이터를 받은 시각(`delivered_at`)에서 청크 길이만큼 빼서 청크 시작 시각을 계산한다.
/// 0 아래로 내려가지 않는다.
pub fn chunk_start(delivered_at: Duration, byte_count: usize, format: &AudioFormat) -> Duration {
    let bps = format.avg_bytes_per_sec();
    if bps == 0 || byte_count == 0 {
        return delivered_at;
    }
    let secs = byte_count as f64 / bps as f64;
    let delta = Duration::from_secs_f64(secs);
    delivered_at.saturating_sub(delta)
}

/// 0.0..=1.0 범위의 오디오 피크 계산. 지원하지 않는 포맷이면 0.0.
pub fn peak(source: &[u8], format: &AudioFormat) -> f32 {
    if !format.is_supported() {
        return 0.0;
    }
    let bytes_per_sample = (format.bits_per_sample / 8) as usize;
    let mut max_abs = 0.0f32;
    for chunk in source.chunks_exact(bytes_per_sample) {
        let sample = read_sample_f32(chunk, format.is_float).abs();
        if sample > max_abs {
            max_abs = sample;
        }
    }
    max_abs.min(1.0)
}

#[inline]
fn read_sample_f32(bytes: &[u8], is_float: bool) -> f32 {
    if is_float {
        f32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]])
    } else {
        i16::from_le_bytes([bytes[0], bytes[1]]) as f32 / 32768.0
    }
}

#[inline]
fn f32_to_pcm16(sample: f32) -> i16 {
    let clamped = sample.clamp(-1.0, 1.0);
    (clamped * 32767.0).round() as i16
}

/// 비차단 bounded 오디오 큐 (`DropOldest` + `Notify`).
/// 캡처 콜백 스레드에서 절대 대기하지 않고 O(1) 삽입만 수행한다.
pub struct BoundedAudioQueue {
    capacity: usize,
    inner: Mutex<VecDeque<AudioChunk>>,
    len: AtomicUsize,
    dropped: AtomicU64,
    closed: AtomicBool,
    notify: Notify,
}

impl BoundedAudioQueue {
    pub fn new(capacity: usize) -> Arc<Self> {
        let cap = capacity.max(1);
        Arc::new(Self {
            capacity: cap,
            inner: Mutex::new(VecDeque::with_capacity(cap)),
            len: AtomicUsize::new(0),
            dropped: AtomicU64::new(0),
            closed: AtomicBool::new(false),
            notify: Notify::new(),
        })
    }

    pub fn capacity(&self) -> usize {
        self.capacity
    }

    pub fn len(&self) -> usize {
        self.len.load(Ordering::Acquire)
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    pub fn dropped_count(&self) -> u64 {
        self.dropped.load(Ordering::Relaxed)
    }

    /// 가득 차면 가장 오래된 청크를 버리고(`DropOldest`) 새 청크를 넣는다.
    pub fn try_write(&self, chunk: AudioChunk) -> bool {
        if self.closed.load(Ordering::Acquire) {
            return false;
        }
        let Ok(mut guard) = self.inner.lock() else {
            return false;
        };
        if self.closed.load(Ordering::Acquire) {
            return false;
        }
        if guard.len() >= self.capacity {
            guard.pop_front();
            self.dropped.fetch_add(1, Ordering::Relaxed);
        }
        guard.push_back(chunk);
        self.len.store(guard.len(), Ordering::Release);
        drop(guard);
        self.notify.notify_one();
        true
    }

    pub fn close(&self) {
        self.closed.store(true, Ordering::Release);
        self.notify.notify_waiters();
    }

    pub async fn read_next(&self) -> Option<AudioChunk> {
        loop {
            if let Ok(mut guard) = self.inner.lock() {
                if let Some(chunk) = guard.pop_front() {
                    self.len.store(guard.len(), Ordering::Release);
                    return Some(chunk);
                }
            }
            if self.closed.load(Ordering::Acquire) {
                return None;
            }
            self.notify.notified().await;
        }
    }
}

/// 캡처 믹스 포맷 -> 엔진 입력 포맷(16kHz mono PCM16 LE) 단일 변환 지점.
/// - `source.sample_rate == 16000`이면 채널/비트 깊이와 무관하게 `rubato` 리샘플러를 완전히 우회한다.
/// - `source.sample_rate != 16000`이면 `rubato 0.16` `SincFixedIn`으로 스트리밍 리샘플링한다.
pub struct EngineFormatConverter {
    source: AudioFormat,
    pass_through: bool,
    resampler: Option<SincFixedIn<f32>>,
    resampler_chunk_size: usize,
    staging_mono: Vec<f32>,
}

impl EngineFormatConverter {
    const RESAMPLE_CHUNK_FRAMES: usize = 256;

    pub fn new(source: AudioFormat) -> Result<Self, String> {
        if !source.is_supported() {
            return Err(format!("지원하지 않는 캡처 형식입니다: {source:?}"));
        }

        let pass_through = source.sample_rate == TARGET_SAMPLE_RATE
            && source.channels == TARGET_CHANNELS
            && !source.is_float
            && source.bits_per_sample == TARGET_BITS_PER_SAMPLE;

        let resampler = if source.sample_rate == TARGET_SAMPLE_RATE {
            // 16kHz 입력은 채널 수·비트 깊이와 무관하게 리샘플러를 완전히 우회한다.
            None
        } else {
            let ratio = TARGET_SAMPLE_RATE as f64 / source.sample_rate as f64;
            let params = SincInterpolationParameters {
                sinc_len: 64,
                f_cutoff: 0.95,
                interpolation: SincInterpolationType::Linear,
                oversampling_factor: 128,
                window: WindowFunction::BlackmanHarris2,
            };
            let r = SincFixedIn::<f32>::new(
                ratio,
                1.5,
                params,
                Self::RESAMPLE_CHUNK_FRAMES,
                1,
            )
            .map_err(|e| format!("리샘플러 초기화 실패: {e}"))?;
            Some(r)
        };

        Ok(Self {
            source,
            pass_through,
            resampler,
            resampler_chunk_size: Self::RESAMPLE_CHUNK_FRAMES,
            staging_mono: Vec::with_capacity(Self::RESAMPLE_CHUNK_FRAMES * 4),
        })
    }

    pub fn uses_resampler(&self) -> bool {
        self.resampler.is_some()
    }

    pub fn is_pass_through(&self) -> bool {
        self.pass_through
    }

    /// 임의 길이 캡처 청크를 16kHz mono PCM16 LE 바이트로 스트리밍 변환한다.
    /// 입력이 리샘플러 블록보다 짧으면 빈 Vec를 반환하고 내부 버퍼에 누적한다.
    pub fn convert(&mut self, source_bytes: &[u8]) -> Vec<u8> {
        if self.pass_through {
            return source_bytes.to_vec();
        }

        let mono = self.to_mono_f32(source_bytes);
        if mono.is_empty() {
            return Vec::new();
        }

        let Some(resampler) = self.resampler.as_mut() else {
            // sample_rate == 16000: 모노 믹스다운 후 바로 PCM16 LE 변환
            let mut out = Vec::with_capacity(mono.len() * 2);
            for s in mono {
                out.extend_from_slice(&f32_to_pcm16(s).to_le_bytes());
            }
            return out;
        };

        self.staging_mono.extend_from_slice(&mono);
        let mut out_pcm = Vec::new();
        while self.staging_mono.len() >= self.resampler_chunk_size {
            let block: Vec<f32> = self.staging_mono.drain(..self.resampler_chunk_size).collect();
            if let Ok(resampled) = resampler.process(&[block], None) {
                if let Some(ch0) = resampled.first() {
                    out_pcm.reserve(ch0.len() * 2);
                    for &s in ch0 {
                        out_pcm.extend_from_slice(&f32_to_pcm16(s).to_le_bytes());
                    }
                }
            }
        }
        out_pcm
    }

    fn to_mono_f32(&self, source_bytes: &[u8]) -> Vec<f32> {
        let channels = self.source.channels as usize;
        let bytes_per_sample = (self.source.bits_per_sample / 8) as usize;
        let frame_bytes = bytes_per_sample * channels;
        if frame_bytes == 0 {
            return Vec::new();
        }

        let frames = source_bytes.len() / frame_bytes;
        let mut mono = Vec::with_capacity(frames);
        for f in 0..frames {
            let frame_start = f * frame_bytes;
            let mut sum = 0.0f32;
            for c in 0..channels {
                let s_start = frame_start + c * bytes_per_sample;
                sum += read_sample_f32(
                    &source_bytes[s_start..s_start + bytes_per_sample],
                    self.source.is_float,
                );
            }
            mono.push(sum / channels as f32);
        }
        mono
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn queue_drop_oldest_never_exceeds_capacity_and_counts_drops() {
        let q = BoundedAudioQueue::new(3);
        for seq in 1..=5u64 {
            assert!(q.try_write(AudioChunk {
                sequence: seq,
                captured_at: Duration::from_millis(seq * 10),
                data: vec![seq as u8],
            }));
        }
        assert_eq!(q.len(), 3);
        assert_eq!(q.dropped_count(), 2);

        let rt = tokio::runtime::Builder::new_current_thread()
            .build()
            .unwrap();
        let seqs: Vec<u64> = rt.block_on(async {
            q.close();
            let mut v = Vec::new();
            while let Some(c) = q.read_next().await {
                v.push(c.sequence);
            }
            v
        });
        assert_eq!(seqs, vec![3, 4, 5]);
    }

    #[test]
    fn format_converter_bypasses_rubato_at_16khz_and_resamples_48khz() {
        // 16kHz 1ch i16 -> 패스스루 & rubato 미사용
        let pass = EngineFormatConverter::new(AudioFormat {
            sample_rate: 16_000,
            channels: 1,
            bits_per_sample: 16,
            is_float: false,
        })
        .unwrap();
        assert!(pass.is_pass_through());
        assert!(!pass.uses_resampler());

        // 16kHz 2ch f32 -> rubato 우회 + 모노 PCM16 변환
        let mut stereo16 = EngineFormatConverter::new(AudioFormat {
            sample_rate: 16_000,
            channels: 2,
            bits_per_sample: 32,
            is_float: true,
        })
        .unwrap();
        assert!(!stereo16.is_pass_through());
        assert!(!stereo16.uses_resampler());

        let mut in_bytes = Vec::new();
        // 2 frames stereo: (0.5, -0.5) -> 0.0; (0.5, 0.5) -> 0.5
        for s in [0.5f32, -0.5, 0.5, 0.5] {
            in_bytes.extend_from_slice(&s.to_le_bytes());
        }
        let out = stereo16.convert(&in_bytes);
        assert_eq!(out.len(), 4);
        assert_eq!(i16::from_le_bytes([out[0], out[1]]), 0);
        assert!(i16::from_le_bytes([out[2], out[3]]) > 16_000);

        // 48kHz 2ch f32 -> rubato SincFixedIn 사용 (3:1 다운샘플링)
        let mut conv48 = EngineFormatConverter::new(AudioFormat {
            sample_rate: 48_000,
            channels: 2,
            bits_per_sample: 32,
            is_float: true,
        })
        .unwrap();
        assert!(conv48.uses_resampler());

        let mut buf48 = Vec::with_capacity(4800 * 8);
        for i in 0..4800usize {
            let v = ((i as f32 * 440.0 * 2.0 * std::f32::consts::PI) / 48_000.0).sin() * 0.5;
            buf48.extend_from_slice(&v.to_le_bytes());
            buf48.extend_from_slice(&v.to_le_bytes());
        }
        let pcm16 = conv48.convert(&buf48);
        // ~1600 samples * 2 bytes = ~3200 bytes (약간의 블록 잔여 포함)
        assert!(pcm16.len() >= 2800 && pcm16.len() <= 3400);

        // 44.1kHz arbitrary chunk sizes (441 frames per chunk = 10ms)
        let mut conv441 = EngineFormatConverter::new(AudioFormat {
            sample_rate: 44_100,
            channels: 1,
            bits_per_sample: 16,
            is_float: false,
        })
        .unwrap();
        assert!(conv441.uses_resampler());
        let chunk_441 = vec![0u8; 441 * 2];
        let mut total_bytes = 0usize;
        for _ in 0..10 {
            total_bytes += conv441.convert(&chunk_441).len();
        }
        assert!(total_bytes >= 2800 && total_bytes <= 3400);
    }
}
