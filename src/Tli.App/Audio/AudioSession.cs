using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Tli.Core.Audio;
using Tli.Core.Captions;
using Tli.Core.Engines;
using Tli.Core.Modes;
using Tli.Engines.Compare;

namespace Tli.App.Audio;

/// <summary>사용자에게 보이는 고정 문구(계획 4.7, R9). 예외 원문·서버 본문·인식 원문은 여기에 넣지 않는다.</summary>
public static class AudioNotices
{
    public const string CaptureOpenFailed = "캡처 장치를 열 수 없습니다 — [설정]에서 장치를 선택하세요.";                                  // N1
    public const string RenderOpenFailed = "재생 장치를 열 수 없습니다 — [설정]에서 장치를 선택하세요. 자막 처리는 계속됩니다.";             // N2
    public const string CaptureLost = "캡처 장치가 분리되었습니다. 다시 연결하면 자동으로 재개합니다. 다른 장치는 [설정]에서 선택하세요.";      // N3
    public const string RenderLost = "재생 장치가 분리되었습니다. 자막 처리는 계속됩니다.";                                               // N4
    public const string EngineStartCancelled = "엔진 시작이 취소되었거나 시간 안에 끝나지 않았습니다 — 다시 시작하세요.";                    // N5
    public const string DeviceRecovered = "장치가 복구되었습니다.";                                                                   // N6
    public const string EngineFaulted = "엔진 오류로 자막 처리를 멈췄습니다 — 통역을 중지 후 다시 시작하세요. 원음 재생은 영향 없습니다.";      // N7
    public const string EngineQueueSaturated = "오디오 버퍼 포화 — 엔진 처리가 늦어 오래된 오디오를 버렸습니다(원음 재생은 영향 없음). 계속되면 통역을 중지 후 다시 시작하세요."; // N8
    public const string PlaybackBufferSaturated = "재생 버퍼 포화 — 출력 장치가 입력을 따라가지 못해 일부 원음을 버렸습니다. 계속되면 [설정]에서 재생 장치를 다시 선택하세요."; // N9
    public const string CaptureSilentTimeout = "캡처 장치에서 오디오가 들어오지 않습니다 — 장치 연결을 확인하세요.";                          // N10
    public const string SavedDeviceMissing = "저장된 장치를 찾을 수 없습니다 — 다시 선택하세요.";                                          // N11
    public const string CompareEngineNamesInvalid = "비교 모드 엔진 이름이 같거나 비어 있어 좌우 자막을 나눌 수 없습니다.";
}

public sealed record AudioSessionStatus(bool Running, OutputMode Mode, AudioPaths ActivePaths, float InputPeak,
    string? CaptureName, string? RenderName, string? EngineName, EngineStatus EngineStatus,
    long EngineSentBytes, long EngineDroppedChunks, long PlaybackOverflows, TimeSpan? LastFinalLatency,
    string? EngineId)
{
    /// <summary>엔진 큐에 대기 중인 청크 수(PRD 07 장애 표). 엔진 경로가 없으면 0. 기존 생성자 시그니처를 바꾸지 않으려고 init 속성으로 둔다.</summary>
    public int EngineQueueLength { get; init; }
}

/// <summary>
/// 캡처 1개를 재생 경로와 엔진 경로로 분기하는 세션.
/// 가정:
/// - 공개 비동기 메서드는 UI 스레드에서 호출한다. 내부 await는 ConfigureAwait(false)를 쓰지 않으므로 상태 변경은 UI 스레드에서 일어난다.
/// - 이벤트(CaptionUpdated/EngineStopped/Notice)는 항상 UI 컨텍스트에 Post해서 낸다. Post는 FIFO이므로 EngineStopped는 이후 새 엔진의 자막보다 먼저 도착한다.
/// - 캡처 형식은 장치 믹스 형식 그대로이며(WithFormat 금지, R12) 형식 변환은 EngineFormatConverter 한 곳뿐이다.
/// - 공유 모드 재생은 Windows 오디오 엔진이 샘플레이트·채널 변환을 한다(NAudio WasapiPlaybackCapability 문서).
/// - 엔진 오류(N7)와 엔진 시작 실패 뒤에는 자동 재시도하지 않는다. 사용자가 중지/시작하거나 모드·장치를 바꿀 때까지 엔진 경로를 막아 둔다.
/// - 엔진 정지 중(공급자 StopAsync가 끝나기 전)에는 세대·구독을 유지한다: 공급자가 정지 드레인으로 내는 마지막 확정 자막·번역을 받기 위해서다.
///   Post는 FIFO이므로 드레인 자막은 정지 완료(세대 증가·EngineStopped)보다 먼저 UI에 도착한다.
/// - 중지 요청(StopAsync)은 세션 단위 카운터로도 남긴다(B3: 겹친 중지 2건 사이에 값이 0으로 돌아가 엔진이 잠깐 연결되는 일이 없게 한다).
///   엔진 시작용 취소 대상이 생기기 전에 온 요청도 엔진 시작 직전에 확인한다.
/// - 캡처가 분리·장애로 닫히면 기본 장치를 쓰던 경우에 한해 현재 기본 장치로 1회 다시 열어 본다(B8, 최소 간격은 DeviceChangeRules).
/// </summary>
public sealed class AudioSession : IAsyncDisposable
{
    private const long NoLatency = long.MinValue;
    private static readonly TimeSpan PlaybackBufferDuration = TimeSpan.FromMilliseconds(500);

    /// <summary>엔진 큐 용량. 상태줄의 "큐 n/용량" 표기와 같은 값을 쓴다.</summary>
    public const int EngineQueueCapacity = 300;
    /// <summary>공급자 정지 제한 시간. Soniox finished 드레인(약 3초)과 Whisper 큐 처리를 감안한 값(H1).</summary>
    private static readonly TimeSpan EngineStopTimeout = TimeSpan.FromSeconds(8);
    /// <summary>펌프 종료 제한 시간(L1). 넘기면 펌프를 놓아 두고 공급자 정지로 넘어간다.</summary>
    private static readonly TimeSpan PumpDisposeTimeout = TimeSpan.FromSeconds(3);

