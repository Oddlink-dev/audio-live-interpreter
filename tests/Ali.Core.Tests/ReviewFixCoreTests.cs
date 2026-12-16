using Ali.Core.Audio;
using Ali.Core.Captions;
using Ali.Core.Display;
using Ali.Core.Engines;
using Ali.Core.Modes;

namespace Ali.Core.Tests;

/// <summary>리뷰 07 재구현분(M2, M6, M7, L4)의 순수 규칙 테스트.</summary>
public class ReviewFixCoreTests
{
    private const AudioPaths CaptionDesired = AudioPaths.Capture | AudioPaths.Engine;

    // ---- M2: 기본 장치 변경 ----
    [Fact]
    public void DefaultChanged_CaptureDroppedWhileRunning_Reconciles() =>
        Assert.Equal(DeviceChangeAction.Reconcile,
            DeviceChangeRules.DecideAfterDefaultChanged(running: true, AudioPaths.Engine, CaptionDesired));

    [Fact]
    public void DefaultChanged_AllPathsOpen_DoesNotTouchOpenDevices() =>
        Assert.Equal(DeviceChangeAction.None,
            DeviceChangeRules.DecideAfterDefaultChanged(running: true, CaptionDesired, CaptionDesired));

    [Fact]
    public void DefaultChanged_WhenStopped_DoesNothing() =>
        Assert.Equal(DeviceChangeAction.None,
            DeviceChangeRules.DecideAfterDefaultChanged(running: false, AudioPaths.None, AudioPaths.None));

    // ---- B8: 기본 장치 변경 알림이 분리 알림보다 먼저 온 순서 ----
    [Fact]
    public void DefaultChangedBeforeRemoval_NothingToReconcileThen_SoCaptureLossMustRetryOnce()
    {
        // 1) 기본 장치 변경 알림 시점: 캡처가 아직 열려 있어 복구할 것이 없다.
        Assert.Equal(DeviceChangeAction.None,
            DeviceChangeRules.DecideAfterDefaultChanged(running: true, CaptionDesired, CaptionDesired));

        // 2) 이어서 분리 알림: 기본 장치(null)를 쓰던 캡처가 닫힌다 → 현재 기본 장치로 1회 다시 열어 본다.
        Assert.True(DeviceChangeRules.ShouldReconcileAfterCaptureLoss(running: true, configuredCaptureId: null, sinceLastAttempt: null));
    }

    [Fact]
    public void CaptureLoss_PinnedDevice_IsNotRetried() =>
        Assert.False(DeviceChangeRules.ShouldReconcileAfterCaptureLoss(running: true, configuredCaptureId: "{mic-1}", sinceLastAttempt: null));

    [Fact]
    public void CaptureLoss_WhenNotRunning_IsNotRetried() =>
        Assert.False(DeviceChangeRules.ShouldReconcileAfterCaptureLoss(running: false, configuredCaptureId: null, sinceLastAttempt: null));

    [Fact]
    public void CaptureLoss_RepeatedWithinMinInterval_IsNotRetried_ButAfterIntervalIs()
    {
        var min = DeviceChangeRules.CaptureLossReconcileMinInterval;

        Assert.False(DeviceChangeRules.ShouldReconcileAfterCaptureLoss(true, null, min - TimeSpan.FromMilliseconds(1)));
        Assert.True(DeviceChangeRules.ShouldReconcileAfterCaptureLoss(true, null, min));
    }

    // ---- A5: 콤보 상자 항목의 접근성 이름 ----
    [Fact]
    public void EngineOption_ToString_IsDisplayName() =>
        Assert.Equal("가짜 엔진 (테스트)", new EngineOption("fake", "가짜 엔진 (테스트)", true).ToString());

    // ---- M6: 큐 길이 ----
    [Fact]
    public void QueueCount_TracksPendingChunks_AndDropsOldestWhenFull()
    {
        var queue = new BoundedAudioQueue(2);
        Assert.Equal(0, queue.Count);

        for (var i = 0; i < 3; i++) queue.TryWrite(new AudioChunk(i, TimeSpan.Zero, new byte[4]));

        Assert.Equal(2, queue.Count);
        Assert.Equal(1, queue.DroppedCount);
    }

    [Fact]
    public void DropsText_HasDroppedOverflowsAndQueueLength() =>
        Assert.Equal("누락: 엔진 3 / 재생 1 · 큐 12/300", StatusBarText.Drops(3, 1, 12, 300));

    // ---- M7: 외부 전송 표기 ----
    [Theory]
    [InlineData(null, "soniox", false, "외부 전송: 없음(대기) — 시작하면 Soniox로 전송")]
    [InlineData(null, "compare", false, "외부 전송: 없음(대기) — 시작하면 Soniox로 전송")]
    [InlineData(null, "whisper", false, "외부 전송: 없음(대기)")]
    [InlineData(null, "fake", false, "외부 전송: 없음(대기)")]
    [InlineData(null, "soniox", true, "외부 전송: 없음")]       // 스피커만: 실행 중이지만 엔진이 없다
    [InlineData("soniox", "soniox", true, "외부 전송: Soniox")]
    [InlineData("whisper", "soniox", true, "외부 전송: 없음")]    // 선택과 실제 엔진이 다르면 실제를 따른다
    public void Transmission_Text_DistinguishesSelectedFromActive(string? active, string? selected, bool running, string expected) =>
        Assert.Equal(expected, EngineTransmission.StatusText(active, selected, running));

    // ---- L4: 비교 엔진 이름 충돌 ----
    [Theory]
    [InlineData("Soniox", "Soniox")]
    [InlineData("", "Whisper")]
    [InlineData("Soniox", null)]
    public void TrySetEngines_InvalidNames_ReturnsFalseWithoutThrowing_AndKeepsUnconfigured(string? left, string? right)
    {
        var router = new CompareCaptionRouter();

        Assert.False(router.TrySetEngines(left, right));
        Assert.False(router.IsConfigured);
    }

    [Fact]
    public void TrySetEngines_ValidNames_Configures()
    {
        var router = new CompareCaptionRouter();

        Assert.True(router.TrySetEngines("Soniox", "Whisper"));
        Assert.Equal("Soniox", router.LeftName);
        Assert.Equal("Whisper", router.RightName);
    }
}
