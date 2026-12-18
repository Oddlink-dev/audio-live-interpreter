use std::net::{Ipv4Addr, Ipv6Addr};
use std::path::Path;
use std::sync::OnceLock;

use regex::Regex;
use url::{Host, Url};
use zeroize::Zeroizing;

pub const DEFAULT_SONIOX_MODEL: &str = "stt-rt-v6";
pub const DEFAULT_REMOTE_SERVER_URL: &str = "wss://ali.oddlink.kr/ws/transcribe";
pub const MIN_FONT_SIZE: f64 = 12.0;
pub const MAX_FONT_SIZE: f64 = 40.0;
pub const FONT_STEP: f64 = 2.0;
pub const MIN_BAR_HEIGHT: f64 = 84.0;
pub const MAX_BAR_HEIGHT: f64 = 420.0;
pub const DEFAULT_BAR_HEIGHT: f64 = 132.0;
pub const REMOTE_TOKEN_MAX_LEN: usize = 512;

pub const INVALID_LANGUAGE_HINT: &str =
    "언어 힌트는 en, ja, ko 같은 언어 코드로 입력하세요(비우면 자동).";
pub const INVALID_TARGET_LANGUAGE: &str =
    "번역 언어는 ko, en, ja 같은 언어 코드로 입력하세요.";
pub const INVALID_MODEL_NAME: &str =
    "모델명은 영문·숫자·점·밑줄·하이픈만 쓸 수 있습니다.";
pub const INVALID_MINUTES_FOLDER: &str =
    "회의록 저장 폴더는 올바른 전체 경로로 입력하세요(비우면 기본 폴더).";
pub const INVALID_REMOTE_SERVER_URL: &str =
    "원격 서버 주소가 올바르지 않습니다 — 외부 도메인은 wss://, 사설(Tailscale/로컬)은 ws:// 또는 wss:// 주소를 입력하세요(비우면 기본 주소).";
pub const INVALID_REMOTE_TOKEN: &str =
    "원격 서버 토큰 형식이 올바르지 않습니다 — 공백·줄바꿈·'Bearer ' 접두사 없이 토큰 값만 입력하세요.";
pub const INVALID_SONIOX_KEY: &str =
    "Soniox API 키에 사용할 수 없는 제어 문자가 포함되어 있습니다.";
pub const EMPTY_SONIOX_KEY: &str = "저장할 API 키를 입력하세요.";
pub const EMPTY_REMOTE_TOKEN: &str = "저장할 접속 토큰을 입력하세요.";

const RESERVED_DEVICE_NAMES: &[&str] = &[
    "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8",
    "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
];

fn language_regex() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})?$").expect("valid regex"))
}

fn model_regex() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"^[A-Za-z0-9._-]{1,64}$").expect("valid regex"))
}

pub fn clamp_font_size(value: f64) -> f64 {
    if value.is_nan() {
        return 18.0;
    }
    value.clamp(MIN_FONT_SIZE, MAX_FONT_SIZE)
}

pub fn clamp_bar_height(value: f64) -> f64 {
    if value.is_nan() {
        return DEFAULT_BAR_HEIGHT;
    }
    value.clamp(MIN_BAR_HEIGHT, MAX_BAR_HEIGHT)
}

/// 원문 언어 힌트 정규화. 비어 있으면 `""` (자동), 형식 오류 시 `Err`.
pub fn try_normalize_language_hint(input: Option<&str>) -> Result<String, &'static str> {
    let trimmed = input.unwrap_or("").trim();
    if trimmed.is_empty() {
        return Ok(String::new());
    }
    if !language_regex().is_match(trimmed) {
        return Err(INVALID_LANGUAGE_HINT);
    }
    Ok(trimmed.to_ascii_lowercase())
}

