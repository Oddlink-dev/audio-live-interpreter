use std::collections::HashMap;
use std::fmt;
use std::sync::Mutex;

use zeroize::Zeroizing;

pub const KEY_SONIOX_API: &str = "ALI:SonioxApiKey";
pub const KEY_REMOTE_SERVER_TOKEN: &str = "ALI:RemoteServerToken";

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum SecretError {
    EmptyKey,
    EmptyValue,
    CorruptEncoding,
    AccessFailed,
}

impl fmt::Display for SecretError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            SecretError::EmptyKey => write!(f, "시크릿 키는 비어 있을 수 없습니다."),
            SecretError::EmptyValue => write!(f, "시크릿 값은 비어 있을 수 없습니다."),
            SecretError::CorruptEncoding => {
                write!(f, "저장된 자격 증명 인코딩이 손상되었습니다.")
            }
            SecretError::AccessFailed => {
                write!(
                    f,
                    "키 저장소에 접근하지 못했습니다 — Windows 자격 증명 관리자를 확인하세요."
                )
            }
        }
    }
}

impl std::error::Error for SecretError {}

pub trait SecretStore: Send + Sync {
    fn get(&self, key: &str) -> Result<Option<Zeroizing<String>>, SecretError>;
    fn set(&self, key: &str, value: &str) -> Result<(), SecretError>;
    fn delete(&self, key: &str) -> Result<bool, SecretError>;
    fn exists(&self, key: &str) -> Result<bool, SecretError>;
}

/// UTF-16LE (BOM 없음) 바이트 배열을 안전하게 디코딩한다. 홀수 바이트 길이는 손상으로 거부한다.
pub fn decode_utf16le_no_bom(bytes: &[u8]) -> Result<Zeroizing<String>, SecretError> {
    if bytes.len() % 2 != 0 {
        return Err(SecretError::CorruptEncoding);
    }
    let mut u16_buf: Zeroizing<Vec<u16>> = Zeroizing::new(Vec::with_capacity(bytes.len() / 2));
    for pair in bytes.chunks_exact(2) {
        u16_buf.push(u16::from_le_bytes([pair[0], pair[1]]));
    }
    let decoded = String::from_utf16(&u16_buf).map_err(|_| SecretError::CorruptEncoding)?;
    Ok(Zeroizing::new(decoded))
}

/// 문자열을 UTF-16LE (BOM 없음) 바이트 배열로 인코딩한다.
pub fn encode_utf16le_no_bom(value: &str) -> Zeroizing<Vec<u8>> {
    let mut bytes = Zeroizing::new(Vec::with_capacity(value.len() * 2));
    for unit in value.encode_utf16() {
        bytes.extend_from_slice(&unit.to_le_bytes());
    }
    bytes
}

/// 단위 테스트용 인메모리 시크릿 저장소. Debug 출력에 값을 노출하지 않는다.
#[derive(Default)]
pub struct InMemorySecretStore {
    map: Mutex<HashMap<String, Zeroizing<String>>>,
}

impl InMemorySecretStore {
    pub fn new() -> Self {
        Self::default()
    }
}

impl fmt::Debug for InMemorySecretStore {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("InMemorySecretStore")
    }
}

impl SecretStore for InMemorySecretStore {
    fn get(&self, key: &str) -> Result<Option<Zeroizing<String>>, SecretError> {
        if key.trim().is_empty() {
            return Err(SecretError::EmptyKey);
        }
        let guard = self.map.lock().map_err(|_| SecretError::AccessFailed)?;
        Ok(guard.get(key).cloned())
    }

    fn set(&self, key: &str, value: &str) -> Result<(), SecretError> {
        if key.trim().is_empty() {
            return Err(SecretError::EmptyKey);
        }
        if value.trim().is_empty() {
            return Err(SecretError::EmptyValue);
        }
        let mut guard = self.map.lock().map_err(|_| SecretError::AccessFailed)?;
        guard.insert(key.to_string(), Zeroizing::new(value.to_string()));
        Ok(())
    }

    fn delete(&self, key: &str) -> Result<bool, SecretError> {
        if key.trim().is_empty() {
            return Err(SecretError::EmptyKey);
        }
        let mut guard = self.map.lock().map_err(|_| SecretError::AccessFailed)?;
        Ok(guard.remove(key).is_some())
    }

    fn exists(&self, key: &str) -> Result<bool, SecretError> {
        if key.trim().is_empty() {
            return Err(SecretError::EmptyKey);
        }
        let guard = self.map.lock().map_err(|_| SecretError::AccessFailed)?;
        Ok(guard.contains_key(key))
    }
}

/// Windows Credential Manager 저장소.
/// 기존 WPF `WindowsCredentialStore`와 100% 호환되는 UTF-16LE(BOM 없음) 바이너리 블롭 및
/// `CRED_TYPE_GENERIC (1)` / `CRED_PERSIST_LOCAL_MACHINE (2)`를 사용한다.
pub struct WindowsCredentialStore {
    target_prefix: String,
}

