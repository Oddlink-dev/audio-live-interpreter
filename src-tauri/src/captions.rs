use std::collections::HashSet;
use std::time::Duration;

use chrono::{DateTime, Local, Utc};

use crate::ipc::{CaptionRowDto, CaptionState, TranslationState};

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CaptionSegment {
    pub sentence_id: String,
    pub source_text: String,
    pub source_state: CaptionState,
    pub updated_at: DateTime<Utc>,
    pub target_text: Option<String>,
    pub translation_state: TranslationState,
    pub source_language: Option<String>,
    pub engine_name: Option<String>,
    pub audio_start: Option<Duration>,
    pub audio_end: Option<Duration>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CaptionUpdate {
    pub segments: Vec<CaptionSegment>,
    pub replaces_ids: Vec<String>,
}

impl CaptionUpdate {
    pub fn upsert(segments: Vec<CaptionSegment>) -> Self {
        Self {
            segments,
            replaces_ids: Vec::new(),
        }
    }

    pub fn replace(replaces_ids: Vec<String>, segments: Vec<CaptionSegment>) -> Self {
        Self {
            segments,
            replaces_ids,
        }
    }

    /// `SourceState == Final`이고 `AudioEnd`가 있는 세그먼트 중 `arrived_at - AudioEnd` 최댓값(ms).
    pub fn final_latency_ms(&self, arrived_at: Duration) -> Option<i64> {
        let mut latest: Option<i64> = None;
        for seg in &self.segments {
            if seg.source_state != CaptionState::Final {
                continue;
            }
            let Some(audio_end) = seg.audio_end else {
                continue;
            };
            let diff_ms = if arrived_at >= audio_end {
                (arrived_at - audio_end).as_millis() as i64
            } else {
                -((audio_end - arrived_at).as_millis() as i64)
            };
            latest = Some(match latest {
                Some(prev) if prev >= diff_ms => prev,
                _ => diff_ms,
            });
        }
        latest
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CaptionRow {
    pub sentence_id: String,
    pub source_text: String,
    pub source_state: CaptionState,
    pub target_text: Option<String>,
    pub translation_state: TranslationState,
    pub source_language: Option<String>,
    pub engine_name: Option<String>,
    pub audio_start: Option<Duration>,
    pub audio_end: Option<Duration>,
    pub updated_at: DateTime<Utc>,
    pub source_finalized_at: Option<DateTime<Utc>>,
    pub translation_finalized_at: Option<DateTime<Utc>>,
}

impl CaptionRow {
    pub fn from_segment(segment: CaptionSegment) -> Self {
        let source_finalized_at = (segment.source_state == CaptionState::Final).then_some(segment.updated_at);
        let translation_finalized_at =
            (segment.translation_state == TranslationState::Final).then_some(segment.updated_at);
        Self {
            sentence_id: segment.sentence_id,
            source_text: segment.source_text,
            source_state: segment.source_state,
            target_text: segment.target_text,
            translation_state: segment.translation_state,
            source_language: segment.source_language,
            engine_name: segment.engine_name,
            audio_start: segment.audio_start,
            audio_end: segment.audio_end,
            updated_at: segment.updated_at,
            source_finalized_at,
            translation_finalized_at,
        }
    }

    pub fn apply_from(&mut self, segment: &CaptionSegment) -> bool {
        if self.source_text == segment.source_text
            && self.source_state == segment.source_state
            && self.target_text == segment.target_text
            && self.translation_state == segment.translation_state
            && self.source_language == segment.source_language
            && self.engine_name == segment.engine_name
            && self.audio_start == segment.audio_start
            && self.audio_end == segment.audio_end
        {
            return false;
        }

        if self.source_state != segment.source_state {
            self.source_state = segment.source_state;
            self.source_finalized_at =
                (self.source_state == CaptionState::Final).then_some(segment.updated_at);
        }
        self.source_text = segment.source_text.clone();
        self.target_text = segment.target_text.clone();
        if self.translation_state != segment.translation_state {
            self.translation_state = segment.translation_state;
            self.translation_finalized_at =
                (self.translation_state == TranslationState::Final).then_some(segment.updated_at);
        }
        self.source_language = segment.source_language.clone();
        self.engine_name = segment.engine_name.clone();
        self.audio_start = segment.audio_start;
        self.audio_end = segment.audio_end;
        self.updated_at = segment.updated_at;
        true
    }

    /// 원문 Partial -> Interrupted, 번역 Pending/Partial -> Interrupted.
    pub fn interrupt(&mut self) -> bool {
        let mut changed = false;
        if self.source_state == CaptionState::Partial {
            self.source_state = CaptionState::Interrupted;
            changed = true;
        }
        if matches!(
            self.translation_state,
            TranslationState::Pending | TranslationState::Partial
        ) {
            self.translation_state = TranslationState::Interrupted;
            changed = true;
        }
        changed
    }

    pub fn to_dto(&self) -> CaptionRowDto {
        let ts = self
            .source_finalized_at
            .unwrap_or(self.updated_at)
            .with_timezone(&Local)
            .format("%H:%M:%S")
            .to_string();
        CaptionRowDto {
            sentence_id: self.sentence_id.clone(),
            source_text: self.source_text.clone(),
            source_state: self.source_state,
            target_text: self.target_text.clone(),
            translation_state: self.translation_state,
            source_language: self.source_language.clone(),
            engine_name: self.engine_name.clone(),
            timestamp: ts,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum CaptionError {
    DuplicateSentenceId,
    MissingTargetText,
    UnexpectedTargetText,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum CaptionApplyOutcome {
    NoChange,
    Upserted { revision: u64, rows: Vec<CaptionRow> },
    Reset { revision: u64, rows: Vec<CaptionRow> },
}

#[derive(Debug, Default)]
pub struct CaptionStore {
    rows: Vec<CaptionRow>,
    revision: u64,
}

impl CaptionStore {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn revision(&self) -> u64 {
        self.revision
    }

    pub fn rows(&self) -> &[CaptionRow] {
        &self.rows
    }

    pub fn clear(&mut self) -> u64 {
        self.rows.clear();
        self.revision += 1;
        self.revision
    }

    pub fn apply(&mut self, update: CaptionUpdate) -> Result<CaptionApplyOutcome, CaptionError> {
        validate_segments(&update.segments)?;
        if update.replaces_ids.is_empty() {
            let changed_rows = self.upsert_all(update.segments);
            if changed_rows.is_empty() {
                Ok(CaptionApplyOutcome::NoChange)
            } else {
                self.revision += 1;
                Ok(CaptionApplyOutcome::Upserted {
                    revision: self.revision,
                    rows: changed_rows,
                })
            }
        } else {
            let changed = self.replace_all(&update.replaces_ids, update.segments);
            if !changed {
                Ok(CaptionApplyOutcome::NoChange)
            } else {
                self.revision += 1;
                Ok(CaptionApplyOutcome::Reset {
                    revision: self.revision,
                    rows: self.rows.clone(),
                })
            }
        }
    }

    pub fn replace_all_segments(
        &mut self,
        segments: Vec<CaptionSegment>,
    ) -> Result<u64, CaptionError> {
        validate_segments(&segments)?;
        self.rows = segments.into_iter().map(CaptionRow::from_segment).collect();
        self.revision += 1;
        Ok(self.revision)
    }

    /// 현재 저장된 모든 자막 행의 원문·번역에 용어사전 치환을 일괄 적용한다.
    /// 변경된 행이 있으면 `(새 revision, 변경된 행 수)`를 반환한다.
    pub fn apply_glossary(&mut self, replacer: &crate::glossary::GlossaryReplacer) -> Option<(u64, usize)> {
        if replacer.is_empty() || self.rows.is_empty() {
            return None;
        }
        let mut changed_rows = 0usize;
        for row in &mut self.rows {
            let mut row_changed = false;
            if !row.source_text.is_empty() {
                let next_src = replacer.apply_to_text(&row.source_text);
                if next_src != row.source_text {
                    row.source_text = next_src;
                    row_changed = true;
                }
            }
            if let Some(tgt) = &row.target_text {
                if !tgt.is_empty() {
                    let next_tgt = replacer.apply_to_text(tgt);
                    if &next_tgt != tgt {
                        row.target_text = Some(next_tgt);
                        row_changed = true;
                    }
                }
            }
            if row_changed {
                changed_rows += 1;
            }
        }
        if changed_rows == 0 {
            None
        } else {
            self.revision += 1;
            Some((self.revision, changed_rows))
        }
    }

    /// 열려 있는 행들을 `Interrupted`로 확정하고 변경된 행 목록과 새 리비전을 반환한다.
    pub fn finalize_open_rows(&mut self) -> Option<(u64, Vec<CaptionRow>)> {
        let mut updated = Vec::new();
        for row in &mut self.rows {
            if row.interrupt() {
                updated.push(row.clone());
            }
        }
        if updated.is_empty() {
            None
        } else {
            self.revision += 1;
            Some((self.revision, updated))
        }
    }

    fn upsert_all(&mut self, segments: Vec<CaptionSegment>) -> Vec<CaptionRow> {
        let mut changed = Vec::new();
        for seg in segments {
            if let Some(existing) = self.rows.iter_mut().find(|r| r.sentence_id == seg.sentence_id)
            {
                if existing.apply_from(&seg) {
                    changed.push(existing.clone());
                }
            } else {
                let row = CaptionRow::from_segment(seg);
                changed.push(row.clone());
                self.rows.push(row);
            }
        }
        changed
    }

    fn replace_all(&mut self, replaces_ids: &[String], segments: Vec<CaptionSegment>) -> bool {
        let targets: HashSet<&str> = replaces_ids.iter().map(String::as_str).collect();
        let mut insert_at = self.rows.len();
        let mut changed = false;

        for i in (0..self.rows.len()).rev() {
            if targets.contains(self.rows[i].sentence_id.as_str()) {
                self.rows.remove(i);
                insert_at = i;
                changed = true;
            }
        }

        for seg in segments {
            if let Some(existing) = self.rows.iter_mut().find(|r| r.sentence_id == seg.sentence_id)
            {
                changed |= existing.apply_from(&seg);
                continue;
            }
            let pos = insert_at.min(self.rows.len());
            self.rows.insert(pos, CaptionRow::from_segment(seg));
            insert_at = pos + 1;
            changed = true;
        }

        changed
    }
}

fn validate_segments(segments: &[CaptionSegment]) -> Result<(), CaptionError> {
    let mut ids = HashSet::with_capacity(segments.len());
    for seg in segments {
        if !ids.insert(seg.sentence_id.as_str()) {
            return Err(CaptionError::DuplicateSentenceId);
        }
        let translated = matches!(
            seg.translation_state,
            TranslationState::Partial | TranslationState::Final
        );
        if translated && seg.target_text.is_none() {
            return Err(CaptionError::MissingTargetText);
        }
        let untranslated = matches!(
            seg.translation_state,
            TranslationState::NotProvided | TranslationState::Pending
        );
        if untranslated && seg.target_text.is_some() {
            return Err(CaptionError::UnexpectedTargetText);
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn seg(
        id: &str,
        src: &str,
        src_state: CaptionState,
        tgt: Option<&str>,
        tr_state: TranslationState,
    ) -> CaptionSegment {
        CaptionSegment {
            sentence_id: id.to_string(),
            source_text: src.to_string(),
            source_state: src_state,
            updated_at: Utc::now(),
            target_text: tgt.map(str::to_string),
            translation_state: tr_state,
            source_language: Some("en".to_string()),
            engine_name: Some("Test".to_string()),
            audio_start: None,
            audio_end: None,
        }
    }

    #[test]
    fn caption_store_upsert_replace_and_finalize_open_rows() {
        let mut store = CaptionStore::new();
        // invalid contract rejected atomically
        assert_eq!(
            store.apply(CaptionUpdate::upsert(vec![seg(
                "1",
                "hello",
                CaptionState::Partial,
                None,
                TranslationState::Final
            )])),
            Err(CaptionError::MissingTargetText)
        );
        assert!(store.rows().is_empty());

        store
            .apply(CaptionUpdate::upsert(vec![
                seg("S1", "one", CaptionState::Final, None, TranslationState::Pending),
                seg("S2", "two", CaptionState::Partial, None, TranslationState::Pending),
            ]))
            .unwrap();
        assert_eq!(store.rows().len(), 2);

        // replace S1 + S2 -> S1-merged
        let res = store
            .apply(CaptionUpdate::replace(
                vec!["S1".to_string(), "S2".to_string()],
                vec![seg(
                    "S1-M",
                    "one two",
                    CaptionState::Final,
                    Some("하나 둘"),
                    TranslationState::Final,
                )],
            ))
            .unwrap();
        assert!(matches!(res, CaptionApplyOutcome::Reset { .. }));
        assert_eq!(store.rows().len(), 1);
        assert_eq!(store.rows()[0].sentence_id, "S1-M");

        // add open row and finalize
        store
            .apply(CaptionUpdate::upsert(vec![seg(
                "S3",
                "three",
                CaptionState::Partial,
                Some("셋"),
                TranslationState::Partial,
            )]))
            .unwrap();
        let finalized = store.finalize_open_rows().unwrap();
        assert_eq!(finalized.1.len(), 1);
        assert_eq!(store.rows()[1].source_state, CaptionState::Interrupted);
        assert_eq!(store.rows()[1].translation_state, TranslationState::Interrupted);
    }

    #[test]
    fn caption_store_apply_glossary_updates_existing_rows_and_bumps_revision() {
        use crate::glossary::{GlossaryEntry, GlossaryReplacer};

        let mut store = CaptionStore::new();
        store
            .apply(CaptionUpdate::upsert(vec![
                seg(
                    "S1",
                    "We use silfax for wafer",
                    CaptionState::Final,
                    Some("실팩스를 사용합니다"),
                    TranslationState::Final,
                ),
                seg(
                    "S2",
                    "Unchanged sentence",
                    CaptionState::Final,
                    Some("변경 없는 문장"),
                    TranslationState::Final,
                ),
            ]))
            .unwrap();
        let rev_before = store.revision();

        let replacer = GlossaryReplacer::from_entries(&[
            GlossaryEntry {
                wrong: "silfax".to_string(),
                correct: "Silfex".to_string(),
            },
            GlossaryEntry {
                wrong: "실팩스".to_string(),
                correct: "Silfex".to_string(),
            },
        ]);

        let (rev_after, changed) = store.apply_glossary(&replacer).unwrap();
        assert_eq!(rev_after, rev_before + 1);
        assert_eq!(changed, 1);
        assert_eq!(store.rows()[0].source_text, "We use Silfex for wafer");
        assert_eq!(
            store.rows()[0].target_text.as_deref(),
            Some("Silfex를 사용합니다")
        );
        assert_eq!(store.rows()[1].source_text, "Unchanged sentence");

        // 재적용 시 변경 없음 -> None 반환, revision 불변
        assert_eq!(store.apply_glossary(&replacer), None);
        assert_eq!(store.revision(), rev_after);
    }
}
