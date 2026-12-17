use std::collections::BTreeMap;
use std::ffi::c_void;
use std::fs;
use std::path::PathBuf;

use windows::core::{GUID, HRESULT, PCWSTR};

use crate::ipc::AudioDeviceDto;
use crate::settings::app_data_ali_dir;

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
#[repr(u32)]
pub enum AudioRole {
    Console = 0,
    Multimedia = 1,
    Communications = 2,
}

impl AudioRole {
    pub const ALL: [AudioRole; 3] = [
        AudioRole::Console,
        AudioRole::Multimedia,
        AudioRole::Communications,
    ];

    pub fn as_str(self) -> &'static str {
        match self {
            AudioRole::Console => "Console",
            AudioRole::Multimedia => "Multimedia",
            AudioRole::Communications => "Communications",
        }
    }

    pub fn parse(s: &str) -> Option<Self> {
        match s {
            "Console" => Some(AudioRole::Console),
            "Multimedia" => Some(AudioRole::Multimedia),
            "Communications" => Some(AudioRole::Communications),
            _ => None,
        }
    }
}

/// `CLSID_PolicyConfigClient` `{870af99c-171d-4f9e-af0d-e63df40c2bc9}`
pub const CLSID_POLICY_CONFIG: GUID =
    GUID::from_values(0x870af99c, 0x171d, 0x4f9e, [0xaf, 0x0d, 0xe6, 0x3d, 0xf4, 0x0c, 0x2b, 0xc9]);

/// `IID_IPolicyConfig` `{f8679f50-850a-41cf-9c72-430f290290c8}`
pub const IID_IPOLICY_CONFIG: GUID =
    GUID::from_values(0xf8679f50, 0x850a, 0x41cf, [0x9c, 0x72, 0x43, 0x0f, 0x29, 0x02, 0x90, 0xc8]);

/// Windows 비공개 COM `IPolicyConfig` vtable 레이아웃.
/// `IUnknown`(슬롯 0..=2) + 선행 10개 메서드(슬롯 3..=12) 뒤
/// **0-기반 인덱스 13 (14번째 슬롯)**이 `SetDefaultEndpoint(PCWSTR, u32) -> HRESULT`이다.
#[repr(C)]
pub struct IPolicyConfigVtbl {
    pub query_interface:
        unsafe extern "system" fn(*mut c_void, *const GUID, *mut *mut c_void) -> HRESULT,
    pub add_ref: unsafe extern "system" fn(*mut c_void) -> u32,
    pub release: unsafe extern "system" fn(*mut c_void) -> u32,
    pub get_mix_format: unsafe extern "system" fn(*mut c_void) -> HRESULT,
    pub get_device_format: unsafe extern "system" fn(*mut c_void) -> HRESULT,
    pub reset_device_format: unsafe extern "system" fn(*mut c_void) -> HRESULT,
    pub set_device_format: unsafe extern "system" fn(*mut c_void) -> HRESULT,
    pub get_processing_period: unsafe extern "system" fn(*mut c_void) -> HRESULT,
    pub set_processing_period: unsafe extern "system" fn(*mut c_void) -> HRESULT,
    pub get_share_mode: unsafe extern "system" fn(*mut c_void) -> HRESULT,
    pub set_share_mode: unsafe extern "system" fn(*mut c_void) -> HRESULT,
    pub get_property_value: unsafe extern "system" fn(*mut c_void) -> HRESULT,
    pub set_property_value: unsafe extern "system" fn(*mut c_void) -> HRESULT,
    pub set_default_endpoint:
        unsafe extern "system" fn(*mut c_void, PCWSTR, u32) -> HRESULT,
}

// 컴파일 타임 vtable 크기 및 SetDefaultEndpoint 슬롯 13 오프셋 정적 검증
const _: () = assert!(
    std::mem::size_of::<IPolicyConfigVtbl>() == 14 * std::mem::size_of::<usize>()
);
const _: () = assert!(
    std::mem::offset_of!(IPolicyConfigVtbl, set_default_endpoint)
        == 13 * std::mem::size_of::<usize>()
);

pub trait DefaultOutputBackend: Send + Sync {
    fn get_default_id(&self, role: AudioRole) -> Option<String>;
    fn set_default(&self, device_id: &str, role: AudioRole) -> Result<(), String>;
}

/// 실제 Windows 구현. 반드시 COM MTA 스레드(`ali-com-audio`) 내부에서만 호출한다.
pub struct WindowsDefaultOutput;

