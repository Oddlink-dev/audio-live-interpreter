use std::path::{Path, PathBuf};

use crate::captions::{CaptionRow, CaptionSegment};
use crate::ipc::{ActionResultDto, ManualSaveCheckDto, TranslationState};
use crate::minutes::excel_export;
use crate::minutes::txt_storage::{self, to_entries, MinutesLoadResult};
use crate::minutes::{
    classify_minutes_language, resolve_minutes_directory, resolve_target_paths, MinutesEntry,
    MinutesLanguageClassification, MinutesSaveResult,
};
use crate::settings::AppSettings;

pub const AUTO_SAVE_FAILED_NOTICE: &str =
    "회의록 자동 저장에 실패했습니다 — 저장 폴더와 권한을 확인하세요.";
pub const EMPTY_SAVE_NOTICE: &str = "저장할 회의록 내용이 없습니다.";
pub const SAVE_FAILED_NOTICE: &str =
    "회의록 저장에 실패했습니다 — 경로와 쓰기 권한을 확인하세요.";
pub const OPEN_BLOCKED_WHILE_RUNNING_NOTICE: &str =
    "통역 중에는 회의록을 열 수 없습니다 — 먼저 통역을 중지하세요.";
pub const EMPTY_EXPORT_NOTICE: &str = "내보낼 회의록 내용이 없습니다.";
pub const EXCEL_FAILED_NOTICE: &str =
    "엑셀 파일 저장에 실패했습니다 — 파일이 열려 있거나 쓰기 권한이 없는지 확인하세요.";

#[derive(Debug, Clone)]
pub struct PendingManualSavePlan {
    pub selected_path: String,
    pub entries: Vec<MinutesEntry>,
    pub classification: MinutesLanguageClassification,
    pub primary_path: PathBuf,
    pub secondary_path: Option<PathBuf>,
}

#[derive(Debug, Clone)]
pub struct MinutesAutoSaveResult {
    pub succeeded: bool,
    pub saved: bool,
    pub requires_bar_exit: bool,
    pub save_result: Option<MinutesSaveResult>,
    pub notice: Option<String>,
}

#[derive(Debug, Default)]
pub struct MinutesCoordinator {
    live_session_id: u64,
    last_auto_saved_session_id: u64,
    session_row_start_index: usize,
    is_viewing_loaded_minutes: bool,
    loaded_classification: Option<MinutesLanguageClassification>,
    pending_manual_save: Option<PendingManualSavePlan>,
}

impl MinutesCoordinator {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn is_viewing_loaded_minutes(&self) -> bool {
        self.is_viewing_loaded_minutes
    }

    pub fn begin_live_session(&mut self, current_row_count: usize) -> u64 {
        self.live_session_id += 1;
        self.session_row_start_index = current_row_count;
        self.live_session_id
    }

    pub fn discard_session(&mut self, session_id: u64) {
        if session_id > 0 && self.live_session_id == session_id {
            self.last_auto_saved_session_id = self.live_session_id;
        }
    }

    pub fn exit_loaded_view(&mut self) {
        self.is_viewing_loaded_minutes = false;
        self.loaded_classification = None;
        self.session_row_start_index = 0;
    }

    pub fn has_substantive_content(rows: &[CaptionRow]) -> bool {
        rows.iter().any(|row| {
            !row.source_text.trim().is_empty()
                || (matches!(
                    row.translation_state,
                    TranslationState::Partial | TranslationState::Final
                ) && row
                    .target_text
                    .as_deref()
                    .is_some_and(|t| !t.trim().is_empty()))
        })
    }

    pub fn resolve_classification(
        &self,
        settings: &AppSettings,
        rows: &[CaptionRow],
    ) -> MinutesLanguageClassification {
        if self.is_viewing_loaded_minutes {
            if let Some(cls) = &self.loaded_classification {
                return cls.clone();
            }
        }
        classify_minutes_language(
            Some(&settings.source_language_hint),
            Some(&settings.target_language),
            rows,
        )
    }

