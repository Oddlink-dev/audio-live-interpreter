use std::collections::{HashMap, HashSet};

use regex::{Captures, Regex};
use serde::{Deserialize, Serialize};

use crate::captions::CaptionSegment;

pub const MAX_GLOSSARY_ENTRIES: usize = 200;
pub const MAX_GLOSSARY_HINTS: usize = 200;
pub const MAX_GLOSSARY_TEXT_LEN: usize = 120;

/// 오인식 자동 교정 규칙 (`wrong` -> `correct`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GlossaryEntry {
    pub wrong: String,
    pub correct: String,
}

fn clean_glossary_text(raw: &str) -> String {
    let cleaned: String = raw
        .chars()
        .filter(|&c| !c.is_control())
        .collect();
    let trimmed = cleaned.trim();
    if trimmed.chars().count() <= MAX_GLOSSARY_TEXT_LEN {
        trimmed.to_string()
    } else {
        trimmed.chars().take(MAX_GLOSSARY_TEXT_LEN).collect()
    }
}

/// 치환 규칙 목록을 살균한다 (제어문자 제거, 길이/개수 제한, 동일 문자열 제거, 대소문자 무시 중복 제거).
pub fn sanitize_glossary_entries(entries: &[GlossaryEntry]) -> Vec<GlossaryEntry> {
    let mut order: Vec<String> = Vec::new();
    let mut map: HashMap<String, GlossaryEntry> = HashMap::new();

    for entry in entries {
        let wrong = clean_glossary_text(&entry.wrong);
        let correct = clean_glossary_text(&entry.correct);
        if wrong.is_empty() || correct.is_empty() || wrong == correct {
            continue;
        }
        let key = wrong.to_lowercase();
        if !map.contains_key(&key) {
            if order.len() >= MAX_GLOSSARY_ENTRIES {
                continue;
            }
            order.push(key.clone());
        }
        map.insert(key, GlossaryEntry { wrong, correct });
    }

    order
        .into_iter()
        .filter_map(|k| map.remove(&k))
        .collect()
}

/// 고유명사/도메인 용어 힌트 목록을 살균한다.
pub fn sanitize_glossary_hints(hints: &[String]) -> Vec<String> {
    let mut seen: HashSet<String> = HashSet::new();
    let mut out: Vec<String> = Vec::new();
    for raw in hints {
        let term = clean_glossary_text(raw);
        if term.is_empty() {
            continue;
        }
        let key = term.to_lowercase();
        if seen.insert(key) {
            out.push(term);
            if out.len() >= MAX_GLOSSARY_HINTS {
                break;
            }
        }
    }
    out
}

/// 엔진 힌트(Soniox `context.terms`, Cohere `glossary_terms`)용 유효 용어 목록을 생성한다.
/// 명시적 `hints`와 치환 규칙의 `correct` 값을 합치고 중복을 제거한다.
pub fn build_effective_hint_terms(entries: &[GlossaryEntry], hints: &[String]) -> Vec<String> {
    let mut seen: HashSet<String> = HashSet::new();
    let mut out: Vec<String> = Vec::new();

    for raw in hints {
        let term = clean_glossary_text(raw);
        if term.is_empty() {
            continue;
        }
        if seen.insert(term.to_lowercase()) {
            out.push(term);
            if out.len() >= MAX_GLOSSARY_HINTS {
                return out;
            }
        }
    }
    for entry in entries {
        let term = clean_glossary_text(&entry.correct);
        if term.is_empty() {
            continue;
        }
        if seen.insert(term.to_lowercase()) {
            out.push(term);
            if out.len() >= MAX_GLOSSARY_HINTS {
                return out;
            }
        }
    }
    out
}

fn is_ascii_word_char(c: char) -> bool {
    c.is_ascii_alphanumeric() || c == '_'
}

/// 컴파일된 단일 패스 실시간 치환기.
/// - 긴 패턴 우선 매칭 + 엔트리별 캡처 그룹 인덱스 매핑으로 연쇄 치환 및 유니코드 case-folding 불일치를 원천 차단한다.
/// - 패턴 양 끝이 ASCII 영숫자/밑줄이면 ASCII 전용 단어 경계(`(?-u:\b)`)를 적용해
///   `"alibi"`·`"seafood bar"` 오치환을 막으면서 한국어 조사(`"api가"` -> `"API가"`)는 그대로 보존한다.
#[derive(Debug, Default)]
pub struct GlossaryReplacer {
    regex: Option<Regex>,
    replacements: Vec<String>,
}