impl DefaultOutputBackend for WindowsDefaultOutput {
    fn get_default_id(&self, role: AudioRole) -> Option<String> {
        let wasapi_role = match role {
            AudioRole::Console => wasapi::Role::Console,
            AudioRole::Multimedia => wasapi::Role::Multimedia,
            AudioRole::Communications => wasapi::Role::Communications,
        };
        let dev =
            wasapi::get_default_device_for_role(&wasapi::Direction::Render, &wasapi_role).ok()?;
        dev.get_id().ok()
    }

    fn set_default(&self, device_id: &str, role: AudioRole) -> Result<(), String> {
        use windows::core::{IUnknown, Interface};
        use windows::Win32::System::Com::{CoCreateInstance, CLSCTX_ALL};

        #[repr(C)]
        struct RawPolicyConfig {
            vtbl: *const IPolicyConfigVtbl,
        }

        struct ReleaseGuard(*mut RawPolicyConfig);
        impl Drop for ReleaseGuard {
            fn drop(&mut self) {
                if !self.0.is_null() {
                    unsafe {
                        let vtbl = &*(*self.0).vtbl;
                        (vtbl.release)(self.0 as *mut c_void);
                    }
                }
            }
        }

        unsafe {
            let unknown: IUnknown = CoCreateInstance(&CLSID_POLICY_CONFIG, None, CLSCTX_ALL)
                .map_err(|e| format!("CoCreateInstance 실패: {e}"))?;
            let mut raw_ptr: *mut c_void = std::ptr::null_mut();
            unknown
                .query(&IID_IPOLICY_CONFIG, &mut raw_ptr)
                .ok()
                .map_err(|e| format!("IPolicyConfig QueryInterface 실패: {e}"))?;
            if raw_ptr.is_null() {
                return Err("IPolicyConfig 인터페이스가 비어 있습니다.".to_string());
            }

            let guard = ReleaseGuard(raw_ptr as *mut RawPolicyConfig);
            let wide_id: Vec<u16> = device_id.encode_utf16().chain([0]).collect();
            let vtbl = &*(*guard.0).vtbl;
            let hr = (vtbl.set_default_endpoint)(
                guard.0 as *mut c_void,
                PCWSTR(wide_id.as_ptr()),
                role as u32,
            );
            hr.ok()
                .map_err(|e| format!("SetDefaultEndpoint 실패: {e}"))?;
        }
        Ok(())
    }
}

/// 가상 오디오 케이블(`"Cable"` + `"Input"` 재생 장치 & 짝 `"Output"` 녹음 장치)을 찾는다.
/// 짝이 있는 것, 그중 `"CABLE Input"`으로 시작하는 항목을 우선 정렬한다.
pub fn find_cables(
    render: &[AudioDeviceDto],
    capture: &[AudioDeviceDto],
) -> Vec<(AudioDeviceDto, Option<AudioDeviceDto>)> {
    let mut matches: Vec<(AudioDeviceDto, Option<AudioDeviceDto>, String)> = render
        .iter()
        .filter_map(|r| {
            let stripped = strip_device_index(&r.name);
            let lower = stripped.to_ascii_lowercase();
            if lower.contains("cable") && lower.contains("input") {
                let output_name = replace_case_insensitive(&stripped, "Input", "Output");
                let cap = capture
                    .iter()
                    .find(|c| strip_device_index(&c.name).eq_ignore_ascii_case(&output_name))
                    .cloned();
                Some((r.clone(), cap, stripped))
            } else {
                None
            }
        })
        .collect();

    matches.sort_by_key(|(_, cap, name)| {
        let no_cap = if cap.is_some() { 0 } else { 1 };
        let not_primary = if name.to_ascii_lowercase().starts_with("cable input") {
            0
        } else {
            1
        };
        (no_cap, not_primary)
    });

    matches.into_iter().map(|(r, c, _)| (r, c)).collect()
}

/// Windows가 동일 이름 장치 앞에 붙이는 `"2 - "` 접두사를 제거한다.
fn strip_device_index(name: &str) -> String {
    if let Some(dash) = name.find('-') {
        let prefix = name[..dash].trim();
        if !prefix.is_empty() && prefix.chars().all(|c| c.is_ascii_digit()) {
            return name[dash + 1..].trim_start().to_string();
        }
    }
    name.to_string()
}

fn replace_case_insensitive(haystack: &str, needle: &str, replacement: &str) -> String {
    let h_lower = haystack.to_ascii_lowercase();
    let n_lower = needle.to_ascii_lowercase();
    let mut out = String::with_capacity(haystack.len());
    let mut i = 0usize;
    while let Some(pos) = h_lower[i..].find(&n_lower) {
        out.push_str(&haystack[i..i + pos]);
        out.push_str(replacement);
        i += pos + needle.len();
    }
    out.push_str(&haystack[i..]);
    out
}