    /// 세션 종료 시 현재 세션에 새로 쌓인 행만 세션당 최대 1회 자동 저장한다.
    pub fn end_live_session_auto_save(
        &mut self,
        settings: &AppSettings,
        all_rows: &[CaptionRow],
        is_bar_mode: bool,
    ) -> MinutesAutoSaveResult {
        if self.live_session_id == 0 || self.live_session_id == self.last_auto_saved_session_id {
            return MinutesAutoSaveResult {
                succeeded: true,
                saved: false,
                requires_bar_exit: false,
                save_result: None,
                notice: None,
            };
        }

        // 중지/종료 경합에서 동일 세션이 이중 저장되지 않도록 I/O 전에 즉시 마킹한다.
        self.last_auto_saved_session_id = self.live_session_id;

        let slice = if self.is_viewing_loaded_minutes || self.session_row_start_index >= all_rows.len()
        {
            if self.is_viewing_loaded_minutes {
                &[][..]
            } else {
                &[][..]
            }
        } else {
            &all_rows[self.session_row_start_index..]
        };

        if !Self::has_substantive_content(slice) {
            return MinutesAutoSaveResult {
                succeeded: true,
                saved: false,
                requires_bar_exit: false,
                save_result: None,
                notice: None,
            };
        }

        let resolved = match resolve_minutes_directory(settings.minutes_folder_path.as_deref()) {
            Ok(r) => r,
            Err(err) => {
                return MinutesAutoSaveResult {
                    succeeded: false,
                    saved: false,
                    requires_bar_exit: is_bar_mode,
                    save_result: None,
                    notice: Some(format!("{} ({err})", AUTO_SAVE_FAILED_NOTICE)),
                };
            }
        };

        let classification = classify_minutes_language(
            Some(&settings.source_language_hint),
            Some(&settings.target_language),
            slice,
        );

        match txt_storage::save(&resolved.path, &classification, slice, None, None) {
            Ok(save_result) => {
                let mut notice = build_save_notice("회의록 자동 저장 완료", &save_result);
                if let Some(fb_notice) = resolved.notice {
                    notice = format!("{fb_notice} / {notice}");
                }
                MinutesAutoSaveResult {
                    succeeded: true,
                    saved: true,
                    requires_bar_exit: false,
                    save_result: Some(save_result),
                    notice: Some(notice),
                }
            }
            Err(_) => MinutesAutoSaveResult {
                succeeded: false,
                saved: false,
                requires_bar_exit: is_bar_mode,
                save_result: None,
                notice: Some(AUTO_SAVE_FAILED_NOTICE.to_string()),
            },
        }
    }

    pub fn prepare_manual_save(
        &mut self,
        selected_file_path: &Path,
        settings: &AppSettings,
        rows: &[CaptionRow],
    ) -> ManualSaveCheckDto {
        if !Self::has_substantive_content(rows) {
            self.pending_manual_save = None;
            return ManualSaveCheckDto {
                has_content: false,
                selected_path: None,
                primary_path: None,
                secondary_path: None,
                existing_paths: Vec::new(),
                notice: Some(EMPTY_SAVE_NOTICE.to_string()),
            };
        }

        let entries = to_entries(rows);
        let classification = self.resolve_classification(settings, rows);
        let Ok((primary_path, secondary_path)) =
            resolve_target_paths(selected_file_path, &classification)
        else {
            self.pending_manual_save = None;
            return ManualSaveCheckDto {
                has_content: false,
                selected_path: None,
                primary_path: None,
                secondary_path: None,
                existing_paths: Vec::new(),
                notice: Some(SAVE_FAILED_NOTICE.to_string()),
            };
        };

        let mut existing_paths = Vec::new();
        if primary_path.exists() {
            existing_paths.push(primary_path.to_string_lossy().into_owned());
        }
        if let Some(sec) = &secondary_path {
            if sec.exists() {
                existing_paths.push(sec.to_string_lossy().into_owned());
            }
        }

        let selected_str = selected_file_path.to_string_lossy().into_owned();
        let primary_str = primary_path.to_string_lossy().into_owned();
        let secondary_str = secondary_path
            .as_ref()
            .map(|p| p.to_string_lossy().into_owned());

        self.pending_manual_save = Some(PendingManualSavePlan {
            selected_path: selected_str.clone(),
            entries,
            classification,
            primary_path,
            secondary_path,
        });

        ManualSaveCheckDto {
            has_content: true,
            selected_path: Some(selected_str),
            primary_path: Some(primary_str),
            secondary_path: secondary_str,
            existing_paths,
            notice: None,
        }
    }

