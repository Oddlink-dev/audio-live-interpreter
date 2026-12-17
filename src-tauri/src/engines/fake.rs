use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use chrono::{DateTime, Duration as ChronoDuration, Utc};
use tokio::sync::mpsc;
use tokio::task::JoinHandle;

use crate::audio::AudioChunk;
use crate::captions::{CaptionSegment, CaptionUpdate};
use crate::engines::{BoxFuture, CancelToken, EngineEvent, SpeechProvider};
use crate::ipc::{CaptionState, EngineStatus, TranslationState};

const STEP_GAP: Duration = Duration::from_millis(250);
const FILLER: &str = "Sample caption sentence ";

#[derive(Debug, Clone)]
pub struct FakeScriptStep {
    pub delay: Duration,
    pub update: CaptionUpdate,
}

/// 데모 스크립트 생성기 (`FakeScripts::Demo`).
/// 40문장, 250ms 간격, `i%4==0` 번역 지연, `i==10` 병합 Replace, `i==15` 분할 Replace 포함.
pub fn build_demo_script(id_prefix: &str, sentence_count: usize) -> Vec<FakeScriptStep> {
    let mut steps = Vec::new();
    let now = Utc::now();
    let mut deferred: Vec<(CaptionSegment, String)> = Vec::new();

    let id_of = |n: usize| format!("{id_prefix}S-{n:04}");

    for i in 0..sentence_count {
        let id = id_of(i);
        let source = source_for(i);
        let target = target_for(i);
        let at = now + ChronoDuration::seconds(i as i64);

        // (a) 원문 절반, 번역 대기
        steps.push(FakeScriptStep {
            delay: STEP_GAP,
            update: CaptionUpdate::upsert(vec![make_seg(
                &id,
                head(&source),
                CaptionState::Partial,
                TranslationState::Pending,
                None,
                at,
            )]),
        });

        for (pending, pending_target) in deferred.drain(..) {
            let mut resolved = pending;
            resolved.translation_state = TranslationState::Final;
            resolved.target_text = Some(pending_target);
            steps.push(FakeScriptStep {
                delay: STEP_GAP,
                update: CaptionUpdate::upsert(vec![resolved]),
            });
        }

        // (b) 원문 전체, 번역 절반
        steps.push(FakeScriptStep {
            delay: STEP_GAP,
            update: CaptionUpdate::upsert(vec![make_seg(
                &id,
                &source,
                CaptionState::Partial,
                TranslationState::Partial,
                Some(head(&target)),
                at,
            )]),
        });

        if i % 4 == 0 {
            // (c1) 원문 확정, 번역 대기
            let source_final = make_seg(
                &id,
                &source,
                CaptionState::Final,
                TranslationState::Pending,
                None,
                at,
            );
            steps.push(FakeScriptStep {
                delay: STEP_GAP,
                update: CaptionUpdate::upsert(vec![source_final.clone()]),
            });
            if i + 1 == sentence_count {
                let mut done = source_final;
                done.translation_state = TranslationState::Final;
                done.target_text = Some(target);
                steps.push(FakeScriptStep {
                    delay: STEP_GAP,
                    update: CaptionUpdate::upsert(vec![done]),
                });
            } else {
                deferred.push((source_final, target));
            }
        } else {
            // (c) 원문·번역 확정
            steps.push(FakeScriptStep {
                delay: STEP_GAP,
                update: CaptionUpdate::upsert(vec![make_seg(
                    &id,
                    &source,
                    CaptionState::Final,
                    TranslationState::Final,
                    Some(&target),
                    at,
                )]),
            });

            if i == 10 {
                // 병합: S-0009 + S-0010 -> S-0009
                let merged = make_seg(
                    &id_of(9),
                    &format!("{} {}", source_for(9), source_for(10)),
                    CaptionState::Final,
                    TranslationState::Final,
                    Some(&format!("{} {}", target_for(9), target_for(10))),
                    at,
                );
                steps.push(FakeScriptStep {
                    delay: STEP_GAP,
                    update: CaptionUpdate::replace(vec![id_of(9), id_of(10)], vec![merged]),
                });
            }

            if i == 15 {
                // 분할: S-0015 -> S-0015-1, S-0015-2
                let mid = floor_char_boundary(&source, source.len() / 2);
                steps.push(FakeScriptStep {
                    delay: STEP_GAP,
                    update: CaptionUpdate::replace(
                        vec![id.clone()],
                        vec![
                            make_seg(
                                &format!("{id}-1"),
                                &source[..mid],
                                CaptionState::Final,
                                TranslationState::Final,
                                Some(&format!("{target} (1)")),
                                at,
                            ),
                            make_seg(
                                &format!("{id}-2"),
                                &source[mid..],
                                CaptionState::Final,
                                TranslationState::Final,
                                Some(&format!("{target} (2)")),
                                at,
                            ),
                        ],
                    ),
                });
            }
        }
    }

    steps
}

