using System.Collections.Concurrent;
using NAudio.Wave;
using Tli.App.Audio;
using Tli.Core.Audio;
using Tli.Core.Captions;
using Tli.Core.Engines;
using Tli.Core.Modes;
using Tli.Engines.Compare;

namespace Tli.App.Tests;

/// <summary>
/// AudioSession의 엔진 경로를 가짜 공급자로 검증한다(하드웨어·네트워크 없음).
/// 세션은 StartEngineOnlyForTestAsync 이음매로 캡처가 열린 것처럼 만든다 — 실제 캡처·재생 장치는 열지 않는다.
/// 가정: UI 컨텍스트는 Post를 그 자리에서 실행하는 대역이다(실제 UI의 FIFO 순서는 호출 순서와 같다).
/// </summary>
public class AudioSessionTests
{
    private static readonly WaveFormat Format = new(16000, 16, 1);   // 엔진 형식 그대로라 변환이 필요 없다

    private sealed class InlineContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
        public override void Send(SendOrPostCallback d, object? state) => d(state);
    }

    private sealed class FakeProvider(string name = "가짜") : ISpeechProvider
    {
        public string Name { get; } = name;
        public EngineStatus Status { get; private set; } = EngineStatus.Stopped;
        public Exception? StartFailure { get; init; }
        /// <summary>정지(드레인) 중에 내보낼 마지막 확정 자막 ID. null이면 내보내지 않는다.</summary>
        public string? DrainCaptionId { get; init; }
        /// <summary>true이면 StartAsync가 취소될 때까지 끝나지 않는다(연결 중 상태).</summary>
        public bool StartBlocksUntilCancelled { get; init; }
        /// <summary>true이면 StartAsync가 이미 취소된 작업을 돌려준다(공급자가 스스로 취소한 경우).</summary>
        public bool StartCancelledByProvider { get; init; }
        /// <summary>설정하면 StopAsync가 이 작업이 끝날 때까지 기다린다(정지 드레인 중 상태).</summary>
        public Task? StopBlock { get; init; }
        public bool DisposeNeverCompletes { get; init; }
        public TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StopCalls;
        public event EventHandler<CaptionUpdate>? CaptionUpdated;
        public event EventHandler<EngineStatusChangedEventArgs>? StatusChanged;

        public async Task StartAsync(CancellationToken ct)
        {
            StartEntered.TrySetResult();
            if (StartCancelledByProvider) throw new OperationCanceledException();
            if (StartBlocksUntilCancelled) await Task.Delay(Timeout.Infinite, ct);
            if (StartFailure is not null) throw StartFailure;
            Status = EngineStatus.Running;
        }

        public ValueTask SendAudioAsync(AudioChunk chunk, CancellationToken ct) => ValueTask.CompletedTask;

        public async Task StopAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref StopCalls);
            StopEntered.TrySetResult();
            if (StopBlock is not null) await StopBlock.WaitAsync(ct);
            await Task.Delay(30, ct);   // 드레인에 걸리는 시간
            if (DrainCaptionId is { } id) Emit(id);
            Status = EngineStatus.Stopped;
        }

        public ValueTask DisposeAsync() =>
            DisposeNeverCompletes ? new ValueTask(new TaskCompletionSource().Task) : ValueTask.CompletedTask;

        public void Emit(string id) => CaptionUpdated?.Invoke(this, CaptionUpdate.Upsert(new CaptionSegment
        {
            SentenceId = id,
            SourceText = "마지막 문장",
            SourceState = CaptionState.Final,
            UpdatedAt = DateTimeOffset.UtcNow,
            EngineName = Name,
        }));

        public void RaiseStatus(EngineStatus status, string? message) =>
            StatusChanged?.Invoke(this, new EngineStatusChangedEventArgs(status, message));
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly DeviceCatalog _devices = new();
        public ConcurrentQueue<string> Log { get; } = new();
        public AudioSession Session { get; }
        public EngineCatalog Engines { get; } = new();

        public Rig()
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new InlineContext());
            try { Session = new AudioSession(_devices, Engines); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }

            Session.CaptionUpdated += (_, u) => Log.Enqueue("caption:" + u.Segments[0].SentenceId);
            Session.EngineStopped += (_, _) => Log.Enqueue("stopped");
            Session.Notice += (_, text) => Log.Enqueue("notice:" + text);
        }

        public Rig With(string id, Func<ISpeechProvider> factory)
        {
            Engines.Register(new EngineOption(id, id, true), factory);
            return this;
        }

        /// <summary>실제 StartAsync/StopAsync 경로를 쓰되 장치 대신 가짜 캡처를 연다(하드웨어 없음).</summary>
        public Rig UseFakeCapture(string deviceId = "{mic-1}")
        {
            Session.FakeCaptureForTest = (Format, deviceId);
            return this;
        }

        public Task StartRealAsync(string id, string? captureDeviceId = null) =>
            Session.StartAsync(OutputMode.CaptionOnly, id, captureDeviceId, null);

        public Task StartEngineAsync(string id, Func<Task>? beforeEngineStart = null) =>
            Session.StartEngineOnlyForTestAsync(Format, id, OutputMode.CaptionOnly, beforeEngineStart);

        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync();
            _devices.Dispose();
        }
    }

    // ---- H1: 정지 중 마지막 자막을 버리지 않는다 ----
    [Fact]
    public async Task Stop_DeliversCaptionEmittedDuringProviderStop_BeforeEngineStopped()
    {
        var provider = new FakeProvider { DrainCaptionId = "drain-1" };
        await using var rig = new Rig().With("t", () => provider);
        await rig.StartEngineAsync("t");
        Assert.True(rig.Session.ActivePaths.HasFlag(AudioPaths.Engine));

        await rig.Session.StopAsync();
        await rig.Session.StopAsync();   // 이미 멈춘 세션의 중지는 공급자를 다시 정지하지 않고 EngineStopped도 다시 내지 않는다

        Assert.Equal(["caption:drain-1", "stopped"], rig.Log.ToArray());
        Assert.Equal(1, provider.StopCalls);
        Assert.False(rig.Session.ActivePaths.HasFlag(AudioPaths.Engine));
    }

    [Fact]
    public async Task Stop_CaptionEmittedAfterStopCompleted_IsDropped()
    {
        var provider = new FakeProvider();
        await using var rig = new Rig().With("t", () => provider);
        await rig.StartEngineAsync("t");
        await rig.Session.StopAsync();

        provider.Emit("late-1");   // 세대 증가·구독 해제 뒤의 늦은 이벤트(R13)

        Assert.DoesNotContain("caption:late-1", rig.Log);
    }

    // ---- H3: 비교 지표를 중지 뒤에도 보관, 다음 시작에서 초기화 ----
    [Fact]
    public async Task CompareMetrics_SurviveStop_AndAreClearedByNextEngineStart()
    {
        await using var rig = new Rig()
            .With("cmp", () => new CompareSpeechProvider(new FakeProvider("A"), new FakeProvider("B")))
            .With("plain", () => new FakeProvider());
        Assert.Null(rig.Session.GetCompareMetrics());

        await rig.StartEngineAsync("cmp");
        Assert.NotNull(rig.Session.GetCompareMetrics());   // 실행 중: 공급자에서 직접

        await rig.Session.StopAsync();
        var afterStop = rig.Session.GetCompareMetrics();   // 중지 뒤: 보관본
        Assert.NotNull(afterStop);
        Assert.Equal("A", afterStop.Primary.EngineName);
        Assert.Equal("B", afterStop.Secondary.EngineName);

        await rig.StartEngineAsync("plain");   // 비교가 아닌 엔진을 시작하면 이전 지표를 비운다
        Assert.Null(rig.Session.GetCompareMetrics());
    }

    // ---- M1: 취소 대상이 생기기 전의 중지 요청 ----
    [Fact]
    public async Task StopRequestedBeforeEngineStart_NeverCreatesProvider()
    {
        var created = 0;
        await using var rig = new Rig().With("t", () => { Interlocked.Increment(ref created); return new FakeProvider(); });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // 시작 쪽이 게이트를 잡고 엔진 시작 직전(= 캡처 첫 데이터 대기 구간)에서 기다린다.
        var start = rig.StartEngineAsync("t", async () => { entered.SetResult(); await release.Task; });
        await entered.Task;
        var stop = rig.Session.StopAsync();   // 이 시점엔 엔진 시작용 취소 대상이 없다
        release.SetResult();
        await start;
        await stop;

        Assert.Equal(0, created);
        Assert.False(rig.Session.ActivePaths.HasFlag(AudioPaths.Engine));
        Assert.DoesNotContain(rig.Log, line => line.StartsWith("notice:"));   // 사용자가 한 요청이라 실패 안내를 내지 않는다
    }

    [Fact]
    public async Task StartWithoutStopRequest_CreatesProvider()
    {
        var created = 0;
        await using var rig = new Rig().With("t", () => { Interlocked.Increment(ref created); return new FakeProvider(); });

        await rig.StartEngineAsync("t");

        Assert.Equal(1, created);
        Assert.True(rig.Session.ActivePaths.HasFlag(AudioPaths.Engine));
    }

    [Fact]
    public async Task StopFlag_IsClearedAfterStop_SoNextStartWorks()
    {
        var created = 0;
        await using var rig = new Rig().With("t", () => { Interlocked.Increment(ref created); return new FakeProvider(); });
        await rig.Session.StopAsync();   // 아무것도 없을 때의 중지가 다음 시작을 막으면 안 된다

        await rig.StartEngineAsync("t");

        Assert.Equal(1, created);
    }

    // ---- L2: 엔진 시작 실패 뒤 자동 재시도 금지 ----
    // B7: 다시 시작을 실제 StopAsync → StartAsync 경로로 한다(이음매가 막힘을 대신 풀지 않는다). 캡처만 가짜다.
    [Fact]
    public async Task EngineStartFailure_IsNotRetriedByLaterDeviceActivation_ButRetriesAfterUserStopStart()
    {
        var created = 0;
        await using var rig = new Rig().With("t", () =>
        {
            Interlocked.Increment(ref created);
            return new FakeProvider { StartFailure = new InvalidOperationException("연결 실패 key=SECRET") };
        }).UseFakeCapture();

        await rig.StartRealAsync("t");
        Assert.Equal(1, created);
        Assert.True(rig.Session.IsRunning);
        Assert.Contains("notice:" + AudioNotices.EngineFaulted, rig.Log);
        Assert.DoesNotContain(rig.Log, line => line.Contains("SECRET"));   // 예외 원문은 표시하지 않는다

        await rig.Session.HandleDeviceChangeAsync(new DeviceChange("{unrelated-device}", IsActive: true));
        await rig.Session.HandleDefaultDeviceChangedAsync();
        Assert.Equal(1, created);   // 무관한 장치 활성화·기본 장치 변경이 재연결을 일으키지 않는다

        await rig.Session.StopAsync();   // 사용자의 중지 → 시작
        Assert.False(rig.Session.IsRunning);
        await rig.StartRealAsync("t");
        Assert.Equal(2, created);
    }

    // ---- 언어 변경: 실행 중이면 엔진만 새로 만들고 캡처는 유지한다 ----
    [Fact]
    public async Task RestartEngine_WhileRunning_CreatesNewProviderAndKeepsCapture()
    {
        var created = 0;
        await using var rig = new Rig().With("t", () =>
        {
            Interlocked.Increment(ref created);
            return new FakeProvider();
        }).UseFakeCapture();

        await rig.Session.RestartEngineAsync();   // 중지 상태에서는 아무 일도 하지 않는다
        Assert.Equal(0, created);

        await rig.StartRealAsync("t");
        await rig.Session.RestartEngineAsync();

        Assert.Equal(2, created);
        Assert.True(rig.Session.IsRunning);
        Assert.True(rig.Session.ActivePaths.HasFlag(AudioPaths.Capture | AudioPaths.Engine));
        Assert.Contains("stopped", rig.Log);
    }

    // ---- B1: 연결 중 사용자가 중지하면 "엔진 시작이 취소되었습니다" 안내를 내지 않는다 ----
    [Fact]
    public async Task StopWhileConnecting_DoesNotShowEngineStartCancelledNotice()
    {
        var provider = new FakeProvider { StartBlocksUntilCancelled = true };
        await using var rig = new Rig().With("t", () => provider);

        var start = rig.StartEngineAsync("t");
        await provider.StartEntered.Task;   // 연결 중
        await rig.Session.StopAsync();
        await start;

        Assert.DoesNotContain("notice:" + AudioNotices.EngineStartCancelled, rig.Log);
        Assert.False(rig.Session.ActivePaths.HasFlag(AudioPaths.Engine));
    }

    [Fact]
    public async Task StartCancelledWithoutStopRequest_StillShowsEngineStartCancelledNotice()
    {
        await using var rig = new Rig().With("t", () => new FakeProvider { StartCancelledByProvider = true });

        await rig.StartEngineAsync("t");

        Assert.Contains("notice:" + AudioNotices.EngineStartCancelled, rig.Log);
    }

    // ---- B2: 정지 드레인 동안 엔진이 바쁘다(엔진 선택 잠금용) ----
    [Fact]
    public async Task IsEngineBusy_StaysTrueDuringStopDrain_ThenClears()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new FakeProvider { StopBlock = release.Task };
        await using var rig = new Rig().With("t", () => provider);
        Assert.False(rig.Session.IsEngineBusy);
        await rig.StartEngineAsync("t");
        Assert.True(rig.Session.IsEngineBusy);

        var stop = rig.Session.StopAsync();
        await provider.StopEntered.Task;

        Assert.False(rig.Session.IsRunning);        // 이미 중지 요청됨
        Assert.True(rig.Session.IsEngineBusy);      // 하지만 공급자는 드레인 중이다
        release.SetResult();
        await stop;
        Assert.False(rig.Session.IsEngineBusy);
    }

    // ---- B3: 겹친 중지는 카운터로 센다 ----
    [Fact]
    public async Task OverlappingStops_CountBothAndNeverCreateProvider_ThenCounterReturnsToZero()
    {
        var created = 0;
        await using var rig = new Rig().With("t", () => { Interlocked.Increment(ref created); return new FakeProvider(); });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = rig.StartEngineAsync("t", async () => { entered.SetResult(); await release.Task; });
        await entered.Task;

        var stopA = rig.Session.StopAsync();
        var stopB = rig.Session.StopAsync();
        Assert.Equal(2, rig.Session.PendingStopRequestsForTest);   // 불리언이었다면 1이다
        release.SetResult();
        await start;
        await Task.WhenAll(stopA, stopB);

        Assert.Equal(0, created);
        Assert.Equal(0, rig.Session.PendingStopRequestsForTest);
        Assert.DoesNotContain(rig.Log, line => line.StartsWith("notice:"));
    }

    // ---- B4: 공급자 해제에도 제한 시간 ----
    [Fact]
    public async Task Stop_DoesNotHang_WhenProviderDisposeNeverCompletes()
    {
        var provider = new FakeProvider { DisposeNeverCompletes = true };
        await using var rig = new Rig().With("t", () => provider);
        rig.Session.ProviderDisposeTimeout = TimeSpan.FromMilliseconds(100);
        await rig.StartEngineAsync("t");

        var stop = rig.Session.StopAsync();

        Assert.Same(stop, await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(10))));
        await stop;
        Assert.Contains("stopped", rig.Log);
        Assert.False(rig.Session.IsEngineBusy);
    }

    // ---- B8: 기본 장치 변경 알림이 분리 알림보다 먼저 온 순서 ----
    [Fact]
    public async Task DefaultChangedThenDefaultCaptureRemoved_ReopensCaptureOnCurrentDefault()
    {
        await using var rig = new Rig().With("t", () => new FakeProvider()).UseFakeCapture("{old-default}");
        await rig.StartRealAsync("t");   // 캡처 장치 = 시스템 기본(null)
        Assert.Equal("{old-default}", rig.Session.ActiveCaptureDeviceId);

        await rig.Session.HandleDefaultDeviceChangedAsync();   // 1) 먼저 온 기본 장치 변경: 캡처가 아직 열려 있어 할 일이 없다
        Assert.Equal("{old-default}", rig.Session.ActiveCaptureDeviceId);

        rig.Session.FakeCaptureForTest = (Format, "{new-default}");   // 이제 열면 새 기본 장치가 열린다
        await rig.Session.HandleDeviceChangeAsync(new DeviceChange("{old-default}", IsActive: false));   // 2) 뒤이어 온 분리

        Assert.True(rig.Session.ActivePaths.HasFlag(AudioPaths.Capture));
        Assert.Equal("{new-default}", rig.Session.ActiveCaptureDeviceId);
        Assert.Contains("notice:" + AudioNotices.DeviceRecovered, rig.Log);
        Assert.DoesNotContain("notice:" + AudioNotices.CaptureLost, rig.Log);
    }

    [Fact]
    public async Task PinnedCaptureRemoved_IsNotReopened_AndShowsCaptureLost()
    {
        await using var rig = new Rig().With("t", () => new FakeProvider()).UseFakeCapture("{mic-1}");
        await rig.StartRealAsync("t", captureDeviceId: "{mic-1}");

        await rig.Session.HandleDeviceChangeAsync(new DeviceChange("{mic-1}", IsActive: false));

        Assert.False(rig.Session.ActivePaths.HasFlag(AudioPaths.Capture));
        Assert.Contains("notice:" + AudioNotices.CaptureLost, rig.Log);
    }

    [Fact]
    public async Task RepeatedCaptureLossWithinMinInterval_ReopensOnlyOnce()
    {
        await using var rig = new Rig().With("t", () => new FakeProvider()).UseFakeCapture("{a}");
        await rig.StartRealAsync("t");
        await rig.Session.HandleDeviceChangeAsync(new DeviceChange("{a}", IsActive: false));   // 1회차: 다시 열림
        Assert.True(rig.Session.ActivePaths.HasFlag(AudioPaths.Capture));

        await rig.Session.HandleDeviceChangeAsync(new DeviceChange("{a}", IsActive: false));   // 곧바로 또 분리: 재시도 폭주 방지

        Assert.False(rig.Session.ActivePaths.HasFlag(AudioPaths.Capture));
        Assert.Contains("notice:" + AudioNotices.CaptureLost, rig.Log);
    }

    // ---- M5: 비교 모드 부분 장애는 Running 상태의 전용 안내로 ----
    [Fact]
    public async Task ComparePartialFault_WhileRunning_RaisesDedicatedNotice()
    {
        await using var rig = new Rig().With("cmp", () => new CompareSpeechProvider(
            new FakeProvider("A"),
            new FakeProvider("B") { StartFailure = new InvalidOperationException("B 실패") }));

        await rig.StartEngineAsync("cmp");

        Assert.Contains("notice:" + EngineNoticeMapper.ComparePartialFault, rig.Log);
        Assert.True(rig.Session.ActivePaths.HasFlag(AudioPaths.Engine));   // 한쪽이 살아 있으므로 엔진 경로는 유지된다
    }

    // ---- 이음매 자체 점검: 정지 뒤 공급자 상태 ----
    [Fact]
    public async Task Stop_EmitsEngineStoppedOnce_AndStatusShowsNoEngine()
    {
        await using var rig = new Rig().With("t", () => new FakeProvider());
        await rig.StartEngineAsync("t");
        Assert.NotNull(rig.Session.GetStatus().EngineName);

        await rig.Session.StopAsync();

        Assert.Single(rig.Log, "stopped");
        var status = rig.Session.GetStatus();
        Assert.Null(status.EngineName);
        Assert.Equal(0, status.EngineQueueLength);
    }
}