impl WindowsCredentialStore {
    pub fn new() -> Self {
        Self {
            target_prefix: String::new(),
        }
    }

    /// 단위 테스트 격리용 접두사 지정 생성자. 실제 사용자 자격 증명과 충돌하지 않게 분리한다.
    pub fn with_prefix(prefix: impl Into<String>) -> Self {
        Self {
            target_prefix: prefix.into(),
        }
    }

    fn build_target_name(&self, key: &str) -> Result<String, SecretError> {
        if key.trim().is_empty() {
            return Err(SecretError::EmptyKey);
        }
        if self.target_prefix.is_empty() {
            Ok(key.to_string())
        } else {
            Ok(format!("{}{}", self.target_prefix, key))
        }
    }
}

impl Default for WindowsCredentialStore {
    fn default() -> Self {
        Self::new()
    }
}

impl fmt::Debug for WindowsCredentialStore {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("WindowsCredentialStore")
    }
}

#[cfg(windows)]
mod win_cred {
    use super::*;
    use std::ffi::c_void;
    use windows::core::{PCWSTR, PWSTR};
    use windows::Win32::Foundation::{GetLastError, ERROR_NOT_FOUND};
    use windows::Win32::Security::Credentials::{
        CredDeleteW, CredFree, CredReadW, CredWriteW, CREDENTIALW, CRED_PERSIST_LOCAL_MACHINE,
        CRED_TYPE_GENERIC,
    };

    struct CredFreeGuard(*mut CREDENTIALW);

    impl Drop for CredFreeGuard {
        fn drop(&mut self) {
            if !self.0.is_null() {
                unsafe {
                    CredFree(self.0 as *const c_void);
                }
            }
        }
    }

    fn to_wide_null(s: &str) -> Zeroizing<Vec<u16>> {
        let mut wide: Vec<u16> = s.encode_utf16().collect();
        wide.push(0);
        Zeroizing::new(wide)
    }

    impl SecretStore for WindowsCredentialStore {
        fn get(&self, key: &str) -> Result<Option<Zeroizing<String>>, SecretError> {
            let target = self.build_target_name(key)?;
            let target_w = to_wide_null(&target);
            let mut cred_ptr: *mut CREDENTIALW = std::ptr::null_mut();

            let ok = unsafe {
                CredReadW(
                    PCWSTR(target_w.as_ptr()),
                    CRED_TYPE_GENERIC,
                    Some(0),
                    &mut cred_ptr,
                )
            };
            if ok.is_err() {
                let err = unsafe { GetLastError() };
                if err == ERROR_NOT_FOUND {
                    return Ok(None);
                }
                return Err(SecretError::AccessFailed);
            }

            // CredFree 호출 전에 반드시 Rust Zeroizing 버퍼로 복사 완료한다.
            let _guard = CredFreeGuard(cred_ptr);
            let cred = unsafe { &*cred_ptr };
            if cred.CredentialBlob.is_null() || cred.CredentialBlobSize == 0 {
                return Ok(None);
            }

            let blob_len = cred.CredentialBlobSize as usize;
            if blob_len % 2 != 0 {
                return Err(SecretError::CorruptEncoding);
            }

            let blob_slice = unsafe { std::slice::from_raw_parts(cred.CredentialBlob, blob_len) };
            decode_utf16le_no_bom(blob_slice).map(Some)
        }

        fn set(&self, key: &str, value: &str) -> Result<(), SecretError> {
            let target = self.build_target_name(key)?;
            if value.trim().is_empty() {
                return Err(SecretError::EmptyValue);
            }

            let target_w = to_wide_null(&target);
            let user_name = std::env::var("USERNAME").unwrap_or_default();
            let mut user_w = to_wide_null(&user_name);
            let mut blob = encode_utf16le_no_bom(value);

            let cred = CREDENTIALW {
                Flags: Default::default(),
                Type: CRED_TYPE_GENERIC,
                TargetName: PWSTR(target_w.as_ptr() as *mut u16),
                Comment: PWSTR::null(),
                LastWritten: Default::default(),
                CredentialBlobSize: blob.len() as u32,
                CredentialBlob: blob.as_mut_ptr(),
                Persist: CRED_PERSIST_LOCAL_MACHINE,
                AttributeCount: 0,
                Attributes: std::ptr::null_mut(),
                TargetAlias: PWSTR::null(),
                UserName: if user_name.is_empty() {
                    PWSTR::null()
                } else {
                    PWSTR(user_w.as_mut_ptr())
                },
            };

            let res = unsafe { CredWriteW(&cred, 0) };
            res.map_err(|_| SecretError::AccessFailed)
        }

