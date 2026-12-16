using Ali.Core.Audio;
using Ali.Core.Captions;
using Ali.Core.Engines;

namespace Ali.Engines.Compare;

/// <summary>
/// 동일 AudioChunk를 두 엔진에 격리된 큐로 팬아웃하는 비교 모드 합성 공급자(ISpeechProvider).
/// 큐를 먼저 만들고 각 엔진이 시작되는 즉시 독립 펌프를 붙인다.
/// </summary>
public sealed class CompareSpeechProvider : ISpeechProvider
{
    public const string MsgPartialFault = "비교 모드: 일부 엔진에 오류가 발생했습니다 — 나머지 엔진은 계속 실행됩니다.";
    public const string MsgBothFaulted = "비교 모드: 두 엔진 모두 실행에 실패했습니다.";

    private enum ChildState { Stopped, Starting, Running, Faulted }

    private readonly ISpeechProvider _primary;
    private readonly ISpeechProvider _secondary;
    private readonly bool _isTranslationCompareSupported;
    private readonly int _perEngineQueueCapacity;

    private readonly EngineCompareTracker _primaryTracker;
    private readonly EngineCompareTracker _secondaryTracker;

    private readonly object _sync = new();
    private EngineStatus _status = EngineStatus.Stopped;
    private BoundedAudioQueue? _primaryQueue;
    private BoundedAudioQueue? _secondaryQueue;
    private CancellationTokenSource? _cts;
    private Task? _primaryRunner;
    private Task? _secondaryRunner;
    private ChildState _primaryState = ChildState.Stopped;
    private ChildState _secondaryState = ChildState.Stopped;
    private TimeSpan? _latestSessionAudioEnd;
    private CompareMetricsSnapshot? _finalMetrics;

    public CompareSpeechProvider(
        ISpeechProvider primary,
        ISpeechProvider secondary,
        bool isTranslationCompareSupported = false,
        int perEngineQueueCapacity = 300)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _secondary = secondary ?? throw new ArgumentNullException(nameof(secondary));
        _isTranslationCompareSupported = isTranslationCompareSupported;
        _perEngineQueueCapacity = Math.Max(1, perEngineQueueCapacity);

        _primaryTracker = new EngineCompareTracker(_primary.Name);
        _secondaryTracker = new EngineCompareTracker(_secondary.Name);