    private readonly DeviceCatalog _devices;
    private readonly EngineCatalog _engines;
    private readonly SynchronizationContext _ui;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _statsGate = new();   // GetStatus와 StopEngine의 누계 이동만 보호한다. 캡처 콜백은 쓰지 않는다.

    // ---- 요청 상태(게이트 안에서만 쓴다, 상태 스냅샷은 어느 스레드든 읽는다)
    private volatile bool _running;
    private volatile OutputMode _mode = OutputMode.CaptionOnly;   // R1: 하울링 방지 기본값
    private volatile AudioPaths _active = AudioPaths.None;
    private volatile bool _disposed;
    private string? _engineId;
    private string? _captureId;
    private string? _renderId;
    private bool _engineBlocked;       // N7 이후 자동 재시도 금지
    private bool _quietReconcile;      // 장치 변경 재조정 중에는 시작 실패 문구를 내지 않는다
    private bool _staleDependents;     // 캡처 형식이 바뀌어 재생/엔진을 다시 열어야 함
    private int _stopRequested;        // 게이트를 기다리거나 실행 중인 StopAsync 호출 수(B3). 0보다 크면 엔진을 시작하지 않는다(M1)
    private TimeSpan? _lastCaptureRecoveryAttempt;   // B8: 캡처 장애 뒤 재조정을 마지막으로 시도한 시각(_clock 기준)

    // ---- 캡처
    private WasapiRecorder? _recorder;
    private MMDevice? _captureDevice;
    private CaptureDataAvailableHandler? _dataHandler;
    private EventHandler<StoppedEventArgs>? _recordingStoppedHandler;
    private TaskCompletionSource? _firstData;
    private WaveFormat? _captureFormat;
    private int _captureGen;
    private volatile string? _activeCaptureId;
    private volatile string? _captureName;
    private float _peak;
    private long _seq;

    // ---- 재생
    private WasapiPlayer? _player;
    private MMDevice? _renderDevice;
    private FadeInOutSampleProvider? _fade;
    private BufferedWaveProvider? _playbackBuffer;
    private EventHandler<StoppedEventArgs>? _playbackStoppedHandler;
    private WaveFormat? _playbackFormat;
    private int _playbackGen;
    private volatile string? _activeRenderId;
    private volatile string? _renderName;
    private long _playbackOverflows;

    // ---- 엔진
    private ISpeechProvider? _provider;
    private EnginePump? _pump;
    private BoundedAudioQueue? _queue;          // 상태 스냅샷용(캡처 콜백은 보지 않는다)
    private BoundedAudioQueue? _engineQueue;    // 캡처 콜백이 쓰는 참조. StopEngine이 가장 먼저 null로 만든다.
    private EventHandler<CaptionUpdate>? _updateHandler;
    private EventHandler<EngineStatusChangedEventArgs>? _statusHandler;
    private EventHandler<Exception>? _pumpFaultHandler;
    private WaveFormat? _pumpFormat;
    private CancellationTokenSource? _engineStartCts;
    private volatile string? _engineName;
    private int _engineGen;
    private long _droppedTotal;
    private long _sentTotal;
    private long _lastFinalLatencyTicks = NoLatency;
    private string? _lastEngineMessage;     // 마지막 EngineStatus 알림의 고정 메시지(R9). 사용자 문구 선택에만 쓰고 화면에는 내지 않는다.
    private volatile bool _reconnecting;    // 재연결 중 안내를 냈는지(복구 안내용)
    private CompareMetricsSnapshot? _lastCompareMetrics;   // 비교 공급자를 놓은 뒤에도 마지막 지표를 보여 주기 위한 보관본(H3). 다음 엔진 시작 때 비운다.

    public AudioSession(DeviceCatalog devices, EngineCatalog engines)
    {
        _devices = devices;
        _engines = engines;
        _ui = SynchronizationContext.Current
              ?? throw new InvalidOperationException("AudioSession은 SynchronizationContext가 있는 UI 스레드에서 만들어야 합니다.");
    }

    /// <summary>항상 UI 스레드. 현재 엔진 세대의 것만(R13).</summary>
    public event EventHandler<CaptionUpdate>? CaptionUpdated;
    /// <summary>항상 UI 스레드. 엔진 경로가 정리된 직후(R10).</summary>
    public event EventHandler? EngineStopped;
    /// <summary>항상 UI 스레드. AudioNotices의 고정 문구만(R9).</summary>
    public event EventHandler<string>? Notice;

    public bool IsRunning => _running;
    /// <summary>B2: 공급자가 살아 있는 동안(시작 중·실행 중·정지 드레인 중) true. 이 동안 엔진 선택을 잠그는 데 쓴다.</summary>
    public bool IsEngineBusy => Volatile.Read(ref _provider) is not null || _active.HasFlag(AudioPaths.Engine);
    public OutputMode Mode => _mode;
    public AudioPaths ActivePaths => _active;
    /// <summary>R14: 실제로 열린 장치 ID. 닫히면 null.</summary>
    public string? ActiveCaptureDeviceId => _activeCaptureId;
    public string? ActiveRenderDeviceId => _activeRenderId;