        fn delete(&self, key: &str) -> Result<bool, SecretError> {
            let target = self.build_target_name(key)?;
            let target_w = to_wide_null(&target);

            let res = unsafe { CredDeleteW(PCWSTR(target_w.as_ptr()), CRED_TYPE_GENERIC, Some(0)) };
            if res.is_ok() {
                return Ok(true);
            }
            let err = unsafe { GetLastError() };
            if err == ERROR_NOT_FOUND {
                return Ok(false);
            }
            Err(SecretError::AccessFailed)
        }

        fn exists(&self, key: &str) -> Result<bool, SecretError> {
            let target = self.build_target_name(key)?;
            let target_w = to_wide_null(&target);
            let mut cred_ptr: *mut CREDENTIALW = std::ptr::null_mut();

            let res = unsafe {
                CredReadW(
                    PCWSTR(target_w.as_ptr()),
                    CRED_TYPE_GENERIC,
                    Some(0),
                    &mut cred_ptr,
                )
            };
            if res.is_ok() {
                let _guard = CredFreeGuard(cred_ptr);
                return Ok(true);
            }
            let err = unsafe { GetLastError() };
            if err == ERROR_NOT_FOUND {
                return Ok(false);
            }
            Err(SecretError::AccessFailed)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn utf16le_roundtrip_and_odd_byte_rejection() {
        let sample = "sk-test-한글-🔐-key";
        let bytes = encode_utf16le_no_bom(sample);
        // BOM이 없어야 한다
        assert!(!bytes.starts_with(&[0xFF, 0xFE]));
        assert_eq!(bytes.len(), sample.encode_utf16().count() * 2);
        let decoded = decode_utf16le_no_bom(&bytes).unwrap();
        assert_eq!(&*decoded, sample);

        // 홀수 바이트 길이 거부
        assert_eq!(
            decode_utf16le_no_bom(&[0x41, 0x00, 0x42]).unwrap_err(),
            SecretError::CorruptEncoding
        );
    }

    #[test]
    fn windows_credential_store_isolated_roundtrip_and_odd_blob_check() {
        let prefix = format!("ALI_TEST_{}_", uuid::Uuid::new_v4());
        let store = WindowsCredentialStore::with_prefix(&prefix);
        let key = KEY_SONIOX_API;

        // cleanup guard
        struct Cleanup<'a>(&'a WindowsCredentialStore, &'a str);
        impl Drop for Cleanup<'_> {
            fn drop(&mut self) {
                let _ = self.0.delete(self.1);
            }
        }
        let _cleanup = Cleanup(&store, key);

        assert!(!store.exists(key).unwrap());
        assert!(store.get(key).unwrap().is_none());

        store.set(key, "soniox-secret-한글-123").unwrap();
        assert!(store.exists(key).unwrap());
        let got = store.get(key).unwrap().unwrap();
        assert_eq!(&*got, "soniox-secret-한글-123");

        // Debug 출력에 시크릿이 포함되지 않는지 검증
        let debug_str = format!("{store:?}");
        assert!(!debug_str.contains("soniox-secret"));

        assert!(store.delete(key).unwrap());
        assert!(!store.exists(key).unwrap());
        assert!(!store.delete(key).unwrap());
    }

    #[test]
    #[cfg(windows)]
    fn windows_credential_store_rejects_odd_byte_credential_blob() {
        use windows::core::PWSTR;
        use windows::Win32::Security::Credentials::{
            CredWriteW, CREDENTIALW, CRED_PERSIST_LOCAL_MACHINE, CRED_TYPE_GENERIC,
        };

        let prefix = format!("ALI_TEST_ODD_{}_", uuid::Uuid::new_v4());
        let store = WindowsCredentialStore::with_prefix(&prefix);
        let full_target = format!("{prefix}{KEY_REMOTE_SERVER_TOKEN}");
        let mut target_w: Vec<u16> = full_target.encode_utf16().chain([0]).collect();
        let mut odd_blob = [0x41u8, 0x00, 0x42u8]; // 3바이트(홀수)

        let cred = CREDENTIALW {
            Flags: Default::default(),
            Type: CRED_TYPE_GENERIC,
            TargetName: PWSTR(target_w.as_mut_ptr()),
            Comment: PWSTR::null(),
            LastWritten: Default::default(),
            CredentialBlobSize: odd_blob.len() as u32,
            CredentialBlob: odd_blob.as_mut_ptr(),
            Persist: CRED_PERSIST_LOCAL_MACHINE,
            AttributeCount: 0,
            Attributes: std::ptr::null_mut(),
            TargetAlias: PWSTR::null(),
            UserName: PWSTR::null(),
        };

        unsafe { CredWriteW(&cred, 0).unwrap() };
        let res = store.get(KEY_REMOTE_SERVER_TOKEN);
        let _ = store.delete(KEY_REMOTE_SERVER_TOKEN);
        assert_eq!(res.unwrap_err(), SecretError::CorruptEncoding);
    }
}