/// 번역 목표 언어 정규화. 비어 있으면 `"ko"`, 형식 오류 시 `Err`.
pub fn try_normalize_target_language(input: Option<&str>) -> Result<String, &'static str> {
    let trimmed = input.unwrap_or("").trim();
    if trimmed.is_empty() {
        return Ok("ko".to_string());
    }
    if !language_regex().is_match(trimmed) {
        return Err(INVALID_TARGET_LANGUAGE);
    }
    Ok(trimmed.to_ascii_lowercase())
}

/// Soniox 모델명 정규화. 비어 있으면 기본 모델 `"stt-rt-v6"`.
pub fn try_normalize_model_name(input: Option<&str>) -> Result<String, &'static str> {
    let trimmed = input.unwrap_or("").trim();
    if trimmed.is_empty() {
        return Ok(DEFAULT_SONIOX_MODEL.to_string());
    }
    if !model_regex().is_match(trimmed) {
        return Err(INVALID_MODEL_NAME);
    }
    Ok(trimmed.to_string())
}

/// 회의록 저장 폴더 경로 정규화. 비어 있으면 `Ok(None)`(기본 폴더 사용).
/// 장치 네임스페이스(`\\.\`, `\\?\`), 상대경로, 예약 장치명, 금지문자, 기존 일반 파일은 거부한다.
pub fn try_normalize_directory_path(input: Option<&str>) -> Result<Option<String>, &'static str> {
    let trimmed_quotes = input.unwrap_or("").trim().trim_matches('"').trim();
    if trimmed_quotes.is_empty() {
        return Ok(None);
    }

    if is_device_namespace_path(trimmed_quotes) || !is_fully_qualified_windows_path(trimmed_quotes)
    {
        return Err(INVALID_MINUTES_FOLDER);
    }

    let (root, remainder) = split_windows_root(trimmed_quotes).ok_or(INVALID_MINUTES_FOLDER)?;
    if !validate_segments(remainder, true) {
        return Err(INVALID_MINUTES_FOLDER);
    }

    let normalized = lexically_normalize_windows_path(&root, remainder)
        .ok_or(INVALID_MINUTES_FOLDER)?;
    if is_device_namespace_path(&normalized) || !is_fully_qualified_windows_path(&normalized) {
        return Err(INVALID_MINUTES_FOLDER);
    }

    let (norm_root, norm_rem) = split_windows_root(&normalized).ok_or(INVALID_MINUTES_FOLDER)?;
    if !has_valid_unc_root(&norm_root) || !validate_segments(norm_rem, false) {
        return Err(INVALID_MINUTES_FOLDER);
    }

    let trimmed_end = trim_ending_separator(&normalized);
    if Path::new(&trimmed_end).is_file() {
        return Err(INVALID_MINUTES_FOLDER);
    }

    Ok(Some(trimmed_end))
}