fn source_for(i: usize) -> String {
    if i % 5 == 0 {
        format!("{}{}", FILLER.repeat(20), i)
    } else if i % 7 == 0 {
        format!("Short source {i}")
    } else {
        format!("Medium length source {i}")
    }
}

fn target_for(i: usize) -> String {
    if i % 5 == 0 {
        format!("짧은 번역 {i}")
    } else if i % 7 == 0 {
        format!("{}{}", "긴 번역 문장입니다 ".repeat(20), i)
    } else {
        format!("중간 길이 번역 {i}입니다")
    }
}

fn head(text: &str) -> &str {
    let mid = floor_char_boundary(text, text.len() / 2);
    &text[..mid]
}

fn floor_char_boundary(s: &str, mut idx: usize) -> usize {
    if idx >= s.len() {
        return s.len();
    }
    while idx > 0 && !s.is_char_boundary(idx) {
        idx -= 1;
    }
    idx
}

fn make_seg(
    id: &str,
    source: &str,
    source_state: CaptionState,
    translation_state: TranslationState,
    target: Option<&str>,
    updated_at: DateTime<Utc>,
) -> CaptionSegment {
    CaptionSegment {
        sentence_id: id.to_string(),
        source_text: source.to_string(),
        source_state,
        updated_at,
        target_text: target.map(str::to_string),
        translation_state,
        source_language: Some("en".to_string()),
        engine_name: Some("가짜 엔진".to_string()),
        audio_start: None,
        audio_end: None,
    }
}

static FAKE_INSTANCE_SEQ: AtomicU64 = AtomicU64::new(0);

pub struct FakeSpeechProvider {
    script: Vec<FakeScriptStep>,
    state: Arc<Mutex<FakeState>>,
}

struct FakeState {
    status: EngineStatus,
    cancel: Option<CancelToken>,
    task: Option<JoinHandle<()>>,
    received_bytes: u64,
}

impl FakeSpeechProvider {
    pub fn new(script: Vec<FakeScriptStep>) -> Self {
        Self {
            script,
            state: Arc::new(Mutex::new(FakeState {
                status: EngineStatus::Stopped,
                cancel: None,
                task: None,
                received_bytes: 0,
            })),
        }
    }

    pub fn create_demo() -> Self {
        let n = FAKE_INSTANCE_SEQ.fetch_add(1, Ordering::Relaxed) + 1;
        Self::new(build_demo_script(&format!("F{n}-"), 40))
    }

    pub fn received_bytes(&self) -> u64 {
        self.state.lock().map(|s| s.received_bytes).unwrap_or(0)
    }
}

