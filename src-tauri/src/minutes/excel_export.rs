use std::fs;
use std::path::Path;

use chrono::Local;
use rust_xlsxwriter::{Format, FormatAlign, Workbook};

use crate::captions::CaptionRow;
use crate::minutes::txt_storage::to_entries;
use crate::minutes::{sanitize_lang_suffix, MinutesEntry, MinutesLanguageClassification};

pub const MAX_CELL_UTF16_LEN: usize = 32_767;
const TRUNCATED_PREFIX_UTF16_LEN: usize = 32_764;
const SHEET_NAME: &str = "회의록";
const FORMULA_TRIGGERS: &[char] = &['=', '+', '-', '@', '\t', '\r'];

/// XML 1.0 비허용 문자(제어문자, 0xFFFE/0xFFFF 등)를 제거한다.
pub fn sanitize_xml_text(value: &str) -> String {
    value
        .chars()
        .filter(|&c| {
            let cp = c as u32;
            cp == 0x09
                || cp == 0x0A
                || cp == 0x0D
                || (0x20..=0xD7FF).contains(&cp)
                || (0xE000..=0xFFFD).contains(&cp)
                || (0x10000..=0x10FFFF).contains(&cp)
        })
        .collect()
}

/// 수식 인젝션 방어(`'` 접두) 및 UTF-16 코드유닛 기준 `32,767`자 상한 절단을 적용한다.
pub fn format_safe_cell_text(value: Option<&str>) -> String {
    let mut sanitized = sanitize_xml_text(value.unwrap_or(""));
    if sanitized.is_empty() {
        return String::new();
    }

    if is_formula_trigger(&sanitized) {
        sanitized.insert(0, '\'');
    }

    if sanitized.encode_utf16().count() > MAX_CELL_UTF16_LEN {
        let mut utf16_count = 0usize;
        let mut cut_byte = 0usize;
        for (idx, ch) in sanitized.char_indices() {
            let u16_len = ch.len_utf16();
            if utf16_count + u16_len > TRUNCATED_PREFIX_UTF16_LEN {
                break;
            }
            utf16_count += u16_len;
            cut_byte = idx + ch.len_utf8();
        }
        sanitized.truncate(cut_byte);
        sanitized.push_str("...");
    }

    sanitized
}

fn is_formula_trigger(text: &str) -> bool {
    if text
        .chars()
        .next()
        .is_some_and(|c| FORMULA_TRIGGERS.contains(&c))
    {
        return true;
    }
    text.trim_start()
        .chars()
        .next()
        .is_some_and(|c| FORMULA_TRIGGERS.contains(&c))
}

pub fn export_rows(
    file_path: &Path,
    classification: &MinutesLanguageClassification,
    rows: &[CaptionRow],
) -> Result<(), String> {
    let entries = to_entries(rows);
    export_entries(file_path, classification, &entries)
}

