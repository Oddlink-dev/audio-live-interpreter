use std::fs::{self, File, OpenOptions};
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::sync::mpsc::{self, SyncSender};
use std::thread;

use chrono::{Days, Local, NaiveDate};
use tracing_subscriber::fmt::MakeWriter;

pub const LOG_RETENTION_DAYS: u64 = 7;
const LOG_CHANNEL_CAPACITY: usize = 512;
const LOG_FILE_PREFIX: &str = "ali-";
const LOG_FILE_SUFFIX: &str = ".log";

/// `%AppData%\ALI\logs` 기본 로그 디렉터리 경로.
pub fn default_log_dir() -> PathBuf {
    crate::settings::app_data_ali_dir().join("logs")
}

fn log_file_path_for_date(dir: &Path, date: NaiveDate) -> PathBuf {
    dir.join(format!(
        "{LOG_FILE_PREFIX}{}{LOG_FILE_SUFFIX}",
        date.format("%Y-%m-%d")
    ))
}

fn parse_log_file_date(file_name: &str) -> Option<NaiveDate> {
    let middle = file_name
        .strip_prefix(LOG_FILE_PREFIX)?
        .strip_suffix(LOG_FILE_SUFFIX)?;
    if middle.len() != 10 {
        return None;
    }
    NaiveDate::parse_from_str(middle, "%Y-%m-%d").ok()
}

/// 보관 기간(`retention_days`)을 초과한 `ali-YYYY-MM-DD.log` 정규 파일만 정리한다.
/// - `today - retention_days` 당일은 보관하고, 그 이전 날짜(`file_date < cutoff`)만 삭제한다.
/// - 심볼릭 링크는 따라가지 않는다.
pub fn prune_old_logs(dir: &Path, today: NaiveDate, retention_days: u64) -> usize {
    let Ok(entries) = fs::read_dir(dir) else {
        return 0;
    };
    let Some(cutoff) = today.checked_sub_days(Days::new(retention_days.max(1))) else {
        return 0;
    };
    let mut removed = 0usize;
    for entry in entries.flatten() {
        let is_regular_file = entry.file_type().map(|t| t.is_file()).unwrap_or(false);
        if !is_regular_file {
            continue;
        }
        let path = entry.path();
        let Some(name) = path.file_name().and_then(|s| s.to_str()) else {
            continue;
        };
        if let Some(file_date) = parse_log_file_date(name) {
            if file_date < cutoff && fs::remove_file(&path).is_ok() {
                removed += 1;
            }
        }
    }
    removed
}

struct RotatingState {
    dir: PathBuf,
    retention_days: u64,
    current_date: NaiveDate,
    last_open_attempt_date: Option<NaiveDate>,
    file: Option<File>,
}

impl RotatingState {
    fn open_for_date(dir: &Path, date: NaiveDate) -> io::Result<File> {
        fs::create_dir_all(dir)?;
        OpenOptions::new()
            .create(true)
            .append(true)
            .open(log_file_path_for_date(dir, date))
    }

    fn write_entry(&mut self, date: NaiveDate, bytes: &[u8]) {
        if bytes.is_empty() {
            return;
        }
        if self.current_date != date || (self.file.is_none() && self.last_open_attempt_date != Some(date)) {
            self.current_date = date;
            self.last_open_attempt_date = Some(date);
            match Self::open_for_date(&self.dir, date) {
                Ok(f) => {
                    self.file = Some(f);
                    let _ = prune_old_logs(&self.dir, date, self.retention_days);
                }
                Err(_) => {
                    self.file = None;
                }
            }
        }
        if let Some(file) = self.file.as_mut() {
            if file.write_all(bytes).is_err() {
                // 쓰기 실패 시 파일 핸들을 닫고 같은 날 반복 재오픈 폭주를 막는다.
                self.file = None;
            }
        }
    }

    fn flush(&mut self) {
        if let Some(file) = self.file.as_mut() {
            let _ = file.flush();
        }
    }
}

enum LogMsg {
    Entry { date: NaiveDate, bytes: Vec<u8> },
    Flush(mpsc::SyncSender<()>),
}