impl SpeechProvider for FakeSpeechProvider {
    fn name(&self) -> &'static str {
        "가짜 엔진"
    }

    fn status(&self) -> EngineStatus {
        self.state
            .lock()
            .map(|s| s.status)
            .unwrap_or(EngineStatus::Stopped)
    }

    fn start(
        &self,
        events_tx: mpsc::UnboundedSender<EngineEvent>,
        ct: CancelToken,
    ) -> BoxFuture<'_, Result<(), String>> {
        let script = self.script.clone();
        let state = self.state.clone();
        Box::pin(async move {
            if ct.is_cancelled() {
                return Err("취소되었습니다.".to_string());
            }

            let internal_cancel = CancelToken::new();
            {
                let mut guard = state.lock().map_err(|_| "상태 잠금 실패".to_string())?;
                if guard.task.is_some() {
                    return Err("이미 시작된 엔진입니다.".to_string());
                }
                guard.status = EngineStatus::Running;
                guard.cancel = Some(internal_cancel.clone());
            }

            let _ = events_tx.send(EngineEvent::Status {
                status: EngineStatus::Running,
                message: None,
            });

            let state_for_task = state.clone();
            let handle = tokio::spawn(async move {
                for step in script {
                    tokio::select! {
                        _ = internal_cancel.cancelled() => return,
                        _ = ct.cancelled() => return,
                        _ = tokio::time::sleep(step.delay) => {}
                    }
                    if internal_cancel.is_cancelled() || ct.is_cancelled() {
                        return;
                    }
                    let _ = events_tx.send(EngineEvent::Caption(step.update));
                }
                if let Ok(guard) = state_for_task.lock() {
                    if guard.status == EngineStatus::Running {
                        // 스크립트가 끝나도 세션이 중지될 때까지 Running 유지 (WPF 동일)
                        let _ = &guard;
                    }
                }
            });

            if let Ok(mut guard) = state.lock() {
                guard.task = Some(handle);
            }
            Ok(())
        })
    }

    fn send_audio(&self, chunk: AudioChunk) -> BoxFuture<'_, Result<(), String>> {
        let state = self.state.clone();
        Box::pin(async move {
            if let Ok(mut guard) = state.lock() {
                guard.received_bytes += chunk.data.len() as u64;
            }
            Ok(())
        })
    }

    fn stop(&self) -> BoxFuture<'_, ()> {
        let state = self.state.clone();
        Box::pin(async move {
            let (cancel, task) = {
                let Ok(mut guard) = state.lock() else {
                    return;
                };
                (guard.cancel.take(), guard.task.take())
            };
            if let Some(c) = cancel {
                c.cancel();
            }
            if let Some(t) = task {
                let _ = t.await;
            }
            if let Ok(mut guard) = state.lock() {
                guard.status = EngineStatus::Stopped;
            }
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn demo_script_contains_40_sentences_deferred_merge_and_split() {
        let script = build_demo_script("F1-", 40);
        // 40문장 * 최소 3단계 이상 + 병합 + 분할
        assert!(script.len() >= 120);

        let has_merge = script.iter().any(|s| {
            s.update.replaces_ids == vec!["F1-S-0009".to_string(), "F1-S-0010".to_string()]
        });
        let has_split = script.iter().any(|s| {
            s.update.replaces_ids == vec!["F1-S-0015".to_string()]
                && s.update.segments.len() == 2
        });
        assert!(has_merge);
        assert!(has_split);
    }

    #[tokio::test]
    async fn fake_provider_streams_and_stops_cleanly() {
        let steps = vec![FakeScriptStep {
            delay: Duration::from_millis(5),
            update: CaptionUpdate::upsert(vec![make_seg(
                "F0-S-0001",
                "hello",
                CaptionState::Final,
                TranslationState::Final,
                Some("안녕"),
                Utc::now(),
            )]),
        }];
        let provider = FakeSpeechProvider::new(steps);
        let (tx, mut rx) = mpsc::unbounded_channel();
        provider.start(tx, CancelToken::new()).await.unwrap();

        let mut got_caption = false;
        while let Ok(Some(ev)) = tokio::time::timeout(Duration::from_millis(200), rx.recv()).await
        {
            if let EngineEvent::Caption(u) = ev {
                assert_eq!(u.segments[0].source_text, "hello");
                got_caption = true;
                break;
            }
        }
        assert!(got_caption);
        provider.stop().await;
        assert_eq!(provider.status(), EngineStatus::Stopped);
    }
}