pub fn export_entries(
    file_path: &Path,
    classification: &MinutesLanguageClassification,
    entries: &[MinutesEntry],
) -> Result<(), String> {
    if let Some(parent) = file_path.parent() {
        fs::create_dir_all(parent).map_err(|e| format!("디렉터리 생성 실패: {e}"))?;
    }

    let tmp_name = format!(
        "{}.{}.tmp",
        file_path
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or("minutes.xlsx"),
        uuid::Uuid::new_v4().simple()
    );
    let tmp_path = file_path.with_file_name(tmp_name);

    let result = (|| -> Result<(), String> {
        let mut workbook = Workbook::new();
        let worksheet = workbook
            .add_worksheet()
            .set_name(SHEET_NAME)
            .map_err(|e| format!("시트 생성 실패: {e}"))?;

        let header_format = Format::new()
            .set_font_name("Malgun Gothic")
            .set_font_size(11)
            .set_bold()
            .set_align(FormatAlign::VerticalCenter)
            .set_text_wrap();

        let body_format = Format::new()
            .set_font_name("Malgun Gothic")
            .set_font_size(11)
            .set_align(FormatAlign::Top)
            .set_text_wrap();

        if classification.is_foreign {
            worksheet.set_column_width(0, 8).map_err(|e| e.to_string())?;
            worksheet.set_column_width(1, 22).map_err(|e| e.to_string())?;
            worksheet.set_column_width(2, 52).map_err(|e| e.to_string())?;
            worksheet.set_column_width(3, 52).map_err(|e| e.to_string())?;
        } else {
            worksheet.set_column_width(0, 8).map_err(|e| e.to_string())?;
            worksheet.set_column_width(1, 22).map_err(|e| e.to_string())?;
            worksheet.set_column_width(2, 60).map_err(|e| e.to_string())?;
        }

        worksheet
            .write_string_with_format(0, 0, "번호", &header_format)
            .map_err(|e| e.to_string())?;
        worksheet
            .write_string_with_format(0, 1, "시각", &header_format)
            .map_err(|e| e.to_string())?;
        if classification.is_foreign {
            let src_label = format!(
                "원문 ({})",
                sanitize_lang_suffix(Some(&classification.source_language_code))
            );
            let tgt_label = format!(
                "번역 ({})",
                sanitize_lang_suffix(Some(&classification.target_language_code))
            );
            worksheet
                .write_string_with_format(0, 2, &src_label, &header_format)
                .map_err(|e| e.to_string())?;
            worksheet
                .write_string_with_format(0, 3, &tgt_label, &header_format)
                .map_err(|e| e.to_string())?;
        } else {
            worksheet
                .write_string_with_format(0, 2, "내용 (한국어)", &header_format)
                .map_err(|e| e.to_string())?;
        }

        for (i, entry) in entries.iter().enumerate() {
            let row_idx = (i + 1) as u32;
            let seq_number = if entry.sync_key > 0 {
                entry.sync_key
            } else {
                i + 1
            } as f64;
            let ts_str = entry
                .timestamp
                .map(|t| {
                    t.with_timezone(&Local)
                        .format("%Y-%m-%d %H:%M:%S")
                        .to_string()
                })
                .unwrap_or_default();

            worksheet
                .write_number_with_format(row_idx, 0, seq_number, &body_format)
                .map_err(|e| e.to_string())?;
            worksheet
                .write_string_with_format(row_idx, 1, &ts_str, &body_format)
                .map_err(|e| e.to_string())?;
            worksheet
                .write_string_with_format(
                    row_idx,
                    2,
                    &format_safe_cell_text(Some(&entry.source_text)),
                    &body_format,
                )
                .map_err(|e| e.to_string())?;

            if classification.is_foreign {
                worksheet
                    .write_string_with_format(
                        row_idx,
                        3,
                        &format_safe_cell_text(entry.target_text.as_deref()),
                        &body_format,
                    )
                    .map_err(|e| e.to_string())?;
            }
        }

        workbook.save(&tmp_path).map_err(|e| e.to_string())?;
        fs::rename(&tmp_path, file_path).map_err(|e| e.to_string())?;
        Ok(())
    })();

    if result.is_err() {
        let _ = fs::remove_file(&tmp_path);
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;
    use chrono::Utc;

    #[test]
    fn formula_injection_and_utf16_cell_limit() {
        assert_eq!(format_safe_cell_text(Some("=1+1")), "'=1+1");
        assert_eq!(format_safe_cell_text(Some("  +cmd")), "'  +cmd");
        assert_eq!(format_safe_cell_text(Some("-10")), "'-10");
        assert_eq!(format_safe_cell_text(Some("@SUM(A1)")), "'@SUM(A1)");
        assert_eq!(format_safe_cell_text(Some("normal text")), "normal text");

        // 제어문자(XML 1.0 비허용) 제거
        assert_eq!(format_safe_cell_text(Some("a\x00b\x07c\nd")), "abc\nd");

        // UTF-16 코드유닛 32,767 상한 (서로게이트 쌍 포함 테스트)
        let emoji_str = "😀".repeat(20_000); // 40,000 UTF-16 units
        let safe = format_safe_cell_text(Some(&emoji_str));
        assert!(safe.ends_with("..."));
        assert!(safe.encode_utf16().count() <= MAX_CELL_UTF16_LEN);
        assert_eq!(safe.encode_utf16().count(), MAX_CELL_UTF16_LEN);
    }

    #[test]
    fn atomic_xlsx_export_creates_valid_workbook_with_korean_sheet_name() {
        let dir = std::env::temp_dir().join(format!("ali_xlsx_test_{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();
        let out_path = dir.join("test.xlsx");

        let cls = MinutesLanguageClassification {
            is_foreign: true,
            source_language_code: "en".to_string(),
            target_language_code: "ko".to_string(),
        };
        let entries = vec![MinutesEntry {
            sync_key: 1,
            timestamp: Some(Utc::now()),
            source_text: "=cmd|'/C calc'!A0".to_string(),
            target_text: Some("수식 방어 테스트".to_string()),
        }];

        export_entries(&out_path, &cls, &entries).unwrap();
        assert!(out_path.exists());
        // PKZip 헤더 확인
        let bytes = fs::read(&out_path).unwrap();
        assert_eq!(&bytes[..2], b"PK");
        assert!(bytes.len() > 500);

        let _ = fs::remove_dir_all(&dir);
    }
}
