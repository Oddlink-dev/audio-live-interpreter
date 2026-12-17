use std::time::Duration;

use crate::ipc::OutputMode;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct AudioPaths(u8);

impl AudioPaths {
    pub const NONE: Self = Self(0);
    pub const CAPTURE: Self = Self(1);
    pub const PLAYBACK: Self = Self(2);
    pub const ENGINE: Self = Self(4);

    pub fn has(self, flag: Self) -> bool {
        (self.0 & flag.0) == flag.0 && flag.0 != 0
    }

    pub fn insert(&mut self, flag: Self) {
        self.0 |= flag.0;
    }

    pub fn remove(&mut self, flag: Self) {
        self.0 &= !flag.0;
    }

    pub fn union(self, other: Self) -> Self {
        Self(self.0 | other.0)
    }

    pub fn diff(self, other: Self) -> Self {
        Self(self.0 & !other.0)
    }

    pub fn is_empty(self) -> bool {
        self.0 == 0
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PathAction {
    StartCapture,
    StartPlayback,
    StopPlayback,
    StopEngine,
    StartEngine,
    StopCapture,
}

/// 모드 전환 상태기 (순수 함수).
pub struct OutputModeRules;

impl OutputModeRules {
    /// 출력 모드가 `SpeakerOnly` 또는 `Both`이면 통역이 중지된 대기 상태에서도
    /// 캡처→재생 오디오 패스스루(`CAPTURE | PLAYBACK`)를 유지한다.
    /// `ENGINE`은 통역 세션이 실행 중(`session_running == true`)일 때만 활성화된다.
    pub fn desired(session_running: bool, mode: OutputMode) -> AudioPaths {
        let mut paths = AudioPaths::NONE;
        if matches!(mode, OutputMode::SpeakerOnly | OutputMode::Both) {
            paths.insert(AudioPaths::CAPTURE);
            paths.insert(AudioPaths::PLAYBACK);
        }
        if session_running {
            paths.insert(AudioPaths::CAPTURE);
            if matches!(mode, OutputMode::CaptionOnly | OutputMode::Both) {
                paths.insert(AudioPaths::ENGINE);
            }
        }
        paths
    }

    pub fn plan(current: AudioPaths, desired: AudioPaths) -> Vec<PathAction> {
        let starts = desired.diff(current);
        let stops = current.diff(desired);
        let mut actions = Vec::new();
        if starts.has(AudioPaths::CAPTURE) {
            actions.push(PathAction::StartCapture);
        }
        if starts.has(AudioPaths::PLAYBACK) {
            actions.push(PathAction::StartPlayback);
        }
        if stops.has(AudioPaths::PLAYBACK) {
            actions.push(PathAction::StopPlayback);
        }
        if stops.has(AudioPaths::ENGINE) {
            actions.push(PathAction::StopEngine);
        }
        if starts.has(AudioPaths::ENGINE) {
            actions.push(PathAction::StartEngine);
        }
        if stops.has(AudioPaths::CAPTURE) {
            actions.push(PathAction::StopCapture);
        }
        actions
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DeviceChange {
    pub device_id: String,
    pub is_active: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DeviceChangeAction {
    None,
    DropCapture,
    DropPlayback,
    Reconcile,
}

pub const CAPTURE_LOSS_RECONCILE_MIN_INTERVAL: Duration = Duration::from_secs(3);

/// 장치 분리/복구 판단 (순수 함수).
pub struct DeviceChangeRules;

impl DeviceChangeRules {
    pub fn decide(
        change: &DeviceChange,
        running: bool,
        active: AudioPaths,
        desired: AudioPaths,
        active_capture_id: Option<&str>,
        active_render_id: Option<&str>,
    ) -> DeviceChangeAction {
        if !change.is_active
            && active_capture_id == Some(change.device_id.as_str())
            && active.has(AudioPaths::CAPTURE)
        {
            return DeviceChangeAction::DropCapture;
        }
        if !change.is_active
            && active_render_id == Some(change.device_id.as_str())
            && active.has(AudioPaths::PLAYBACK)
        {
            return DeviceChangeAction::DropPlayback;
        }
        if change.is_active && (running || !desired.is_empty()) && active != desired {
            return DeviceChangeAction::Reconcile;
        }
        DeviceChangeAction::None
    }

    pub fn decide_after_default_changed(
        running: bool,
        active: AudioPaths,
        desired: AudioPaths,
    ) -> DeviceChangeAction {
        if (running || !desired.is_empty()) && active != desired {
            DeviceChangeAction::Reconcile
        } else {
            DeviceChangeAction::None
        }
    }

    pub fn should_reconcile_after_capture_loss(
        running: bool,
        configured_capture_id: Option<&str>,
        since_last_attempt: Option<Duration>,
    ) -> bool {
        running
            && configured_capture_id.is_none()
            && since_last_attempt.map_or(true, |d| d >= CAPTURE_LOSS_RECONCILE_MIN_INTERVAL)
    }
}

#[derive(Debug, Clone)]
pub enum DeviceEvent {
    DeviceChanged(DeviceChange),
    DefaultMultimediaChanged,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn output_mode_rules_default_and_transitions() {
        assert_eq!(OutputMode::default(), OutputMode::CaptionOnly);

        let desired = OutputModeRules::desired(true, OutputMode::CaptionOnly);
        assert!(desired.has(AudioPaths::CAPTURE));
        assert!(desired.has(AudioPaths::ENGINE));
        assert!(!desired.has(AudioPaths::PLAYBACK));

        // CaptionOnly -> Both: 캡처·엔진 유지, 재생만 추가
        let plan = OutputModeRules::plan(
            desired,
            OutputModeRules::desired(true, OutputMode::Both),
        );
        assert_eq!(plan, vec![PathAction::StartPlayback]);

        // Both -> SpeakerOnly: 재생·캡처 유지, 엔진만 중지
        let plan2 = OutputModeRules::plan(
            OutputModeRules::desired(true, OutputMode::Both),
            OutputModeRules::desired(true, OutputMode::SpeakerOnly),
        );
        assert_eq!(plan2, vec![PathAction::StopEngine]);

        // 대기 중(running=false): CaptionOnly는 비활성, Both/SpeakerOnly는 패스스루 유지
        assert_eq!(
            OutputModeRules::desired(false, OutputMode::CaptionOnly),
            AudioPaths::NONE
        );
        let idle_both = OutputModeRules::desired(false, OutputMode::Both);
        assert!(idle_both.has(AudioPaths::CAPTURE));
        assert!(idle_both.has(AudioPaths::PLAYBACK));
        assert!(!idle_both.has(AudioPaths::ENGINE));
        assert_eq!(
            OutputModeRules::desired(false, OutputMode::SpeakerOnly),
            idle_both
        );

        // Both 대기 패스스루 -> 통역 시작/중지: 소리 끊김 없이 엔진만 시작/중지
        assert_eq!(
            OutputModeRules::plan(idle_both, OutputModeRules::desired(true, OutputMode::Both)),
            vec![PathAction::StartEngine]
        );
        assert_eq!(
            OutputModeRules::plan(OutputModeRules::desired(true, OutputMode::Both), idle_both),
            vec![PathAction::StopEngine]
        );
    }

    #[test]
    fn device_change_rules_drop_and_recovery_throttle() {
        let mut active = AudioPaths::NONE;
        active.insert(AudioPaths::CAPTURE);
        active.insert(AudioPaths::PLAYBACK);
        active.insert(AudioPaths::ENGINE);

        assert_eq!(
            DeviceChangeRules::decide(
                &DeviceChange {
                    device_id: "cap-1".into(),
                    is_active: false,
                },
                true,
                active,
                active,
                Some("cap-1"),
                Some("ren-1")
            ),
            DeviceChangeAction::DropCapture
        );

        assert_eq!(
            DeviceChangeRules::decide(
                &DeviceChange {
                    device_id: "ren-1".into(),
                    is_active: false,
                },
                true,
                active,
                active,
                Some("cap-1"),
                Some("ren-1")
            ),
            DeviceChangeAction::DropPlayback
        );

        assert!(DeviceChangeRules::should_reconcile_after_capture_loss(
            true,
            None,
            None
        ));
        assert!(!DeviceChangeRules::should_reconcile_after_capture_loss(
            true,
            None,
            Some(Duration::from_secs(1))
        ));
        assert!(!DeviceChangeRules::should_reconcile_after_capture_loss(
            true,
            Some("explicit-id"),
            None
        ));
    }
}