    /// <summary>임의 스레드에서 호출 가능한 스냅샷. Volatile/Interlocked 읽기만 한다.</summary>
    public AudioSessionStatus GetStatus()
    {
        long dropped, sent;
        int queueLength;
        lock (_statsGate)
        {
            dropped = _droppedTotal + (_queue?.DroppedCount ?? 0);
            sent = _sentTotal + (_pump?.SentBytes ?? 0);
            queueLength = _queue?.Count ?? 0;
        }

        var latencyTicks = Interlocked.Read(ref _lastFinalLatencyTicks);
        return new AudioSessionStatus(
            _running, _mode, _active, Volatile.Read(ref _peak),
            _captureName, _renderName, _engineName, Volatile.Read(ref _provider)?.Status ?? EngineStatus.Stopped,
            sent, dropped, Interlocked.Read(ref _playbackOverflows),
            latencyTicks == NoLatency ? null : TimeSpan.FromTicks(latencyTicks),
            _engineName is null ? null : _engineId)
        {
            EngineQueueLength = queueLength,
        };
    }

    /// <summary>
    /// 비교 모드 공급자가 활성이면 그 지표, 중지 뒤에는 마지막으로 보관한 지표(H3)를 돌려준다(FR-013).
    /// 비교 공급자를 쓴 적이 없거나 다음 시작으로 비워졌으면 null. 임의 스레드에서 호출 가능.
    /// </summary>
    public CompareMetricsSnapshot? GetCompareMetrics() =>
        (Volatile.Read(ref _provider) as CompareSpeechProvider)?.GetMetrics() ?? Volatile.Read(ref _lastCompareMetrics);