fn is_device_namespace_path(path: &str) -> bool {
    path.starts_with(r"\\.\")
        || path.starts_with(r"\\?\")
        || path.starts_with("//./")
        || path.starts_with("//?/")
}

fn is_fully_qualified_windows_path(path: &str) -> bool {
    let bytes = path.as_bytes();
    // Drive letter root: e.g. C:\ or C:/
    if bytes.len() >= 3
        && bytes[0].is_ascii_alphabetic()
        && bytes[1] == b':'
        && (bytes[2] == b'\\' || bytes[2] == b'/')
    {
        return true;
    }
    // UNC root: \\server\share (not \\.\ or \\?\)
    if let Some(rest) = path.strip_prefix(r"\\").or_else(|| path.strip_prefix("//")) {
        let mut parts = rest.split(['\\', '/']).filter(|s| !s.is_empty());
        if let (Some(server), Some(share)) = (parts.next(), parts.next()) {
            return !server.is_empty() && !share.is_empty();
        }
    }
    false
}

fn split_windows_root(path: &str) -> Option<(String, &str)> {
    let bytes = path.as_bytes();
    if bytes.len() >= 3
        && bytes[0].is_ascii_alphabetic()
        && bytes[1] == b':'
        && (bytes[2] == b'\\' || bytes[2] == b'/')
    {
        let drive = (bytes[0] as char).to_ascii_uppercase();
        let root = format!("{drive}:\\");
        return Some((root, &path[3..]));
    }
    if path.starts_with(r"\\") || path.starts_with("//") {
        let rest = &path[2..];
        let mut idx = 0usize;
        let mut count = 0usize;
        for (i, ch) in rest.char_indices() {
            if ch == '\\' || ch == '/' {
                count += 1;
                if count == 2 {
                    idx = i;
                    break;
                }
            }
        }
        let (unc_part, rem) = if count == 2 {
            (&rest[..idx], &rest[idx + 1..])
        } else {
            (rest, "")
        };
        let mut segs = unc_part.split(['\\', '/']).filter(|s| !s.is_empty());
        let server = segs.next()?;
        let share = segs.next()?;
        if segs.next().is_some() {
            return None;
        }
        return Some((format!(r"\\{server}\{share}"), rem));
    }
    None
}

fn has_valid_unc_root(root: &str) -> bool {
    if !root.starts_with(r"\\") {
        return true;
    }
    let parts: Vec<&str> = root
        .trim_start_matches('\\')
        .split(['\\', '/'])
        .filter(|s| !s.is_empty())
        .collect();
    parts.len() >= 2 && parts.iter().all(|s| is_valid_directory_segment(s))
}

fn validate_segments(remainder: &str, allow_dot_navigation: bool) -> bool {
    for seg in remainder.split(['\\', '/']) {
        if seg.is_empty() {
            continue;
        }
        if allow_dot_navigation && (seg == "." || seg == "..") {
            continue;
        }
        if !is_valid_directory_segment(seg) {
            return false;
        }
    }
    true
}

fn lexically_normalize_windows_path(root: &str, remainder: &str) -> Option<String> {
    let mut stack: Vec<&str> = Vec::new();
    for seg in remainder.split(['\\', '/']) {
        if seg.is_empty() || seg == "." {
            continue;
        }
        if seg == ".." {
            stack.pop();
            continue;
        }
        stack.push(seg);
    }

    if root.starts_with(r"\\") {
        if stack.is_empty() {
            Some(root.to_string())
        } else {
            Some(format!(r"{}\{}", root, stack.join(r"\")))
        }
    } else if stack.is_empty() {
        Some(root.to_string())
    } else {
        Some(format!("{root}{}", stack.join(r"\")))
    }
}

fn trim_ending_separator(path: &str) -> String {
    if path.len() == 3 && path.as_bytes()[1] == b':' && path.ends_with('\\') {
        return path.to_string();
    }
    path.trim_end_matches(['\\', '/']).to_string()
}

fn is_valid_directory_segment(segment: &str) -> bool {
    if segment.is_empty() {
        return false;
    }
    if segment.chars().any(|c| {
        (c as u32) < 0x20
            || matches!(c, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*')
    }) {
        return false;
    }
    if segment.ends_with(' ') || segment.ends_with('.') {
        return false;
    }
    let base_name = segment.split('.').next().unwrap_or(segment);
    !RESERVED_DEVICE_NAMES
        .iter()
        .any(|res| res.eq_ignore_ascii_case(base_name))
}

/// WebSocket URL 검증 및 정규화.
/// - `url::Url::parse` 호출 **이전**에 raw 문자열에서 공백/제어문자/유니코드 포맷 문자(Cf)/`\`, `?`, `#`, `%`, `@` 차단
/// - strict dotted-quad IPv4 / 유효 DNS 라벨 / IPv6(zone ID 거부) 검사
/// - `wss://`는 유효 호스트 허용, `ws://`는 사설(`localhost`, `127.0.0.0/8`, `::1`, Tailscale `100.64.0.0/10`)만 허용
pub fn try_normalize_websocket_url(input: Option<&str>) -> Result<String, &'static str> {
    let candidate = input.unwrap_or("").trim();
    if candidate.is_empty() {
        return Ok(DEFAULT_REMOTE_SERVER_URL.to_string());
    }

    if contains_disallowed_uri_char(candidate) || has_authority_at_sign(candidate) {
        return Err(INVALID_REMOTE_SERVER_URL);
    }

    let raw_host = extract_raw_host(candidate).ok_or(INVALID_REMOTE_SERVER_URL)?;
    if !is_valid_strict_raw_host(raw_host) {
        return Err(INVALID_REMOTE_SERVER_URL);
    }

    let uri = Url::parse(candidate).map_err(|_| INVALID_REMOTE_SERVER_URL)?;
    if !is_allowed_websocket_uri(&uri) {
        return Err(INVALID_REMOTE_SERVER_URL);
    }

    Ok(uri.to_string())
}

pub fn is_allowed_websocket_uri(uri: &Url) -> bool {
    if !is_common_valid_websocket_uri(uri) {
        return false;
    }

    match uri.scheme() {
        "wss" => true,
        "ws" => is_private_websocket_uri(uri),
        _ => false,
    }
}

pub fn is_private_websocket_uri(uri: &Url) -> bool {
    if !is_common_valid_websocket_uri(uri) {
        return false;
    }

    match uri.host() {
        Some(Host::Domain(domain)) => domain.eq_ignore_ascii_case("localhost"),
        Some(Host::Ipv4(v4)) => is_private_ipv4(v4),
        Some(Host::Ipv6(v6)) => !is_ipv4_mapped_v6(v6) && v6.is_loopback(),
        None => false,
    }
}

pub fn is_private_websocket_url(input: Option<&str>) -> bool {
    let Ok(normalized) = try_normalize_websocket_url(input) else {
        return false;
    };
    let Ok(uri) = Url::parse(&normalized) else {
        return false;
    };
    is_private_websocket_uri(&uri)
}

fn is_private_ipv4(v4: Ipv4Addr) -> bool {
    if v4.is_loopback() {
        return true;
    }
    let octets = v4.octets();
    // Tailscale CGNAT: 100.64.0.0/10
    octets[0] == 100 && (octets[1] & 0xC0) == 64
}

fn is_ipv4_mapped_v6(v6: Ipv6Addr) -> bool {
    v6.to_ipv4_mapped().is_some()
}

fn is_common_valid_websocket_uri(uri: &Url) -> bool {
    if !matches!(uri.scheme(), "ws" | "wss") {
        return false;
    }
    if uri.cannot_be_a_base() {
        return false;
    }
    if !uri.username().is_empty() || uri.password().is_some() {
        return false;
    }
    if uri.query().is_some() || uri.fragment().is_some() {
        return false;
    }
    if uri.port_or_known_default().unwrap_or(0) == 0 {
        return false;
    }

    let Some(host_str) = uri.host_str() else {
        return false;
    };
    if host_str.is_empty() || host_str.ends_with('.') {
        return false;
    }

    if contains_disallowed_uri_char(uri.as_str())
        || contains_disallowed_uri_char(host_str)
        || has_authority_at_sign(uri.as_str())
    {
        return false;
    }

    match uri.host() {
        Some(Host::Domain(domain)) => is_valid_dns_hostname(domain),
        Some(Host::Ipv4(_)) => true,
        Some(Host::Ipv6(v6)) => !is_ipv4_mapped_v6(v6),
        None => false,
    }
}

fn extract_raw_host(raw: &str) -> Option<&str> {
    let sep = raw.find("://")?;
    let scheme = &raw[..sep];
    if !scheme.eq_ignore_ascii_case("ws") && !scheme.eq_ignore_ascii_case("wss") {
        return None;
    }
    let after_scheme = &raw[sep + 3..];
    let authority_end = after_scheme.find(['/', '?', '#']).unwrap_or(after_scheme.len());
    let authority = &after_scheme[..authority_end];
    if authority.is_empty() || authority.contains('@') {
        return None;
    }
    if authority.starts_with('[') {
        let close = authority.find(']')?;
        let after_bracket = &authority[close + 1..];
        if !after_bracket.is_empty() && !after_bracket.starts_with(':') {
            return None;
        }
        return Some(&authority[..=close]);
    }
    match authority.rfind(':') {
        Some(colon) => {
            let port_part = &authority[colon + 1..];
            if port_part.is_empty() || !port_part.chars().all(|c| c.is_ascii_digit()) {
                return None;
            }
            Some(&authority[..colon])
        }
        None => Some(authority),
    }
}

/// raw 호스트 문자열이 비표준 IP(10진/8진/16진/축약 IPv4, IPv6 zone ID, IPv4-mapped IPv6 등)가
/// 아닌 strict dotted-quad IPv4, bracketed IPv6, 또는 유효 DNS 라벨인지 검증한다.
fn is_valid_strict_raw_host(raw_host: &str) -> bool {
    if raw_host.is_empty() || raw_host.ends_with('.') {
        return false;
    }
    if raw_host.starts_with('[') && raw_host.ends_with(']') {
        let inner = &raw_host[1..raw_host.len() - 1];
        if inner.contains('%') {
            return false;
        }
        let Ok(v6) = inner.parse::<Ipv6Addr>() else {
            return false;
        };
        return !is_ipv4_mapped_v6(v6);
    }
    if raw_host.contains(':') || raw_host.contains('%') {
        return false;
    }

    // 비표준 숫자 IP (예: 2130706433, 0x7f000001, 0177.0.0.1, 127.1, 127.0.0.01) 선제 차단
    if is_strict_dotted_quad_ipv4(raw_host) {
        return true;
    }

    // 숫자 또는 hex/octal IP 표기처럼 보이면 strict dotted-quad가 아닌 이상 차단
    let labels: Vec<&str> = raw_host.split('.').collect();
    if labels.iter().all(|l| looks_numeric_ip_component(l)) {
        return false;
    }

    is_valid_dns_hostname(raw_host)
}

fn is_strict_dotted_quad_ipv4(host: &str) -> bool {
    let parts: Vec<&str> = host.split('.').collect();
    if parts.len() != 4 {
        return false;
    }
    for part in parts {
        if part.is_empty() || part.len() > 3 || !part.bytes().all(|b| b.is_ascii_digit()) {
            return false;
        }
        if part.len() > 1 && part.starts_with('0') {
            return false;
        }
        if part.parse::<u8>().is_err() {
            return false;
        }
    }
    host.parse::<Ipv4Addr>().is_ok()
}

fn looks_numeric_ip_component(label: &str) -> bool {
    if label.is_empty() {
        return false;
    }
    if label.bytes().all(|b| b.is_ascii_digit()) {
        return true;
    }
    if let Some(hex) = label.strip_prefix("0x").or_else(|| label.strip_prefix("0X")) {
        return !hex.is_empty() && hex.bytes().all(|b| b.is_ascii_hexdigit());
    }
    false
}

fn is_valid_dns_hostname(host: &str) -> bool {
    if host.is_empty() || host.len() > 253 || host.ends_with('.') {
        return false;
    }
    let labels: Vec<&str> = host.split('.').collect();
    if labels.is_empty() {
        return false;
    }
    for label in &labels {
        if label.is_empty() || label.len() > 63 {
            return false;
        }
        if label.starts_with('-') || label.ends_with('-') {
            return false;
        }
        if !label
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'-')
        {
            return false;
        }
    }
    // 마지막 라벨(TLD)이 순수 숫자이면 비표준 IP 표기일 수 있으므로 차단
    if let Some(last) = labels.last() {
        if last.bytes().all(|b| b.is_ascii_digit()) {
            return false;
        }
    }
    true
}

fn contains_disallowed_uri_char(value: &str) -> bool {
    value.chars().any(|c| {
        c.is_whitespace()
            || c.is_control()
            || is_unicode_format_char(c)
            || matches!(c, '\\' | '?' | '#' | '%')
    })
}

fn has_authority_at_sign(raw_uri: &str) -> bool {
    let Some(sep) = raw_uri.find("://") else {
        return false;
    };
    let after_scheme = &raw_uri[sep + 3..];
    let authority_end = after_scheme
        .find(['/', '?', '#'])
        .unwrap_or(after_scheme.len());
    after_scheme[..authority_end].contains('@')
}

/// Unicode General Category `Format` (`Cf`) 문자 판별.
fn is_unicode_format_char(c: char) -> bool {
    let cp = c as u32;
    matches!(
        cp,
        0x00AD
            | 0x0600..=0x0605
            | 0x061C
            | 0x06DD
            | 0x070F
            | 0x0890..=0x0891
            | 0x08E2
            | 0x180E
            | 0x200B..=0x200F
            | 0x202A..=0x202E
            | 0x2060..=0x2064
            | 0x2066..=0x206F
            | 0xFEFF
            | 0xFFF9..=0xFFFB
            | 0x110BD
            | 0x110CD
            | 0x13430..=0x1343F
            | 0x1BCA0..=0x1BCA3
            | 0x1D173..=0x1D17A
            | 0xE0001
            | 0xE0020..=0xE007F
    )
}

/// Cohere 원격 서버 Bearer 토큰 형식 검증:
/// 1..=512자 ASCII `[A-Za-z0-9._~+/-]`, 공백·제어문자·`"Bearer "` 접두사 금지.
pub fn is_valid_remote_token(token: &str) -> bool {
    if token.is_empty() || token.len() > REMOTE_TOKEN_MAX_LEN {
        return false;
    }
    if token.len() >= 7 && token[..7].eq_ignore_ascii_case("Bearer ") {
        return false;
    }
    token.bytes().all(|b| {
        b.is_ascii_alphanumeric() || matches!(b, b'.' | b'_' | b'~' | b'+' | b'/' | b'-')
    })
}

/// Soniox API 키 검증: `trim()` 후 빈 문자열 금지 및 제어문자(`\r`, `\n`, `\0` 등) 차단만 적용.
pub fn validate_soniox_key(raw: &str) -> Result<Zeroizing<String>, &'static str> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Err(EMPTY_SONIOX_KEY);
    }
    if trimmed.chars().any(|c| c.is_control()) {
        return Err(INVALID_SONIOX_KEY);
    }
    Ok(Zeroizing::new(trimmed.to_string()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn url_validation_rejects_raw_disallowed_chars_and_nonstandard_ips() {
        // 공백, 제어문자, Cf, \, ?, #, %, @ 차단
        assert!(try_normalize_websocket_url(Some("wss://example.com/ws?foo=1")).is_err());
        assert!(try_normalize_websocket_url(Some("wss://example.com/ws#frag")).is_err());
        assert!(try_normalize_websocket_url(Some("wss://user@example.com/ws")).is_err());
        assert!(try_normalize_websocket_url(Some("wss://example.com\\ws")).is_err());
        assert!(try_normalize_websocket_url(Some("wss://example.com/%2e%2e/ws")).is_err());
        assert!(try_normalize_websocket_url(Some("wss://example.\u{200B}com/ws")).is_err());
        assert!(try_normalize_websocket_url(Some("wss://example.com/w\ns")).is_err());
        assert!(try_normalize_websocket_url(Some("wss://example.com/ws\x00")).is_err());
        assert!(try_normalize_websocket_url(Some("wss://example .com/ws")).is_err());

        // trailing dot, IPv6 zone ID, 비표준 IP 표기 차단
        assert!(try_normalize_websocket_url(Some("wss://example.com./ws")).is_err());
        assert!(try_normalize_websocket_url(Some("ws://[::1%lo0]:8790/ws")).is_err());
        assert!(try_normalize_websocket_url(Some("ws://2130706433:8790/ws")).is_err());
        assert!(try_normalize_websocket_url(Some("ws://0177.0.0.1:8790/ws")).is_err());
        assert!(try_normalize_websocket_url(Some("ws://127.1:8790/ws")).is_err());
        assert!(try_normalize_websocket_url(Some("ws://0x7f.0.0.1:8790/ws")).is_err());

        // IPv4-mapped IPv6는 사설 ws:// 불허
        assert!(try_normalize_websocket_url(Some("ws://[::ffff:127.0.0.1]:8790/ws")).is_err());

        // 공용 도메인 ws:// 차단, wss:// 허용
        assert!(try_normalize_websocket_url(Some("ws://api.example.com/ws")).is_err());
        assert!(try_normalize_websocket_url(Some("wss://api.example.com/ws")).is_ok());

        // 사설 ws:// 허용 (localhost, 127.0.0.0/8, ::1, Tailscale 100.64.0.0/10)
        assert!(try_normalize_websocket_url(Some("ws://localhost:8790/ws")).is_ok());
        assert!(try_normalize_websocket_url(Some("ws://127.0.0.1:8790/ws")).is_ok());
        assert!(try_normalize_websocket_url(Some("ws://[::1]:8790/ws")).is_ok());
        assert!(try_normalize_websocket_url(Some("ws://100.92.119.24:8790/ws")).is_ok());
        assert!(try_normalize_websocket_url(Some("ws://100.64.0.1:8790/ws")).is_ok());
        assert!(try_normalize_websocket_url(Some("ws://100.127.255.254:8790/ws")).is_ok());
        // 100.128.0.1은 Tailscale 범위(100.64.0.0/10) 밖이므로 ws:// 차단
        assert!(try_normalize_websocket_url(Some("ws://100.128.0.1:8790/ws")).is_err());
        // 빈 입력은 기본 원격 URL
        assert_eq!(
            try_normalize_websocket_url(Some("  ")).unwrap(),
            DEFAULT_REMOTE_SERVER_URL
        );
        assert_eq!(
            try_normalize_websocket_url(Some(DEFAULT_REMOTE_SERVER_URL)).unwrap(),
            DEFAULT_REMOTE_SERVER_URL
        );
    }

    #[test]
    fn remote_token_vs_soniox_key_validation() {
        // RemoteTokenFormat
        assert!(is_valid_remote_token("abcDEF012._~+/-"));
        assert!(!is_valid_remote_token(""));
        assert!(!is_valid_remote_token("Bearer abc"));
        assert!(!is_valid_remote_token("bearer abc"));
        assert!(!is_valid_remote_token("tok with space"));
        assert!(!is_valid_remote_token("tok:colon"));
        assert!(!is_valid_remote_token(&"a".repeat(513)));

        // Soniox key: trim 후 빈 값/제어문자만 차단 (다양한 기호 허용)
        assert_eq!(&*validate_soniox_key("  sk:test=123!  ").unwrap(), "sk:test=123!");
        assert!(validate_soniox_key("   ").is_err());
        assert!(validate_soniox_key("abc\ndef").is_err());
        assert!(validate_soniox_key("abc\rdef").is_err());
        assert!(validate_soniox_key("abc\0def").is_err());
    }

    #[test]
    fn directory_and_language_and_model_validation() {
        assert_eq!(try_normalize_language_hint(Some(" EN ")).unwrap(), "en");
        assert_eq!(try_normalize_language_hint(Some("")).unwrap(), "");
        assert!(try_normalize_language_hint(Some("english")).is_err());

        assert_eq!(try_normalize_model_name(Some("")).unwrap(), DEFAULT_SONIOX_MODEL);
        assert!(try_normalize_model_name(Some("stt-rt-v6")).is_ok());
        assert!(try_normalize_model_name(Some("bad model!")).is_err());

        assert_eq!(try_normalize_directory_path(Some("   ")).unwrap(), None);
        assert!(try_normalize_directory_path(Some(r"relative\dir")).is_err());
        assert!(try_normalize_directory_path(Some(r"\\.\pipe\foo")).is_err());
        assert!(try_normalize_directory_path(Some(r"C:\Meetings\CON\sub")).is_err());
        assert_eq!(
            try_normalize_directory_path(Some(r#""C:\Meetings\Sub\..\Final\""#)).unwrap(),
            Some(r"C:\Meetings\Final".to_string())
        );
    }
}