impl GlossaryReplacer {
    pub fn from_entries(entries: &[GlossaryEntry]) -> Self {
        let mut sanitized = sanitize_glossary_entries(entries);
        if sanitized.is_empty() {
            return Self::default();
        }
        // 긴 패턴 우선 정렬 (동일 길이는 결정적 순서)
        sanitized.sort_by(|a, b| {
            b.wrong
                .chars()
                .count()
                .cmp(&a.wrong.chars().count())
                .then_with(|| a.wrong.cmp(&b.wrong))
        });

        let mut parts: Vec<String> = Vec::with_capacity(sanitized.len());
        let mut replacements: Vec<String> = Vec::with_capacity(sanitized.len());
        for entry in sanitized {
            let escaped = regex::escape(&entry.wrong);
            let left_bound = entry
                .wrong
                .chars()
                .next()
                .is_some_and(is_ascii_word_char);
            let right_bound = entry
                .wrong
                .chars()
                .last()
                .is_some_and(is_ascii_word_char);
            let mut pat = String::with_capacity(escaped.len() + 24);
            pat.push('(');
            if left_bound {
                pat.push_str(r"(?-u:\b)");
            }
            pat.push_str(&escaped);
            if right_bound {
                pat.push_str(r"(?-u:\b)");
            }
            pat.push(')');
            parts.push(pat);
            replacements.push(entry.correct);
        }

        let pattern = format!("(?i){}", parts.join("|"));
        match Regex::new(&pattern) {
            Ok(re) => Self {
                regex: Some(re),
                replacements,
            },
            Err(_) => Self::default(),
        }
    }

    pub fn is_empty(&self) -> bool {
        self.regex.is_none()
    }

    pub fn apply_to_text(&self, text: &str) -> String {
        let Some(re) = &self.regex else {
            return text.to_string();
        };
        if text.is_empty() {
            return String::new();
        }
        re.replace_all(text, |caps: &Captures<'_>| {
            if let Some(idx) = caps.iter().skip(1).position(|m| m.is_some()) {
                if let Some(rep) = self.replacements.get(idx) {
                    return rep.clone();
                }
            }
            caps.get(0).map(|m| m.as_str()).unwrap_or("").to_string()
        })
        .into_owned()
    }

    pub fn apply_to_segment(&self, seg: &mut CaptionSegment) {
        if self.is_empty() {
            return;
        }
        if !seg.source_text.is_empty() {
            seg.source_text = self.apply_to_text(&seg.source_text);
        }
        if let Some(tgt) = &seg.target_text {
            if !tgt.is_empty() {
                seg.target_text = Some(self.apply_to_text(tgt));
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn entry(wrong: &str, correct: &str) -> GlossaryEntry {
        GlossaryEntry {
            wrong: wrong.to_string(),
            correct: correct.to_string(),
        }
    }

    #[test]
    fn replacer_enforces_ascii_word_boundaries_and_preserves_korean_particles() {
        let replacer = GlossaryReplacer::from_entries(&[
            entry("ali", "ALI"),
            entry("api", "API"),
            entry("foo bar", "FooBar"),
            entry("실팩스", "Silfex"),
            entry("티지브이", "TGV"),
            entry("μ", "um"),
        ]);

        assert_eq!(
            replacer.apply_to_text(
                "ali has an alibi, api가 호출되고 seafood bar vs foo bar는 실팩스가 만든 티지브이 5µ"
            ),
            "ALI has an alibi, API가 호출되고 seafood bar vs FooBar는 Silfex가 만든 TGV 5um"
        );
    }

    #[test]
    fn replacer_prefers_longest_match_and_avoids_chained_replacement() {
        let replacer = GlossaryReplacer::from_entries(&[
            entry("실팩스", "Silfex"),
            entry("실팩스 코리아", "Silfex Korea"),
            entry("alpha", "beta"),
            entry("beta", "gamma"),
        ]);

        assert_eq!(
            replacer.apply_to_text("실팩스 코리아와 실팩스, alpha and beta"),
            "Silfex Korea와 Silfex, beta and gamma"
        );
    }

    #[test]
    fn sanitize_strips_control_chars_dedups_and_merges_hint_terms() {
        let entries = sanitize_glossary_entries(&[
            entry("  실팩스\n ", "Silfex\t"),
            entry("실팩스", "Silfex Inc"),
            entry("same", "same"),
            entry("", "Empty"),
        ]);
        assert_eq!(entries, vec![entry("실팩스", "Silfex Inc")]);

        let hints = sanitize_glossary_hints(&[
            "  TGV\r\n".to_string(),
            "tgv".to_string(),
            "XCIM".to_string(),
        ]);
        assert_eq!(hints, vec!["TGV".to_string(), "XCIM".to_string()]);

        let effective = build_effective_hint_terms(&entries, &hints);
        assert_eq!(
            effective,
            vec![
                "TGV".to_string(),
                "XCIM".to_string(),
                "Silfex Inc".to_string()
            ]
        );
    }
}