/// 전용 백그라운드 스레드 + 유계 채널(`sync_channel(512)`) 기반 비차단 일별 로테이션 파일 로거.
/// - Tokio 워커/오디오 스레드를 절대 블로킹하지 않으며(채널 가득 차면 드롭), 쓰기 실패 시 패닉 없이 무시한다.
/// - 시크릿·토큰·자막 본문은 호출부에서 절대 기록하지 않는다.
#[derive(Clone)]
pub struct DailyFileMakeWriter {
    tx: SyncSender<LogMsg>,
}

impl DailyFileMakeWriter {
    pub fn new(dir: PathBuf, retention_days: u64) -> io::Result<Self> {
        let today = Local::now().date_naive();
        let file = RotatingState::open_for_date(&dir, today)?;
        let _ = prune_old_logs(&dir, today, retention_days);

        let (tx, rx) = mpsc::sync_channel::<LogMsg>(LOG_CHANNEL_CAPACITY);
        let mut state = RotatingState {
            dir,
            retention_days,
            current_date: today,
            last_open_attempt_date: Some(today),
            file: Some(file),
        };

        thread::Builder::new()
            .name("ali-log-writer".to_string())
            .spawn(move || {
                while let Ok(msg) = rx.recv() {
                    match msg {
                        LogMsg::Entry { date, bytes } => state.write_entry(date, &bytes),
                        LogMsg::Flush(done) => {
                            state.flush();
                            let _ = done.try_send(());
                        }
                    }
                }
                state.flush();
            })?;

        Ok(Self { tx })
    }

    #[cfg(test)]
    fn try_send_for_date(&self, date: NaiveDate, bytes: Vec<u8>) {
        let _ = self.tx.try_send(LogMsg::Entry { date, bytes });
    }

    #[cfg(test)]
    fn flush_sync(&self) {
        let (done_tx, done_rx) = mpsc::sync_channel(1);
        if self.tx.send(LogMsg::Flush(done_tx)).is_ok() {
            let _ = done_rx.recv();
        }
    }
}

pub struct DailyFileWriterGuard {
    tx: SyncSender<LogMsg>,
    buf: Vec<u8>,
}

impl Write for DailyFileWriterGuard {
    fn write(&mut self, buf: &[u8]) -> io::Result<usize> {
        self.buf.extend_from_slice(buf);
        Ok(buf.len())
    }

    fn flush(&mut self) -> io::Result<()> {
        if !self.buf.is_empty() {
            let bytes = std::mem::take(&mut self.buf);
            let date = Local::now().date_naive();
            let _ = self.tx.try_send(LogMsg::Entry { date, bytes });
        }
        Ok(())
    }
}

impl Drop for DailyFileWriterGuard {
    fn drop(&mut self) {
        let _ = self.flush();
    }
}

impl<'a> MakeWriter<'a> for DailyFileMakeWriter {
    type Writer = DailyFileWriterGuard;

    fn make_writer(&'a self) -> Self::Writer {
        DailyFileWriterGuard {
            tx: self.tx.clone(),
            buf: Vec::with_capacity(256),
        }
    }
}