    pub fn confirm_manual_save(
        &mut self,
        selected_path: &str,
        settings: &AppSettings,
        rows: &[CaptionRow],
    ) -> ActionResultDto {
        let plan = if let Some(pending) = self.pending_manual_save.take() {
            if pending.selected_path == selected_path {
                pending
            } else {
                // 경로가 변경되었으면 현재 스냅샷으로 새로 계산
                let _ = self.prepare_manual_save(Path::new(selected_path), settings, rows);
                match self.pending_manual_save.take() {
                    Some(p) => p,
                    None => return ActionResultDto::err(EMPTY_SAVE_NOTICE),
                }
            }
        } else {
            let _ = self.prepare_manual_save(Path::new(selected_path), settings, rows);
            match self.pending_manual_save.take() {
                Some(p) => p,
                None => return ActionResultDto::err(EMPTY_SAVE_NOTICE),
            }
        };

        if plan.entries.is_empty() {
            return ActionResultDto::err(EMPTY_SAVE_NOTICE);
        }

        match txt_storage::save_to_paths(
            &plan.primary_path,
            plan.secondary_path.as_deref(),
            &plan.classification,
            &plan.entries,
            None,
        ) {
            Ok(save_result) => {
                ActionResultDto::ok_with_notice(build_save_notice("회의록 저장 완료", &save_result))
            }
            Err(_) => ActionResultDto::err(SAVE_FAILED_NOTICE),
        }
    }

    pub fn open_minutes(
        &mut self,
        file_path: &Path,
        is_busy: bool,
    ) -> Result<(MinutesLoadResult, String), String> {
        if is_busy {
            return Err(OPEN_BLOCKED_WHILE_RUNNING_NOTICE.to_string());
        }

        let loaded = txt_storage::try_load(file_path)?;
        self.is_viewing_loaded_minutes = true;
        self.loaded_classification = Some(loaded.classification.clone());
        self.session_row_start_index = 0;

        let primary_name = loaded
            .primary_path
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or("minutes.txt");
        let notice = if let Some(sec) = &loaded.secondary_path {
            let sec_name = sec
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or("minutes_ko.txt");
            format!(
                "회의록 쌍 열람 ({}건): {primary_name} + {sec_name}",
                loaded.segments.len()
            )
        } else {
            format!(
                "회의록 단독 열람 ({}건): {primary_name}",
                loaded.segments.len()
            )
        };

        Ok((loaded, notice))
    }

    pub fn export_excel(
        &self,
        file_path: &Path,
        settings: &AppSettings,
        rows: &[CaptionRow],
    ) -> ActionResultDto {
        if !Self::has_substantive_content(rows) {
            return ActionResultDto::err(EMPTY_EXPORT_NOTICE);
        }
        let classification = self.resolve_classification(settings, rows);
        match excel_export::export_rows(file_path, &classification, rows) {
            Ok(()) => ActionResultDto::ok_with_notice(format!(
                "엑셀 내보내기 완료: {}",
                file_path.display()
            )),
            Err(_) => ActionResultDto::err(EXCEL_FAILED_NOTICE),
        }
    }

    pub fn loaded_segments_count_hint(segments: &[CaptionSegment]) -> usize {
        segments.len()
    }
}

fn build_save_notice(prefix: &str, result: &MinutesSaveResult) -> String {
    if let Some(sec) = &result.secondary_path {
        format!(
            "{prefix}: {} / {}",
            result.primary_path.display(),
            sec.display()
        )
    } else {
        format!("{prefix}: {}", result.primary_path.display())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::captions::CaptionSegment;
    use crate::ipc::CaptionState;
    use chrono::Utc;
    use std::fs;

    #[test]
    fn end_live_session_auto_save_runs_once_per_session() {
        let dir = std::env::temp_dir().join(format!("ali_coord_test_{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();

        let mut settings = AppSettings::default();
        settings.minutes_folder_path = Some(dir.to_string_lossy().into_owned());
        settings.source_language_hint = "ko".to_string();

        let rows = vec![CaptionRow::from_segment(CaptionSegment {
            sentence_id: "S-1".to_string(),
            source_text: "테스트 문장입니다".to_string(),
            source_state: CaptionState::Final,
            updated_at: Utc::now(),
            target_text: None,
            translation_state: TranslationState::NotProvided,
            source_language: Some("ko".to_string()),
            engine_name: Some("Fake".to_string()),
            audio_start: None,
            audio_end: None,
        })];

        let mut coord = MinutesCoordinator::new();
        coord.begin_live_session(0);

        let first = coord.end_live_session_auto_save(&settings, &rows, false);
        assert!(first.succeeded);
        assert!(first.saved);
        assert!(first.save_result.is_some());

        // 두 번째 호출은 1회 저장 계약에 따라 중복 저장하지 않는다.
        let second = coord.end_live_session_auto_save(&settings, &rows, false);
        assert!(second.succeeded);
        assert!(!second.saved);

        let _ = fs::remove_dir_all(&dir);
    }
}