pub struct DefaultOutputSwitch<B: DefaultOutputBackend = WindowsDefaultOutput> {
    backend: B,
    state_path: PathBuf,
}

impl DefaultOutputSwitch<WindowsDefaultOutput> {
    pub fn default_state_path() -> PathBuf {
        app_data_ali_dir().join("audio-restore.json")
    }

    pub fn new_windows() -> Self {
        Self::new(WindowsDefaultOutput, Self::default_state_path())
    }
}

impl<B: DefaultOutputBackend> DefaultOutputSwitch<B> {
    pub fn new(backend: B, state_path: PathBuf) -> Self {
        Self {
            backend,
            state_path,
        }
    }

    pub fn needs_switch(&self, target_id: &str) -> bool {
        self.backend
            .get_default_id(AudioRole::Multimedia)
            .as_deref()
            != Some(target_id)
    }

    /// 원래 기본 장치(`Console`, `Multimedia`, `Communications`)를 `audio-restore.json`에
    /// 원자적으로 기록한 뒤 대상 장치로 전환한다. 원래의 `Multimedia` 장치 ID를 반환한다.
    pub fn switch(&self, target_id: &str) -> Result<Option<String>, String> {
        let pending = self.read_state();
        let mut originals: BTreeMap<String, Option<String>> = BTreeMap::new();
        for role in AudioRole::ALL {
            let key = role.as_str().to_string();
            if let Some(Some(saved)) = pending.get(&key) {
                originals.insert(key, Some(saved.clone()));
                continue;
            }
            let current = self.backend.get_default_id(role);
            let value = match current {
                Some(id) if id == target_id => None,
                other => other,
            };
            originals.insert(key, value);
        }
        self.write_state(&originals)?;

        for role in AudioRole::ALL {
            self.backend.set_default(target_id, role)?;
        }

        Ok(originals
            .get(AudioRole::Multimedia.as_str())
            .and_then(|v| v.clone()))
    }

    /// 상태 파일이 있으면 저장된 원래 장치로 복구한다. 파일이 존재했으면 `Ok(true)`.
    /// 일부 역할 복구에 실패해도 나머지 역할을 계속 복구하며 실패 항목만 파일에 남긴다.
    pub fn restore_pending(&self) -> Result<bool, String> {
        if !self.state_path.exists() {
            return Ok(false);
        }

        let state = self.read_state();
        let mut failed: BTreeMap<String, Option<String>> = BTreeMap::new();
        for (role_str, maybe_id) in state {
            let Some(id) = maybe_id else {
                continue;
            };
            let Some(role) = AudioRole::parse(&role_str) else {
                continue;
            };
            if self.backend.set_default(&id, role).is_err() {
                failed.insert(role_str, Some(id));
            }
        }

        if failed.is_empty() {
            if self.state_path.exists() {
                let _ = fs::remove_file(&self.state_path);
            }
        } else {
            let _ = self.write_state(&failed);
        }

        Ok(true)
    }

    fn read_state(&self) -> BTreeMap<String, Option<String>> {
        if !self.state_path.exists() {
            return BTreeMap::new();
        }
        let Ok(raw) = fs::read_to_string(&self.state_path) else {
            return BTreeMap::new();
        };
        let stripped = raw.trim_start_matches('\u{FEFF}');
        match serde_json::from_str::<BTreeMap<String, Option<String>>>(stripped) {
            Ok(map) => map,
            Err(_) => {
                self.backup_corrupt_state();
                BTreeMap::new()
            }
        }
    }

    fn backup_corrupt_state(&self) {
        if self.state_path.exists() {
            let corrupt_path = PathBuf::from(format!("{}.corrupt", self.state_path.display()));
            let _ = fs::rename(&self.state_path, corrupt_path);
        }
    }