/// 앱 전역 tracing 구독자를 초기화한다.
/// `%AppData%\ALI\logs\ali-YYYY-MM-DD.log` 파일 로깅이 가능하면 비차단 파일로 기록하고,
/// 실패 시 기존 stderr 출력으로 안전하게 폴백한다.
pub fn init_logging() -> Option<PathBuf> {
    let filter = tracing_subscriber::EnvFilter::try_from_default_env()
        .unwrap_or_else(|_| tracing_subscriber::EnvFilter::new("info"));
    let log_dir = default_log_dir();
    if let Ok(writer) = DailyFileMakeWriter::new(log_dir.clone(), LOG_RETENTION_DAYS) {
        let _ = tracing_subscriber::fmt()
            .with_env_filter(filter)
            .with_ansi(false)
            .with_target(true)
            .with_writer(writer)
            .try_init();
        return Some(log_file_path_for_date(&log_dir, Local::now().date_naive()));
    }

    let _ = tracing_subscriber::fmt()
        .with_env_filter(filter)
        .try_init();
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn daily_file_writer_creates_dated_log_and_prunes_retention_boundary() {
        let dir = std::env::temp_dir().join(format!("ali_log_test_{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();

        let today = Local::now().date_naive();
        let expired = today.checked_sub_days(Days::new(8)).unwrap();
        let boundary_keep = today.checked_sub_days(Days::new(7)).unwrap();
        let expired_path = log_file_path_for_date(&dir, expired);
        let boundary_path = log_file_path_for_date(&dir, boundary_keep);
        let malformed_date_path = dir.join("ali-2026-1-5.log");
        let unrelated_path = dir.join("keep-me.txt");

        fs::write(&expired_path, "expired").unwrap();
        fs::write(&boundary_path, "boundary").unwrap();
        fs::write(&malformed_date_path, "malformed").unwrap();
        fs::write(&unrelated_path, "keep").unwrap();

        let mk = DailyFileMakeWriter::new(dir.clone(), LOG_RETENTION_DAYS).unwrap();
        {
            let mut w = mk.make_writer();
            w.write_all(b"INFO ali: started\n").unwrap();
        }
        mk.flush_sync();

        let today_path = log_file_path_for_date(&dir, today);
        assert!(today_path.exists());
        assert_eq!(fs::read_to_string(&today_path).unwrap(), "INFO ali: started\n");
        assert!(!expired_path.exists(), "today - 8d should be pruned");
        assert!(boundary_path.exists(), "today - 7d boundary should be kept");
        assert!(malformed_date_path.exists(), "non-YYYY-MM-DD filename should be untouched");
        assert!(unrelated_path.exists(), "unrelated file should be untouched");

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn date_rollover_switches_file_and_prunes_newly_expired_logs() {
        let dir = std::env::temp_dir().join(format!("ali_log_roll_{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&dir).unwrap();

        let today = Local::now().date_naive();
        let tomorrow = today.checked_add_days(Days::new(1)).unwrap();
        let boundary_today = today.checked_sub_days(Days::new(7)).unwrap();
        let boundary_path = log_file_path_for_date(&dir, boundary_today);
        fs::write(&boundary_path, "day-7").unwrap();

        let mk = DailyFileMakeWriter::new(dir.clone(), LOG_RETENTION_DAYS).unwrap();
        // 오늘은 day-7 보관
        assert!(boundary_path.exists());

        // 자정 지나 내일 날짜로 로그 유입 시 새 파일로 전환 + 어제의 day-7은 이제 day-8이라 정리됨
        mk.try_send_for_date(tomorrow, b"INFO ali: next day\n".to_vec());
        mk.flush_sync();

        let tomorrow_path = log_file_path_for_date(&dir, tomorrow);
        assert!(tomorrow_path.exists());
        assert_eq!(fs::read_to_string(&tomorrow_path).unwrap(), "INFO ali: next day\n");
        assert!(!boundary_path.exists(), "previous day-7 becomes expired on rollover");

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn prune_missing_dir_and_init_on_regular_file_fail_safely() {
        let missing = std::env::temp_dir().join(format!("ali_log_missing_{}", uuid::Uuid::new_v4()));
        assert_eq!(prune_old_logs(&missing, Local::now().date_naive(), 7), 0);

        // 디렉터리 자리에 일반 파일이 있으면 Err 반환 (init_logging은 stderr 폴백)
        let blocker = std::env::temp_dir().join(format!("ali_log_blocker_{}", uuid::Uuid::new_v4()));
        fs::write(&blocker, "not a dir").unwrap();
        assert!(DailyFileMakeWriter::new(blocker.clone(), 7).is_err());

        // file == None 상태에서도 write_entry는 패닉 없이 조용히 드롭하며 같은 날 재오픈 폭주를 하지 않는다
        let mut st = RotatingState {
            dir: blocker.clone(),
            retention_days: 7,
            current_date: Local::now().date_naive(),
            last_open_attempt_date: Some(Local::now().date_naive()),
            file: None,
        };
        st.write_entry(Local::now().date_naive(), b"should drop silently\n");
        assert!(st.file.is_none());

        let _ = fs::remove_file(&blocker);
    }
}