    public async Task StartAsync(OutputMode mode, string engineId, string? captureDeviceId, string? renderDeviceId)
    {
        await _gate.WaitAsync();
        try
        {
            ThrowIfDisposed();
            if (_running) throw new InvalidOperationException("이미 실행 중입니다.");

            _mode = mode;
            _engineId = engineId;
            _captureId = captureDeviceId;
            _renderId = renderDeviceId;
            _engineBlocked = false;
            _lastCaptureRecoveryAttempt = null;
            _running = true;

            await ReconcileAsync(quiet: false);

            // 캡처가 열리지 않으면 실행 상태가 아니다(N1/N10이 이미 표시됨).
            if (!_active.HasFlag(AudioPaths.Capture)) _running = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>진행 중인 엔진 시작을 먼저 취소한다(R11).</summary>
    public async Task StopAsync()
    {
        // 순서 중요(M1): 카운터를 먼저 올린 뒤 취소한다. 엔진 시작은 취소 대상을 공개한 뒤 카운터를 확인하므로
        // 둘 중 하나는 반드시 요청을 본다. 취소 대상이 아직 없을 때 온 요청(캡처 첫 데이터 대기 중 등)은 카운터가 받는다.
        Interlocked.Increment(ref _stopRequested);
        var acquired = false;
        try
        {
            CancelEngineStart();
            await _gate.WaitAsync();
            acquired = true;
            _running = false;
            _engineBlocked = false;
            await ReconcileAsync(quiet: true);
        }
        finally
        {
            // 게이트를 놓기 전에 줄인다: 뒤에 기다리던 시작 요청이 이 중지의 흔적을 보고 막히면 안 된다.
            Interlocked.Decrement(ref _stopRequested);
            if (acquired) _gate.Release();
        }
    }

    public async Task SetModeAsync(OutputMode mode)
    {
        await _gate.WaitAsync();
        try
        {
            ThrowIfDisposed();
            if (mode != _mode) _engineBlocked = false;   // 사용자가 모드를 바꾸면 다시 시도할 수 있다
            _mode = mode;
            if (_running) await ReconcileAsync(quiet: false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>언어 설정이 바뀌었을 때: 엔진만 정지하고 새 설정으로 다시 시작한다. 캡처·재생은 건드리지 않는다.</summary>
    public async Task RestartEngineAsync()
    {
        await _gate.WaitAsync();
        try
        {
            ThrowIfDisposed();
            if (!_running) return;

            _engineBlocked = false;
            if (_active.HasFlag(AudioPaths.Engine)) await StopEngineAsync();
            await ReconcileAsync(quiet: false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetDevicesAsync(string? captureDeviceId, string? renderDeviceId)
    {
        await _gate.WaitAsync();
        try
        {
            ThrowIfDisposed();
            var captureChanged = captureDeviceId != _captureId;
            var renderChanged = renderDeviceId != _renderId;
            _captureId = captureDeviceId;
            _renderId = renderDeviceId;
            if (!_running) return;

            if (captureChanged)
            {
                // 형식이 달라질 수 있으므로 전 경로를 닫고 새로 연다. 자막 행은 CaptionStore가 유지한다.
                _engineBlocked = false;
                await RunPlanAsync(OutputModeRules.Plan(_active, AudioPaths.None));
            }
            else if (renderChanged && _active.HasFlag(AudioPaths.Playback))
            {
                await StopPlaybackAsync(fade: true);   // FR-002: StopPlayback → StartPlayback
            }

            await ReconcileAsync(quiet: false);
            // 캡처를 바꿨는데 다시 열지 못했을 때만 중지 상태로 돌린다. 같은 장치로의 재조정(M2)은 실행 상태를 건드리지 않는다.
            if (captureChanged && !_active.HasFlag(AudioPaths.Capture)) _running = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>시스템 기본 장치가 바뀌었을 때(M2). 판단은 DeviceChangeRules가 하고 여기서는 재조정만 실행한다.</summary>
    public async Task HandleDefaultDeviceChangedAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            if (DeviceChangeRules.DecideAfterDefaultChanged(_running, _active, DesiredPaths()) != DeviceChangeAction.Reconcile) return;

            var before = _active;
            await ReconcileAsync(quiet: true);
            if ((_active & ~before) != AudioPaths.None) Notify(AudioNotices.DeviceRecovered);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>R2 seam: 판단은 DeviceChangeRules.Decide가 하고 여기서는 결과만 실행한다.</summary>
    public async Task HandleDeviceChangeAsync(DeviceChange change)
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            var action = DeviceChangeRules.Decide(change, _running, _active, DesiredPaths(), _activeCaptureId, _activeRenderId);
            switch (action)
            {
                case DeviceChangeAction.DropCapture:
                    await StopCaptureAsync();
                    Notify(await TryReopenCaptureAfterLossAsync() ? AudioNotices.DeviceRecovered : AudioNotices.CaptureLost);
                    break;
                case DeviceChangeAction.DropPlayback:
                    await StopPlaybackAsync(fade: false);
                    Notify(AudioNotices.RenderLost);
                    break;
                case DeviceChangeAction.Reconcile:
                    var before = _active;
                    await ReconcileAsync(quiet: true);
                    if ((_active & ~before) != AudioPaths.None) Notify(AudioNotices.DeviceRecovered);
                    break;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// B8: 캡처가 방금 닫혔을 때 게이트 안에서 호출한다. 기본 장치를 쓰던 경우 현재 기본 장치로 1회 다시 연다
    /// (기본 장치 변경 알림이 분리 알림보다 먼저 와서 그 시점엔 복구할 것이 없었던 순서를 구제한다). 다시 열렸으면 true.
    /// </summary>
    private async Task<bool> TryReopenCaptureAfterLossAsync()
    {
        var now = _clock.Elapsed;
        TimeSpan? since = _lastCaptureRecoveryAttempt is { } last ? now - last : null;
        if (!DeviceChangeRules.ShouldReconcileAfterCaptureLoss(_running, _captureId, since)) return false;

        _lastCaptureRecoveryAttempt = now;
        await ReconcileAsync(quiet: true);
        return _active.HasFlag(AudioPaths.Capture);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _disposed = true;
    }

    // =====================================================================
    // 조정(Plan 실행)
    // =====================================================================

    private AudioPaths DesiredPaths()
    {
        var desired = OutputModeRules.Desired(_running, _mode);
        if (_engineBlocked) desired &= ~AudioPaths.Engine;
        return desired;
    }

    private async Task ReconcileAsync(bool quiet)
    {
        _quietReconcile = quiet;
        try
        {
            // 캡처 형식이 바뀌어 재생/엔진이 무효가 되면 한 번만 더 돈다(자동 재시도 루프가 아니다).
            for (var pass = 0; pass < 2; pass++)
            {
                _staleDependents = false;
                await RunPlanAsync(OutputModeRules.Plan(_active, DesiredPaths()));
                if (!_staleDependents) break;
            }
        }
        finally
        {
            _quietReconcile = false;
        }
    }

    private async Task RunPlanAsync(IReadOnlyList<PathAction> plan)
    {
        foreach (var action in plan)
        {
            switch (action)
            {
                case PathAction.StartCapture:
                    // 중복 캡처 불변식: 모드 전환은 캡처를 건드리지 않는다. 위반은 버그이므로 삼키지 않는다.
                    if (_recorder is not null) throw new InvalidOperationException("캡처가 이미 열려 있습니다.");
                    await StartCaptureAsync();
                    break;
                case PathAction.StartPlayback:
                    if (!_active.HasFlag(AudioPaths.Capture)) break;   // 캡처 실패 시 이미 문구가 표시됨
                    await StartPlaybackAsync();
                    break;
                case PathAction.StopPlayback:
                    await StopPlaybackAsync(fade: true);
                    break;
                case PathAction.StopEngine:
                    await StopEngineAsync();
                    break;
                case PathAction.StartEngine:
                    if (!_active.HasFlag(AudioPaths.Capture)) break;
                    await StartEngineAsync();
                    break;
                case PathAction.StopCapture:
                    await StopCaptureAsync();
                    break;
            }
        }
    }

    // =====================================================================
    // 캡처
    // =====================================================================

    private async Task StartCaptureAsync()
    {
        if (FakeCaptureForTest is { } fake)   // 테스트 이음매(제품은 설정하지 않는다): 실제 장치를 열지 않고 열린 것처럼 만든다
        {
            Volatile.Write(ref _captureFormat, fake.Format);
            _activeCaptureId = fake.DeviceId;
            _captureName = "테스트 캡처";
            _active |= AudioPaths.Capture;
            return;
        }

        // 장치는 _captureDevice에 보관하고 StopCapture에서 해제한다.
        var device = _devices.TryGet(_captureId, DataFlow.Capture);
        if (device is null)
        {
            NotifyFailure(AudioNotices.CaptureOpenFailed);
            return;
        }

        var gen = Interlocked.Increment(ref _captureGen);
        var firstData = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timedOut = false;
        try
        {
            // WithFormat은 쓰지 않는다(R12): 장치 믹스 형식을 그대로 받는다.
            var recorder = new WasapiRecorderBuilder().WithDevice(device).WithSharedMode().WithEventSync().Build();
            CaptureDataAvailableHandler onData = (buffer, flags, devicePosition, qpcPosition) =>
            {
                if (gen != Volatile.Read(ref _captureGen)) return;
                OnCaptureData(buffer, flags, devicePosition, qpcPosition);
            };
            EventHandler<StoppedEventArgs> onStopped = (_, e) =>
            {
                if (e.Exception is not null) PostBackground(() => OnCaptureFaultedAsync(gen, recorder));
            };

            _captureDevice = device;
            _recorder = recorder;
            _dataHandler = onData;
            _recordingStoppedHandler = onStopped;
            Volatile.Write(ref _firstData, firstData);
            recorder.DataAvailable += onData;
            recorder.RecordingStopped += onStopped;
            recorder.StartRecording();

            try
            {
                await firstData.Task.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (TimeoutException)
            {
                timedOut = true;
                throw;
            }

            Volatile.Write(ref _captureFormat, recorder.WaveFormat.AsStandardWaveFormat());
            _activeCaptureId = recorder.DeviceId;
            _captureName = recorder.DeviceFriendlyName;
            _active |= AudioPaths.Capture;
        }
        catch (Exception)
        {
            // 예외 원문은 표시·기록하지 않는다(R9).
            if (_recorder is null) device.Dispose();   // Build 실패: 아직 필드에 넘기기 전
            await StopCaptureAsync();
            NotifyFailure(timedOut ? AudioNotices.CaptureSilentTimeout : AudioNotices.CaptureOpenFailed);
            return;
        }

        // 같은 장치가 다시 열렸는데 형식이 달라졌다면 기존 재생/엔진은 새 형식과 맞지 않는다.
        var format = Volatile.Read(ref _captureFormat)!;
        if (_active.HasFlag(AudioPaths.Playback) && !SameFormat(_playbackFormat, format))
        {
            await StopPlaybackAsync(fade: false);
            _staleDependents = true;
        }

        if (_active.HasFlag(AudioPaths.Engine) && !SameFormat(_pumpFormat, format))
        {
            await StopEngineAsync();
            _staleDependents = true;
        }
    }

    /// <summary>캡처 스레드에서 실행된다. 복사·피크·비차단 쓰기만 한다(PRD 07, R27).</summary>
    private void OnCaptureData(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        Volatile.Read(ref _firstData)?.TrySetResult();

        var fmt = Volatile.Read(ref _captureFormat);
        if (fmt is null) return;   // 형식 확정 전

        if ((flags & AudioClientBufferFlags.Silent) != 0) buffer = new byte[buffer.Length];

        Volatile.Write(ref _peak, EngineFormatConverter.Peak(buffer, fmt));

        var pb = Volatile.Read(ref _playbackBuffer);
        if (pb is not null)
        {
            if (pb.BufferedBytes + buffer.Length > pb.BufferLength) Interlocked.Increment(ref _playbackOverflows);
            pb.AddSamples(buffer);
        }

        var q = Volatile.Read(ref _engineQueue);
        if (q is not null)
        {
            // A3: CapturedAt은 청크 "시작" 시각이다. 콜백 시각은 청크 끝이므로 길이를 뺀다(순수 계산, 대기·잠금 없음).
            q.TryWrite(new AudioChunk(Interlocked.Increment(ref _seq), EngineFormatConverter.ChunkStart(_clock.Elapsed, buffer.Length, fmt), buffer.ToArray()));
        }
    }

    private async Task StopCaptureAsync()
    {
        Interlocked.Increment(ref _captureGen);   // 이전 인스턴스의 늦은 콜백을 무시한다(R13)

        var recorder = _recorder;
        var device = _captureDevice;
        _recorder = null;
        _captureDevice = null;

        if (recorder is not null)
        {
            if (_dataHandler is { } onData) recorder.DataAvailable -= onData;
            if (_recordingStoppedHandler is { } onStopped) recorder.RecordingStopped -= onStopped;
            try { recorder.StopRecording(); } catch (Exception) { /* 분리된 장치는 정지 중에도 실패한다. 정리는 계속한다. */ }
            try { await recorder.DisposeAsync(); } catch (Exception) { /* 위와 같다 */ }
        }

        try { device?.Dispose(); } catch (Exception) { /* 위와 같다 */ }

        _dataHandler = null;
        _recordingStoppedHandler = null;
        Volatile.Write(ref _firstData, null);
        Volatile.Write(ref _captureFormat, null);
        Volatile.Write(ref _peak, 0f);
        _activeCaptureId = null;
        _captureName = null;
        _active &= ~AudioPaths.Capture;
    }

    // =====================================================================
    // 재생
    // =====================================================================

    private async Task StartPlaybackAsync()
    {
        var device = _devices.TryGet(_renderId, DataFlow.Render);
        if (device is null)
        {
            NotifyFailure(AudioNotices.RenderOpenFailed);
            return;
        }

        var format = Volatile.Read(ref _captureFormat)!;
        var gen = Interlocked.Increment(ref _playbackGen);
        try
        {
            var buffer = new BufferedWaveProvider(format, PlaybackBufferDuration)
            {
                DiscardOnBufferOverflow = true,
                ReadFully = true,
            };
            var fade = new FadeInOutSampleProvider(buffer.ToSampleProvider(), initiallySilent: true);
            var player = new WasapiPlayerBuilder().WithDevice(device).WithSharedMode().WithLatency(100).Build();
            EventHandler<StoppedEventArgs> onStopped = (_, e) =>
            {
                if (e.Exception is not null) PostBackground(() => OnPlaybackFaultedAsync(gen, player));
            };

            _renderDevice = device;
            _player = player;
            _fade = fade;
            _playbackFormat = format;
            _playbackStoppedHandler = onStopped;
            player.PlaybackStopped += onStopped;
            player.Init(fade.ToWaveProvider());
            player.Play();
            Volatile.Write(ref _playbackBuffer, buffer);   // 재생이 시작된 뒤에야 캡처 콜백이 쓴다
            fade.BeginFadeIn(150);

            _activeRenderId = player.DeviceId;
            _renderName = player.DeviceFriendlyName;
            _active |= AudioPaths.Playback;
        }
        catch (Exception)
        {
            if (_player is null) device.Dispose();
            await StopPlaybackAsync(fade: false);
            NotifyFailure(AudioNotices.RenderOpenFailed);
        }
    }

    /// <summary>R22: PlaybackStopped 해제 → 페이드아웃 → 버퍼 공개 해제 → DisposeAsync. Stop()은 호출하지 않는다.</summary>
    private async Task StopPlaybackAsync(bool fade)
    {
        Interlocked.Increment(ref _playbackGen);

        var player = _player;
        var fadeProvider = _fade;
        var device = _renderDevice;
        _player = null;
        _fade = null;
        _renderDevice = null;

        if (player is not null)
        {
            if (_playbackStoppedHandler is { } onStopped) player.PlaybackStopped -= onStopped;

            if (fade && fadeProvider is not null)
            {
                fadeProvider.BeginFadeOut(150);
                await Task.Delay(170);
            }

            Volatile.Write(ref _playbackBuffer, null);
            try { await player.DisposeAsync(); } catch (Exception) { /* 분리된 장치 정리 실패는 무시한다 */ }
        }

        Volatile.Write(ref _playbackBuffer, null);
        try { device?.Dispose(); } catch (Exception) { /* 위와 같다 */ }

        _playbackStoppedHandler = null;
        _playbackFormat = null;
        _activeRenderId = null;
        _renderName = null;
        _active &= ~AudioPaths.Playback;
    }

    // =====================================================================
    // 엔진
    // =====================================================================

    private async Task StartEngineAsync()
    {
        // M1: 이미 중지가 요청됐으면 공급자를 만들지 않는다(외부 연결 방지). 사용자가 한 요청이므로 안내 문구는 없다.
        if (Volatile.Read(ref _stopRequested) != 0) return;

        var gen = Interlocked.Increment(ref _engineGen);
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Interlocked.Exchange(ref _engineStartCts, cts);   // 전체 펜스: StopAsync의 (플래그 쓰기 → 취소 대상 읽기)와 짝을 이룬다
        ISpeechProvider? provider = null;
        try
        {
            if (Volatile.Read(ref _stopRequested) != 0) return;

            Volatile.Write(ref _lastCompareMetrics, null);   // H3: 새 시작이면 이전 실행의 보관 지표를 비운다
            provider = _engines.Create(_engineId ?? throw new InvalidOperationException("엔진이 지정되지 않았습니다."));
            var current = provider;

            EventHandler<CaptionUpdate> onUpdate = (_, update) => OnEngineCaption(gen, current, update);
            // 속성 패턴으로 고정 메시지만 읽는다(예외 원문을 다루지 않는다, R9).
            EventHandler<EngineStatusChangedEventArgs> onStatus = (_, e) =>
                OnEngineStatus(gen, current, e.Status, e is { Message: var message } ? message : null);
            current.CaptionUpdated += onUpdate;
            current.StatusChanged += onStatus;
            _updateHandler = onUpdate;
            _statusHandler = onStatus;
            Volatile.Write(ref _provider, current);
            _engineName = current.Name;
            Interlocked.Exchange(ref _lastFinalLatencyTicks, NoLatency);
            Volatile.Write(ref _lastEngineMessage, null);
            _reconnecting = false;

            // 공급자 생성 중에 온 중지 요청은 연결(StartAsync) 전에 막는다(M1).
            cts.Token.ThrowIfCancellationRequested();

            // 공급자가 취소를 무시해도 15초/사용자 중지에서 반드시 빠져나온다(R11).
            var startTask = current.StartAsync(cts.Token);
            _ = startTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            await startTask.WaitAsync(cts.Token);

            var format = Volatile.Read(ref _captureFormat)!;
            var queue = new BoundedAudioQueue(EngineQueueCapacity);
            var pump = new EnginePump(queue, current, format);
            EventHandler<Exception> onPumpFault = (_, _) => PostBackground(() => OnEngineFaultedAsync(gen, current));
            pump.Faulted += onPumpFault;
            _pumpFaultHandler = onPumpFault;
            _pumpFormat = format;
            pump.Start();
            lock (_statsGate)
            {
                _pump = pump;
                _queue = queue;
            }

            Volatile.Write(ref _engineQueue, queue);   // 펌프가 돈 뒤에 캡처 콜백에 공개한다
            _active |= AudioPaths.Engine;
        }
        catch (OperationCanceledException)
        {
            await AbortEngineStartAsync(provider);
            // L2: 시작 실패는 자동 재시도하지 않는다(장치 활성화 알림마다 같은 엔진·키로 재연결하지 않도록).
            // 사용자의 중지/시작·모드·캡처 장치 변경이 막힘을 푼다. 막힘이 조용하지 않도록 안내는 재조정 중에도 낸다.
            _engineBlocked = true;
            // B1: 사용자가 [통역 중지]를 눌러 취소된 것이면 안내하지 않는다(사용자가 한 요청이다). 시간 초과 취소만 안내한다.
            if (Volatile.Read(ref _stopRequested) == 0) Notify(AudioNotices.EngineStartCancelled);
        }
        catch (Exception)
        {
            await AbortEngineStartAsync(provider);
            _engineBlocked = true;
            Notify(FaultNotice());
        }
        finally
        {
            Volatile.Write(ref _engineStartCts, null);
            cts.Dispose();
        }
    }

    /// <summary>시작 도중 실패한 공급자를 버린다. 엔진 경로는 활성이 아니므로 EngineStopped는 내지 않는다.</summary>
    private async Task AbortEngineStartAsync(ISpeechProvider? provider)
    {
        Interlocked.Increment(ref _engineGen);
        Volatile.Write(ref _engineQueue, null);

        EnginePump? pump;
        lock (_statsGate)
        {
            pump = _pump;
            _pump = null;
            _queue = null;
        }

        if (pump is not null) await DisposePumpAsync(pump);

        // 시작 실패이므로 마지막 자막을 기다릴 이유가 없다: 구독을 먼저 끊고 정지한다.
        DetachProvider(provider);
        await StopProviderAsync(provider, TimeSpan.FromSeconds(5));
        await DisposeProviderAsync(provider);
        _pumpFaultHandler = null;
        _pumpFormat = null;
        _active &= ~AudioPaths.Engine;
    }

    /// <summary>
    /// H1/R23: 큐 공개 해제 → 펌프 종료 → 누계 이동 → 공급자 정지(구독·세대 유지, 제한 시간 안) → 세대 증가·구독 해제 → 공급자 해제 → EngineStopped.
    /// 정지 중 공급자가 내는 마지막 확정 자막·번역(Soniox finished 드레인, Whisper Flush)은 아직 현재 세대이므로 UI에 전달된다.
    /// </summary>
    private async Task StopEngineAsync()
    {
        Volatile.Write(ref _engineQueue, null);   // 캡처 콜백이 더는 큐에 쓰지 않는다

        var pump = _pump;
        var queue = _queue;
        var provider = Volatile.Read(ref _provider);

        if (pump is not null) await DisposePumpAsync(pump);

        // 펌프가 멈춘 뒤에 옮겨야 누락·전송량이 줄거나 두 번 세어지지 않는다. GetStatus와 같은 잠금으로 한 번에 옮긴다.
        lock (_statsGate)
        {
            if (queue is not null) _droppedTotal += queue.DroppedCount;
            if (pump is not null) _sentTotal += pump.SentBytes;
            _pump = null;
            _queue = null;
        }

        if (provider is not null)
        {
            await StopProviderAsync(provider, EngineStopTimeout);
            SnapshotCompareMetrics(provider);   // H3: 해제 전에 마지막 지표를 보관한다
        }

        // 드레인 자막은 모두 UI 큐에 먼저 올라갔다. 이제 세대를 올려 이후의 늦은 이벤트를 막는다(R13).
        Interlocked.Increment(ref _engineGen);
        DetachProvider(provider);
        await DisposeProviderAsync(provider);
        _pumpFaultHandler = null;
        _pumpFormat = null;
        _active &= ~AudioPaths.Engine;

        Raise(() => EngineStopped?.Invoke(this, EventArgs.Empty));   // R10
    }

    /// <summary>L1: 제한 시간 안에 끝나지 않으면 기다리지 않는다.</summary>
    private async Task DisposePumpAsync(EnginePump pump)
    {
        if (_pumpFaultHandler is { } onFault) pump.Faulted -= onFault;
        try { await pump.DisposeAsync().AsTask().WaitAsync(PumpDisposeTimeout); } catch (Exception) { /* 정리 실패·시간 초과는 무시한다 */ }
    }

    private void SnapshotCompareMetrics(ISpeechProvider provider)
    {
        if (provider is not CompareSpeechProvider compare) return;

        try { Volatile.Write(ref _lastCompareMetrics, compare.GetMetrics()); } catch (Exception) { /* 지표가 없어도 정리는 계속한다 */ }
    }

    /// <summary>구독을 끊고 현재 공급자 참조를 비운다. 이후 이 공급자의 이벤트는 세대·참조 확인에서 버려진다.</summary>
    private void DetachProvider(ISpeechProvider? provider)
    {
        if (provider is null) return;

        if (_updateHandler is { } onUpdate) provider.CaptionUpdated -= onUpdate;
        if (_statusHandler is { } onStatus) provider.StatusChanged -= onStatus;
        _updateHandler = null;
        _statusHandler = null;
        Volatile.Write(ref _provider, null);
        _engineName = null;
    }

    private static async Task StopProviderAsync(ISpeechProvider? provider, TimeSpan timeout)
    {
        if (provider is null) return;

        using var stopCts = new CancellationTokenSource(timeout);
        try { await provider.StopAsync(stopCts.Token).WaitAsync(stopCts.Token); } catch (Exception) { /* 제한 시간 안에 못 멈춰도 Dispose로 넘어간다 */ }
    }

    /// <summary>B4: 공급자 해제에도 제한 시간을 둔다. 넘기면 해제를 놓아 두고 진행한다(정지·종료가 멈추지 않게).</summary>
    internal TimeSpan ProviderDisposeTimeout { get; set; } = TimeSpan.FromSeconds(3);

    private async Task DisposeProviderAsync(ISpeechProvider? provider)
    {
        if (provider is null) return;

        try
        {
            var dispose = provider.DisposeAsync().AsTask();
            _ = dispose.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);   // 놓아 둔 해제의 늦은 예외를 관찰한다
            await dispose.WaitAsync(ProviderDisposeTimeout);
        }
        catch (Exception)
        {
            // 정리 실패·시간 초과는 무시한다
        }
    }

    private void CancelEngineStart()
    {
        try
        {
            Volatile.Read(ref _engineStartCts)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 시작이 방금 끝났다. 취소할 것이 없다.
        }
    }

    /// <summary>임의 스레드. 장애는 게이트 안에서 정리하고, 재연결·복구는 안내 문구만 UI로 넘긴다(FR-023).</summary>
    private void OnEngineStatus(int gen, ISpeechProvider provider, EngineStatus status, string? message)
    {
        // L3: 구세대·구공급자의 늦은 알림이 현재 엔진의 메시지·재연결 상태를 덮어쓰지 않게 세대 확인이 먼저다.
        if (!IsCurrentEngine(gen, provider)) return;

        Volatile.Write(ref _lastEngineMessage, message);

        if (status == EngineStatus.Faulted)
        {
            PostBackground(() => OnEngineFaultedAsync(gen, provider));
            return;
        }

        string? text = null;
        if (status == EngineStatus.Reconnecting)
        {
            _reconnecting = true;
            text = EngineNoticeMapper.ForStatus(status, message);
        }
        else if (status == EngineStatus.Running)
        {
            text = EngineNoticeMapper.ForStatus(status, message);   // 비교 모드 부분 장애 등 Running 중의 전용 안내(M5)
            if (_reconnecting)
            {
                _reconnecting = false;
                text ??= EngineNoticeMapper.Reconnected;
            }
        }

        if (text is null) return;
        _ui.Post(_ =>
        {
            if (IsCurrentEngine(gen, provider)) Notice?.Invoke(this, text);
        }, null);
    }

    private string FaultNotice() =>
        EngineNoticeMapper.ForStatus(EngineStatus.Faulted, Volatile.Read(ref _lastEngineMessage)) ?? AudioNotices.EngineFaulted;

    /// <summary>엔진 이벤트 스레드(임의)에서 실행된다. 도착 시각만 기록하고 UI로 넘긴다(R5, R13).</summary>
    private void OnEngineCaption(int gen, ISpeechProvider provider, CaptionUpdate update)
    {
        var arrivedAt = _clock.Elapsed;
        if (update.FinalLatency(arrivedAt) is { } latency)
            Interlocked.Exchange(ref _lastFinalLatencyTicks, latency.Ticks);

        _ui.Post(_ =>
        {
            if (gen == Volatile.Read(ref _engineGen) && ReferenceEquals(provider, Volatile.Read(ref _provider)))
                CaptionUpdated?.Invoke(this, update);
        }, null);
    }

    // =====================================================================
    // 백그라운드 장애(UI로 넘긴 뒤 세대 확인 → 게이트 안에서 해당 경로만 정리)
    // =====================================================================

    private async Task OnCaptureFaultedAsync(int gen, WasapiRecorder recorder)
    {
        if (!IsCurrentCapture(gen, recorder)) return;
        await _gate.WaitAsync();
        try
        {
            if (_disposed || !IsCurrentCapture(gen, recorder)) return;
            await StopCaptureAsync();
            Notify(await TryReopenCaptureAfterLossAsync() ? AudioNotices.DeviceRecovered : AudioNotices.CaptureLost);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task OnPlaybackFaultedAsync(int gen, WasapiPlayer player)
    {
        if (!IsCurrentPlayback(gen, player)) return;
        await _gate.WaitAsync();
        try
        {
            if (_disposed || !IsCurrentPlayback(gen, player)) return;
            await StopPlaybackAsync(fade: false);
            Notify(AudioNotices.RenderLost);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task OnEngineFaultedAsync(int gen, ISpeechProvider provider)
    {
        if (!IsCurrentEngine(gen, provider)) return;
        await _gate.WaitAsync();
        try
        {
            if (_disposed || !IsCurrentEngine(gen, provider)) return;
            _engineBlocked = true;   // 자동 재시도 금지. 사용자가 중지 후 다시 시작한다.
            await StopEngineAsync();
            Notify(FaultNotice());
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool IsCurrentCapture(int gen, WasapiRecorder recorder) =>
        gen == Volatile.Read(ref _captureGen) && ReferenceEquals(recorder, _recorder);

    private bool IsCurrentPlayback(int gen, WasapiPlayer player) =>
        gen == Volatile.Read(ref _playbackGen) && ReferenceEquals(player, _player);

    private bool IsCurrentEngine(int gen, ISpeechProvider provider) =>
        gen == Volatile.Read(ref _engineGen) && ReferenceEquals(provider, Volatile.Read(ref _provider));

    // =====================================================================
    // 도우미
    // =====================================================================

    private void PostBackground(Func<Task> work) =>
        _ui.Post(async _ =>
        {
            try
            {
                await work();
            }
            catch (Exception)
            {
                // 표시할 안전한 고정 문구가 없다(R9). 경로 정리 실패가 앱을 죽이지 않게 삼킨다.
            }
        }, null);

    private void Raise(Action action) => _ui.Post(_ => action(), null);

    private void Notify(string text) => Raise(() => Notice?.Invoke(this, text));

    /// <summary>경로 시작 실패 문구. 장치 변경으로 인한 재조정 중에는 이미 표시된 N3/N4를 덮지 않도록 내지 않는다.</summary>
    private void NotifyFailure(string text)
    {
        if (!_quietReconcile) Notify(text);
    }

    private static bool SameFormat(WaveFormat? a, WaveFormat? b) =>
        a is not null && b is not null
        && a.Encoding == b.Encoding && a.SampleRate == b.SampleRate
        && a.Channels == b.Channels && a.BitsPerSample == b.BitsPerSample;

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    // =====================================================================
    // 테스트 이음매(InternalsVisibleTo Tli.App.Tests). 하드웨어 없이 엔진 경로만 구동한다. 제품 코드는 호출하지 않는다.
    // =====================================================================

    /// <summary>설정하면 StartCaptureAsync가 실제 장치 대신 이 형식·ID로 캡처가 열린 것처럼 만든다. 실제 StartAsync/StopAsync 경로를 하드웨어 없이 구동하는 데 쓴다.</summary>
    internal (WaveFormat Format, string DeviceId)? FakeCaptureForTest { get; set; }

    /// <summary>처리 중이거나 게이트를 기다리는 StopAsync 호출 수(B3 검증용).</summary>
    internal int PendingStopRequestsForTest => Volatile.Read(ref _stopRequested);

    /// <summary>
    /// 캡처가 열려 있는 것처럼 형식과 Capture 플래그를 세우고 게이트 안에서 엔진 시작만 실행한다.
    /// beforeEngineStart는 "캡처 첫 데이터 대기 중"처럼 엔진 시작 직전의 구간을 흉내 내는 데 쓴다(게이트를 잡은 채 호출·대기한다).
    /// </summary>
    internal async Task StartEngineOnlyForTestAsync(WaveFormat captureFormat, string engineId, OutputMode mode, Func<Task>? beforeEngineStart = null)
    {
        await _gate.WaitAsync();
        try
        {
            ThrowIfDisposed();
            _mode = mode;
            _engineId = engineId;
            _running = true;
            _engineBlocked = false;
            Volatile.Write(ref _captureFormat, captureFormat);
            _active |= AudioPaths.Capture;
            if (beforeEngineStart is not null) await beforeEngineStart();
            await StartEngineAsync();
        }
        finally
        {
            _gate.Release();
        }
    }
}