    fn write_state(&self, state: &BTreeMap<String, Option<String>>) -> Result<(), String> {
        if let Some(parent) = self.state_path.parent() {
            fs::create_dir_all(parent).map_err(|e| format!("디렉터리 생성 실패: {e}"))?;
        }
        let json = serde_json::to_string(state).map_err(|e| e.to_string())?;
        let tmp_name = format!(
            "{}.{}.tmp",
            self.state_path
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or("audio-restore.json"),
            uuid::Uuid::new_v4().simple()
        );
        let tmp_path = self.state_path.with_file_name(tmp_name);
        let res = (|| -> std::io::Result<()> {
            fs::write(&tmp_path, json)?;
            fs::rename(&tmp_path, &self.state_path)?;
            Ok(())
        })();
        if res.is_err() {
            let _ = fs::remove_file(&tmp_path);
        }
        res.map_err(|e| format!("상태 파일 저장 실패: {e}"))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Mutex;

    struct FakeBackend {
        defaults: Mutex<BTreeMap<AudioRole, Option<String>>>,
        fail_role: Mutex<Option<AudioRole>>,
    }

    impl FakeBackend {
        fn new(initial: &str) -> Self {
            let mut map = BTreeMap::new();
            for role in AudioRole::ALL {
                map.insert(role, Some(initial.to_string()));
            }
            Self {
                defaults: Mutex::new(map),
                fail_role: Mutex::new(None),
            }
        }
    }

    impl DefaultOutputBackend for FakeBackend {
        fn get_default_id(&self, role: AudioRole) -> Option<String> {
            self.defaults.lock().unwrap().get(&role).cloned().flatten()
        }

        fn set_default(&self, device_id: &str, role: AudioRole) -> Result<(), String> {
            if *self.fail_role.lock().unwrap() == Some(role) {
                return Err("simulated failure".to_string());
            }
            self.defaults
                .lock()
                .unwrap()
                .insert(role, Some(device_id.to_string()));
            Ok(())
        }
    }

    #[test]
    fn ipolicy_config_vtable_static_size_and_slot_13_offset() {
        assert_eq!(
            std::mem::size_of::<IPolicyConfigVtbl>(),
            14 * std::mem::size_of::<usize>()
        );
        assert_eq!(
            std::mem::offset_of!(IPolicyConfigVtbl, set_default_endpoint),
            13 * std::mem::size_of::<usize>()
        );
    }

    #[test]
    fn audio_restore_json_roundtrip_partial_failure_and_corrupt_backup() {
        let dir = std::env::temp_dir().join(format!("ali_restore_test_{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();
        let state_path = dir.join("audio-restore.json");

        let sw = DefaultOutputSwitch::new(FakeBackend::new("speaker-orig"), state_path.clone());
        assert!(sw.needs_switch("cable-in"));
        let orig = sw.switch("cable-in").unwrap();
        assert_eq!(orig.as_deref(), Some("speaker-orig"));
        assert!(!sw.needs_switch("cable-in"));

        // 스키마 검증: Console, Multimedia, Communications 키가 저장되어야 한다.
        let json: serde_json::Value =
            serde_json::from_str(&fs::read_to_string(&state_path).unwrap()).unwrap();
        assert_eq!(json["Console"], "speaker-orig");
        assert_eq!(json["Multimedia"], "speaker-orig");
        assert_eq!(json["Communications"], "speaker-orig");

        // 한 역할이 실패해도 나머지는 복구되고 실패한 역할만 남아야 한다.
        *sw.backend.fail_role.lock().unwrap() = Some(AudioRole::Communications);
        assert!(sw.restore_pending().unwrap());
        assert_eq!(
            sw.backend.get_default_id(AudioRole::Multimedia).as_deref(),
            Some("speaker-orig")
        );
        assert!(state_path.exists());
        let left: serde_json::Value =
            serde_json::from_str(&fs::read_to_string(&state_path).unwrap()).unwrap();
        assert!(left.get("Multimedia").is_none());
        assert_eq!(left["Communications"], "speaker-orig");

        // 나머지 복구 성공 시 파일 삭제
        *sw.backend.fail_role.lock().unwrap() = None;
        assert!(sw.restore_pending().unwrap());
        assert!(!state_path.exists());

        // 손상 JSON 시 .corrupt 백업 후 빈 상태로 처리
        fs::write(&state_path, "{broken!").unwrap();
        assert!(sw.restore_pending().unwrap());
        assert!(dir.join("audio-restore.json.corrupt").exists());

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn find_cables_matches_index_prefixed_names_and_prioritizes_vb_cable() {
        let render = vec![
            AudioDeviceDto {
                id: "r1".into(),
                name: "Other Cable Input (Virtual)".into(),
                is_default: false,
            },
            AudioDeviceDto {
                id: "r2".into(),
                name: "2 - CABLE Input (VB-Audio Virtual Cable)".into(),
                is_default: false,
            },
        ];
        let capture = vec![AudioDeviceDto {
            id: "c2".into(),
            name: "2 - CABLE Output (VB-Audio Virtual Cable)".into(),
            is_default: false,
        }];
        let cables = find_cables(&render, &capture);
        assert_eq!(cables.len(), 2);
        assert_eq!(cables[0].0.id, "r2");
        assert_eq!(cables[0].1.as_ref().map(|c| c.id.as_str()), Some("c2"));
    }
}