        _primary.CaptionUpdated += OnPrimaryCaptionUpdated;
        _secondary.CaptionUpdated += OnSecondaryCaptionUpdated;
        _primary.StatusChanged += OnPrimaryStatusChanged;
        _secondary.StatusChanged += OnSecondaryStatusChanged;
    }

    public string Name => $"비교 ({_primary.Name} / {_secondary.Name})";
    public string PrimaryName => _primary.Name;
    public string SecondaryName => _secondary.Name;
    public bool IsTranslationCompareSupported => _isTranslationCompareSupported;

    public EngineStatus Status
    {
        get
        {
            lock (_sync)
            {
                return _status;
            }
        }
    }

    public event EventHandler<CaptionUpdate>? CaptionUpdated;
    public event EventHandler<EngineStatusChangedEventArgs>? StatusChanged;

    public CompareMetricsSnapshot GetMetrics()
    {
        lock (_sync)
        {
            if (_finalMetrics is { } saved)
            {
                return saved;
            }
        }

        return BuildLiveMetrics();
    }

    private CompareMetricsSnapshot BuildLiveMetrics()
    {
        long pDropped;
        long sDropped;
        lock (_sync)
        {
            pDropped = _primaryQueue?.DroppedCount ?? 0;
            sDropped = _secondaryQueue?.DroppedCount ?? 0;
        }

        return new CompareMetricsSnapshot(
            _primaryTracker.Snapshot(pDropped),
            _secondaryTracker.Snapshot(sDropped),
            _isTranslationCompareSupported,
            Environment.WorkingSet);
    }

    public async Task StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var cts = new CancellationTokenSource();
        var pQueue = new BoundedAudioQueue(_perEngineQueueCapacity);
        var sQueue = new BoundedAudioQueue(_perEngineQueueCapacity);

        lock (_sync)
        {
            if (_status is EngineStatus.Connecting or EngineStatus.Running or EngineStatus.Reconnecting)
            {
                cts.Dispose();
                throw new InvalidOperationException("비교 모드가 이미 실행 중입니다.");
            }

            _cts = cts;
            _primaryQueue = pQueue;
            _secondaryQueue = sQueue;
            _primaryState = ChildState.Starting;
            _secondaryState = ChildState.Starting;
            _finalMetrics = null;
        }

        SetStatus(EngineStatus.Connecting, null);

        var pStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // 각 엔진 시작을 바로 진입시켜 동기 실패/즉시 성공은 곧바로 반영하고, 느린 접속은 백그라운드에서 이어간다.
        var pRunner = StartAndPumpAsync(_primary, pQueue, _primaryTracker, isPrimary: true, pStarted, cts.Token);
        var sRunner = StartAndPumpAsync(_secondary, sQueue, _secondaryTracker, isPrimary: false, sStarted, cts.Token);

        lock (_sync)
        {
            _primaryRunner = pRunner;
            _secondaryRunner = sRunner;
        }

        // 두 엔진 중 먼저 시작이 끝나는 쪽을 기다린다. 한쪽이 느려도 빠른 쪽은 즉시 오디오를 받는다.
        Task<bool> firstDone;
        try
        {
            firstDone = await Task.WhenAny(pStarted.Task, sStarted.Task).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        bool firstOk = await firstDone.ConfigureAwait(false);
        Task<bool> otherTask = ReferenceEquals(firstDone, pStarted.Task) ? sStarted.Task : pStarted.Task;

        if (!firstOk)
        {
            // 먼저 끝난 쪽이 실패했다면 나머지 한쪽의 결과를 확인한다(둘 다 실패하면 Faulted)
            bool otherOk;
            try
            {
                otherOk = await otherTask.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await StopAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }

            if (!otherOk)
            {
                SetStatus(EngineStatus.Faulted, MsgBothFaulted);
                throw new InvalidOperationException(MsgBothFaulted);
            }

            SetStatus(EngineStatus.Running, MsgPartialFault);
            return;
        }

        string? notice = otherTask.IsCompleted && !otherTask.Result ? MsgPartialFault : null;
        SetStatus(EngineStatus.Running, notice);
    }

    public ValueTask SendAudioAsync(AudioChunk chunk, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(chunk);

        BoundedAudioQueue? pQueue;
        BoundedAudioQueue? sQueue;
        bool pAccept;
        bool sAccept;

        var chunkEnd = chunk.CapturedAt
            + TimeSpan.FromSeconds(chunk.Data.Length / (double)EngineFormatConverter.TargetFormat.AverageBytesPerSecond);

        lock (_sync)
        {
            _latestSessionAudioEnd = chunkEnd;
            pQueue = _primaryQueue;
            sQueue = _secondaryQueue;
            pAccept = _primaryState is ChildState.Starting or ChildState.Running;
            sAccept = _secondaryState is ChildState.Starting or ChildState.Running;
        }

        if (pAccept && pQueue is not null)
        {
            _primaryTracker.RecordChunk();
            pQueue.TryWrite(chunk);
        }

        if (sAccept && sQueue is not null)
        {
            _secondaryTracker.RecordChunk();
            sQueue.TryWrite(chunk);
        }

        return ValueTask.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        CancellationTokenSource? cts;
        BoundedAudioQueue? pQueue;
        BoundedAudioQueue? sQueue;
        Task? pRunner;
        Task? sRunner;
        bool shouldFreezeMetrics;

        lock (_sync)
        {
            cts = _cts;
            pQueue = _primaryQueue;
            sQueue = _secondaryQueue;
            pRunner = _primaryRunner;
            sRunner = _secondaryRunner;
            shouldFreezeMetrics = _finalMetrics is null
                && (cts is not null || pRunner is not null || sRunner is not null || _status != EngineStatus.Stopped);
            _cts = null;
            _primaryRunner = null;
            _secondaryRunner = null;
            _primaryState = ChildState.Stopped;
            _secondaryState = ChildState.Stopped;
        }

        try
        {
            pQueue?.Complete();
            sQueue?.Complete();
            cts?.Cancel();

            var tasks = new List<Task>(2);
            if (pRunner is not null) tasks.Add(pRunner);
            if (sRunner is not null) tasks.Add(sRunner);
            if (tasks.Count > 0)
            {
                await Task.WhenAll(tasks).WaitAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            pQueue?.Complete();
            sQueue?.Complete();
            cts?.Cancel();

            if (pRunner is not null)
            {
                try { await pRunner.ConfigureAwait(false); } catch { }
            }

            if (sRunner is not null)
            {
                try { await sRunner.ConfigureAwait(false); } catch { }
            }

            cts?.Dispose();

            if (shouldFreezeMetrics)
            {
                await Task.WhenAll(
                    SafeStopAsync(_primary, CancellationToken.None),
                    SafeStopAsync(_secondary, CancellationToken.None)).ConfigureAwait(false);

                // 중지·해제 후에도 마지막 지표를 안전하게 조회할 수 있도록 최초 정지 시점의 스냅샷을 1회만 고정한다
                var snapshot = BuildLiveMetrics();
                lock (_sync)
                {
                    _finalMetrics ??= snapshot;
                }
            }

            if (Status != EngineStatus.Faulted)
            {
                SetStatus(EngineStatus.Stopped, null);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);

        _primary.CaptionUpdated -= OnPrimaryCaptionUpdated;
        _secondary.CaptionUpdated -= OnSecondaryCaptionUpdated;
        _primary.StatusChanged -= OnPrimaryStatusChanged;
        _secondary.StatusChanged -= OnSecondaryStatusChanged;

        await _primary.DisposeAsync().ConfigureAwait(false);
        await _secondary.DisposeAsync().ConfigureAwait(false);
    }

    private async Task StartAndPumpAsync(
        ISpeechProvider provider,
        BoundedAudioQueue queue,
        EngineCompareTracker tracker,
        bool isPrimary,
        TaskCompletionSource<bool> startedSignal,
        CancellationToken ct)
    {
        try
        {
            await provider.StartAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetChildState(isPrimary, ChildState.Stopped);
            startedSignal.TrySetResult(false);
            return;
        }
        catch
        {
            if (provider.Status != EngineStatus.Faulted)
            {
                tracker.RecordStatus(EngineStatus.Faulted, MsgPartialFault);
            }

            MarkEngineFaulted(isPrimary);
            startedSignal.TrySetResult(false);
            return;
        }

        SetChildState(isPrimary, ChildState.Running);
        startedSignal.TrySetResult(true);

        await Task.Run(async () =>
        {
            try
            {
                await foreach (var chunk in queue.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    await provider.SendAudioAsync(chunk, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch
            {
                tracker.RecordStatus(EngineStatus.Faulted, MsgPartialFault);
                MarkEngineFaulted(isPrimary);
            }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private void OnPrimaryCaptionUpdated(object? sender, CaptionUpdate update)
        => RelayCaption(_primary.Name, _primaryTracker, update);

    private void OnSecondaryCaptionUpdated(object? sender, CaptionUpdate update)
        => RelayCaption(_secondary.Name, _secondaryTracker, update);

    private void RelayCaption(string engineName, EngineCompareTracker tracker, CaptionUpdate update)
    {
        CaptionUpdate stamped = EnsureEngineName(update, engineName);
        TimeSpan? now;
        lock (_sync)
        {
            now = _latestSessionAudioEnd;
        }

        tracker.RecordCaption(stamped, now);
        try
        {
            CaptionUpdated?.Invoke(this, stamped);
        }
        catch
        {
        }
    }

    private static CaptionUpdate EnsureEngineName(CaptionUpdate update, string engineName)
    {
        bool needsStamp = false;
        for (int i = 0; i < update.Segments.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(update.Segments[i].EngineName))
            {
                needsStamp = true;
                break;
            }
        }

        if (!needsStamp)
        {
            return update;
        }

        var stamped = new CaptionSegment[update.Segments.Count];
        for (int i = 0; i < update.Segments.Count; i++)
        {
            var seg = update.Segments[i];
            stamped[i] = string.IsNullOrWhiteSpace(seg.EngineName)
                ? seg with { EngineName = engineName }
                : seg;
        }

        return update with { Segments = stamped };
    }

    private void OnPrimaryStatusChanged(object? sender, EngineStatusChangedEventArgs e)
    {
        _primaryTracker.RecordStatus(e.Status, e.Message);
        if (e.Status == EngineStatus.Faulted)
        {
            MarkEngineFaulted(isPrimary: true);
        }
    }

    private void OnSecondaryStatusChanged(object? sender, EngineStatusChangedEventArgs e)
    {
        _secondaryTracker.RecordStatus(e.Status, e.Message);
        if (e.Status == EngineStatus.Faulted)
        {
            MarkEngineFaulted(isPrimary: false);
        }
    }

    private void SetChildState(bool isPrimary, ChildState state)
    {
        lock (_sync)
        {
            if (isPrimary)
            {
                _primaryState = state;
            }
            else
            {
                _secondaryState = state;
            }
        }
    }

    private void MarkEngineFaulted(bool isPrimary)
    {
        bool bothFaulted;
        bool emitPartialNotice;
        lock (_sync)
        {
            if (isPrimary)
            {
                _primaryState = ChildState.Faulted;
            }
            else
            {
                _secondaryState = ChildState.Faulted;
            }

            // 두 엔진 모두 Faulted인 경우에만 전체 Faulted(한쪽이 Starting/Running 중이면 부분 장애 유지)
            bothFaulted = _primaryState == ChildState.Faulted && _secondaryState == ChildState.Faulted;
            emitPartialNotice = !bothFaulted && _status == EngineStatus.Running;
        }

        if (bothFaulted)
        {
            SetStatus(EngineStatus.Faulted, MsgBothFaulted);
        }
        else if (emitPartialNotice)
        {
            try
            {
                StatusChanged?.Invoke(this, new EngineStatusChangedEventArgs(EngineStatus.Running, MsgPartialFault));
            }
            catch
            {
            }
        }
    }

    private static async Task SafeStopAsync(ISpeechProvider provider, CancellationToken ct)
    {
        try
        {
            await provider.StopAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }
    }

    private void SetStatus(EngineStatus status, string? message)
    {
        lock (_sync)
        {
            _status = status;
        }

        try
        {
            StatusChanged?.Invoke(this, new EngineStatusChangedEventArgs(status, message));
        }
        catch
        {
        }
    }
}
