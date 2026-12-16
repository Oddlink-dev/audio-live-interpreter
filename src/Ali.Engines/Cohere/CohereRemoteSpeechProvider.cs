using Ali.Core.Audio;
using Ali.Core.Captions;
using Ali.Core.Engines;
using Ali.Core.Settings;
using Ali.Engines.Secrets;

namespace Ali.Engines.Cohere;

/// <summary>Cohere Transcribe 2 Nano 공용 원격 WebSocket 서버 어댑터(ISpeechProvider).</summary>
public sealed class CohereRemoteSpeechProvider : ISpeechProvider
{
    public const string MsgConnecting = "Cohere 원격 서버에 연결 중입니다.";
    public const string MsgInvalidEndpoint = "Cohere 원격 서버 주소가 올바르지 않습니다 — [설정]에서 주소를 확인하세요.";
    public const string MsgMissingToken = "Cohere 원격 서버 토큰이 없습니다 — [설정]에서 입력하세요";
    public const string MsgAuthFailure = "Cohere 원격 서버 토큰 인증에 실패했습니다 — [설정]에서 토큰을 확인하세요.";
    public const string MsgRateLimited = "Cohere 원격 서버 요청이 제한되었습니다 — 잠시 후 다시 시도하세요.";
    public const string MsgInitialConnectFailed = "Cohere 원격 서버 초기 연결에 실패했습니다 — 서버와 네트워크를 확인하세요.";
    public const string MsgServerError = "Cohere 원격 서버에서 오류가 발생했습니다 — 서버 상태를 확인한 뒤 다시 시작하세요.";
    public const string MsgSendFailed = "Cohere 원격 서버로 오디오 전송 중 연결이 끊어졌습니다 — 통역을 중지 후 다시 시작하세요.";
    public const string MsgConnectionLost = "Cohere 원격 서버 연결이 끊어졌습니다 — 통역을 중지 후 다시 시작하세요.";

    private static readonly TimeSpan DefaultCloseTimeout = TimeSpan.FromSeconds(1.5);

    private static int _instanceCount;

    private readonly CohereRemoteOptions _options;
    private readonly ISecretStore _secretStore;
    private readonly Func<ICohereRemoteTransport> _transportFactory;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly TimeSpan _closeTimeout;
    private readonly string _instancePrefix;
    private readonly Dictionary<string, CaptionSegment> _openSegments = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly object _sync = new();

    private int _fallbackSentenceSeq;
    private EngineStatus _status = EngineStatus.Stopped;
    private ICohereRemoteTransport? _activeTransport;
    private ICohereRemoteTransport? _disposableTransport;
    private CancellationTokenSource? _connectCts;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _flushWaitCts;
    private Task? _receiveTask;
    private Task? _stopTask;
    private TaskCompletionSource? _flushedTcs;
    private bool _stopping;
    private bool _disposed;

    public CohereRemoteSpeechProvider(
        CohereRemoteOptions options,
        ISecretStore secretStore,
        Func<ICohereRemoteTransport>? transportFactory = null,
        TimeProvider? timeProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        TimeSpan? closeTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(secretStore);

        _options = options;
        _secretStore = secretStore;
        _transportFactory = transportFactory ?? (() => new ClientWebSocketCohereTransport());
        _timeProvider = timeProvider ?? TimeProvider.System;
        _delayAsync = delayAsync ?? ((d, ct) => Task.Delay(d, ct));
        _closeTimeout = closeTimeout ?? DefaultCloseTimeout;
        _instancePrefix = $"C{Interlocked.Increment(ref _instanceCount)}-";
    }

    public string Name => "Cohere Nano (원격)";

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

    public async Task StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        CancellationTokenSource connectCts;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if ((_status != EngineStatus.Stopped && _status != EngineStatus.Faulted)
                || _stopTask is { IsCompleted: false }
                || _connectCts is not null)
            {
                throw new InvalidOperationException("Cohere 원격 엔진이 이미 실행 중입니다.");
            }

            _status = EngineStatus.Connecting;
            _stopping = false;
            _openSegments.Clear();
            connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _connectCts = connectCts;
        }

        if (!SettingsInput.IsAllowedWebSocketUri(_options.Endpoint))
        {
            CompleteOrFaultStart(connectCts, MsgInvalidEndpoint);
            return;
        }

        string? token;
        try
        {
            token = _secretStore.Get(SecretKeys.RemoteServerToken);
        }
        catch (Exception)
        {
            CompleteOrFaultStart(connectCts, MsgMissingToken);
            return;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            CompleteOrFaultStart(connectCts, MsgMissingToken);
            return;
        }

        if (!RemoteTokenFormat.IsValid(token))
        {
            CompleteOrFaultStart(connectCts, MsgAuthFailure);
            return;
        }

        SafeInvokeStatus(EngineStatus.Connecting, MsgConnecting);

        ICohereRemoteTransport transport;
        try
        {
            transport = await ConnectAndConfigureAsync(token, connectCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ReleaseConnectCts(connectCts);
            SetStatusIfConnecting(EngineStatus.Stopped, null);
            throw;
        }
        catch (OperationCanceledException) when (IsStoppingOrDisposed())
        {
            ReleaseConnectCts(connectCts);
            SetStatusIfConnecting(EngineStatus.Stopped, null);
            return;
        }
        catch (UnauthorizedAccessException)
        {
            CompleteOrFaultStart(connectCts, MsgAuthFailure);
            return;
        }
        catch (CohereRateLimitException)
        {
            CompleteOrFaultStart(connectCts, MsgRateLimited);
            return;
        }
        catch (Exception)
        {
            CompleteOrFaultStart(connectCts, MsgInitialConnectFailed);
            return;
        }

        ReleaseConnectCts(connectCts);

        var cts = new CancellationTokenSource();
        var flushedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool abortedByStopOrDispose = false;

        lock (_sync)
        {
            if (_stopping || _disposed)
            {
                abortedByStopOrDispose = true;
                if (_status == EngineStatus.Connecting)
                {
                    _status = EngineStatus.Stopped;
                }
            }
            else
            {
                _activeTransport = transport;
                _disposableTransport = transport;
                _cts = cts;
                _flushedTcs = flushedTcs;
                _receiveTask = Task.Run(() => ReceiveLoopAsync(transport, flushedTcs, cts));
                _status = EngineStatus.Running;
            }
        }

        if (abortedByStopOrDispose)
        {
            cts.Dispose();
            await SafeCloseAndDisposeAsync(transport, _closeTimeout).ConfigureAwait(false);
            return;
        }

        SafeInvokeStatus(EngineStatus.Running, null);
    }

    public async ValueTask SendAudioAsync(AudioChunk chunk, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(chunk);

        if (chunk.Data.Length == 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed || _stopping || _status != EngineStatus.Running || _activeTransport is null || !_activeTransport.IsOpen)
            {
                return;
            }
        }

        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ICohereRemoteTransport? transport;
            lock (_sync)
            {
                if (_disposed || _stopping || _status != EngineStatus.Running || _activeTransport is null || !_activeTransport.IsOpen)
                {
                    return;
                }

                transport = _activeTransport;
            }

            try
            {
                await transport.SendBinaryAsync(chunk.Data, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                if (IsStoppingOrDisposed())
                {
                    return;
                }

                TriggerRuntimeFault(transport, MsgSendFailed);
            }
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public Task StopAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return StopOrDisposeAsync(markDisposed: false, ct);
    }

    public ValueTask DisposeAsync() => new(StopOrDisposeAsync(markDisposed: true, CancellationToken.None));

    public override string ToString() => nameof(CohereRemoteSpeechProvider);

    private async Task StopOrDisposeAsync(bool markDisposed, CancellationToken ct)
    {
        Task stopTask;
        CancellationTokenSource? flushWaitCts;

        lock (_sync)
        {
            if (markDisposed)
            {
                _disposed = true;
            }

            _stopping = true;

            try
            {
                _connectCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            if (_stopTask is { IsCompleted: false } inFlight)
            {
                stopTask = inFlight;
                flushWaitCts = _flushWaitCts;
            }
            else if (_status == EngineStatus.Stopped
                     && _activeTransport is null
                     && _disposableTransport is null
                     && _receiveTask is null
                     && _connectCts is null
                     && _openSegments.Count == 0)
            {
                return;
            }
            else
            {
                flushWaitCts = new CancellationTokenSource();
                _flushWaitCts = flushWaitCts;
                stopTask = RunStopAsync(flushWaitCts);
                _stopTask = stopTask;
            }
        }

        using CancellationTokenRegistration reg = ct.CanBeCanceled && flushWaitCts is not null
            ? ct.Register(static state =>
            {
                try
                {
                    ((CancellationTokenSource)state!).Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }, flushWaitCts)
            : default;

        await stopTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task RunStopAsync(CancellationTokenSource flushWaitCts)
    {
        ICohereRemoteTransport? transport = null;
        CancellationTokenSource? cts = null;
        Task? receiveTask = null;
        TaskCompletionSource? flushedTcs = null;

        try
        {
            bool flushSent = false;
            await _sendGate.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (_sync)
                {
                    transport = _activeTransport;
                    _activeTransport = null;
                    cts = _cts;
                    _cts = null;
                    receiveTask = _receiveTask;
                    _receiveTask = null;
                    flushedTcs = _flushedTcs;
                    _flushedTcs = null;
                }

                if (transport is not null && transport.IsOpen && !flushWaitCts.IsCancellationRequested)
                {
                    try
                    {
                        await transport.SendTextAsync(CohereRemoteProtocol.BuildFlushJson(), flushWaitCts.Token)
                            .ConfigureAwait(false);
                        flushSent = true;
                    }
                    catch
                    {
                    }
                }
            }
            finally
            {
                _sendGate.Release();
            }

            if (flushSent && receiveTask is not null && !receiveTask.IsCompleted && !flushWaitCts.IsCancellationRequested)
            {
                var waitTarget = flushedTcs is not null
                    ? Task.WhenAny(receiveTask, flushedTcs.Task)
                    : receiveTask;

                try
                {
                    var timeoutTask = _delayAsync(_options.FlushTimeout, flushWaitCts.Token);
                    await Task.WhenAny(waitTarget, timeoutTask).ConfigureAwait(false);
                }
                catch
                {
                }
                finally
                {
                    try
                    {
                        flushWaitCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        }
        finally
        {
            lock (_sync)
            {
                try
                {
                    cts?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            if (receiveTask is not null)
            {
                try
                {
                    await receiveTask.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            if (TakeDisposableTransport() is { } disposable)
            {
                await SafeCloseAndDisposeAsync(disposable, _closeTimeout).ConfigureAwait(false);
            }

            cts?.Dispose();
            FlushOpenSegmentsAndEmit();

            EngineStatus? statusToEmit = null;
            lock (_sync)
            {
                if (ReferenceEquals(_flushWaitCts, flushWaitCts))
                {
                    _flushWaitCts = null;
                }

                if (_status != EngineStatus.Faulted)
                {
                    _status = EngineStatus.Stopped;
                    statusToEmit = EngineStatus.Stopped;
                }
            }

            flushWaitCts.Dispose();

            if (statusToEmit is { } stopped)
            {
                SafeInvokeStatus(stopped, null);
            }
        }
    }

    private async Task<ICohereRemoteTransport> ConnectAndConfigureAsync(string bearerToken, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_options.ConnectTimeout);

        ICohereRemoteTransport transport = _transportFactory();
        try
        {
            await transport.ConnectAsync(_options.Endpoint, bearerToken, timeoutCts.Token).ConfigureAwait(false);
            if (IsStoppingOrDisposed())
            {
                await SafeCloseAndDisposeAsync(transport, _closeTimeout).ConfigureAwait(false);
                throw new OperationCanceledException(ct);
            }

            string configJson = CohereRemoteProtocol.BuildConfigJson(_options.SourceLanguageHint, _options.TargetLanguage);
            await transport.SendTextAsync(configJson, timeoutCts.Token).ConfigureAwait(false);
            return transport;
        }
        catch
        {
            await SafeCloseAndDisposeAsync(transport, _closeTimeout).ConfigureAwait(false);
            throw;
        }
    }

    private async Task ReceiveLoopAsync(
        ICohereRemoteTransport transport,
        TaskCompletionSource flushedTcs,
        CancellationTokenSource loopCts)
    {
        CancellationToken ct = loopCts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? json = await transport.ReceiveTextAsync(ct).ConfigureAwait(false);
                if (json is null)
                {
                    if (IsStopping())
                    {
                        flushedTcs.TrySetResult();
                        return;
                    }

                    TriggerRuntimeFault(transport, MsgConnectionLost);
                    return;
                }

                CohereServerMessage msg = CohereRemoteProtocol.ParseServerMessage(json);
                switch (msg.Type)
                {
                    case "ack":
                    case "pong":
                        break;

                    case "flushed":
                        if (!IsStopping())
                        {
                            TriggerRuntimeFault(transport, MsgConnectionLost);
                            return;
                        }

                        flushedTcs.TrySetResult();
                        return;

                    case "error":
                        if (IsStopping())
                        {
                            flushedTcs.TrySetResult();
                            return;
                        }

                        TriggerRuntimeFault(transport, MsgServerError);
                        return;

                    case "caption":
                        ProcessCaptionMessage(msg);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            flushedTcs.TrySetCanceled(ct);
        }
        catch (UnauthorizedAccessException)
        {
            if (IsStoppingOrDisposed())
            {
                flushedTcs.TrySetResult();
                return;
            }

            TriggerRuntimeFault(transport, MsgAuthFailure);
        }
        catch (Exception)
        {
            if (IsStoppingOrDisposed())
            {
                flushedTcs.TrySetResult();
                return;
            }

            TriggerRuntimeFault(transport, MsgConnectionLost);
        }
        finally
        {
            ICohereRemoteTransport? toDispose = null;
            CancellationTokenSource? ctsToDispose = null;

            lock (_sync)
            {
                if (!_stopping)
                {
                    toDispose = _disposableTransport;
                    _disposableTransport = null;
                    if (ReferenceEquals(_activeTransport, transport))
                    {
                        _activeTransport = null;
                    }

                    if (ReferenceEquals(_cts, loopCts))
                    {
                        _cts = null;
                        ctsToDispose = loopCts;
                    }
                }
            }

            if (toDispose is not null)
            {
                await SafeCloseAndDisposeAsync(toDispose, _closeTimeout).ConfigureAwait(false);
            }

            ctsToDispose?.Dispose();
        }
    }

    private void ProcessCaptionMessage(CohereServerMessage msg)
    {
        lock (_sync)
        {
            if (_disposed || _status == EngineStatus.Faulted)
            {
                return;
            }
        }

        string rawId = string.IsNullOrWhiteSpace(msg.SentenceId)
            ? $"U-{Interlocked.Increment(ref _fallbackSentenceSeq)}"
            : msg.SentenceId.Trim();
        string sentenceId = $"{_instancePrefix}{rawId}";

        CaptionState sourceState = ParseSourceState(msg.SourceState);
        TranslationState translationState = ParseTranslationState(msg.TranslationState);
        string? targetText = translationState switch
        {
            TranslationState.NotProvided or TranslationState.Pending => null,
            TranslationState.Partial or TranslationState.Final => msg.TargetText ?? string.Empty,
            TranslationState.Interrupted => msg.TargetText,
            _ => null,
        };

        string? sourceLanguage = string.IsNullOrWhiteSpace(msg.SourceLanguage)
            ? null
            : msg.SourceLanguage.Trim().ToLowerInvariant();

        var segment = new CaptionSegment
        {
            SentenceId = sentenceId,
            SourceText = msg.SourceText ?? string.Empty,
            SourceState = sourceState,
            TargetText = targetText,
            TranslationState = translationState,
            SourceLanguage = sourceLanguage,
            EngineName = Name,
            UpdatedAt = _timeProvider.GetUtcNow(),
        };

        lock (_sync)
        {
            if (_disposed || _status == EngineStatus.Faulted)
            {
                return;
            }

            if (segment.SourceState == CaptionState.Partial
                || segment.TranslationState is TranslationState.Pending or TranslationState.Partial)
            {
                _openSegments[segment.SentenceId] = segment;
            }
            else
            {
                _openSegments.Remove(segment.SentenceId);
            }
        }

        SafeInvokeCaption(CaptionUpdate.Upsert(segment));
    }

    private static CaptionState ParseSourceState(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "partial" => CaptionState.Partial,
            "final" => CaptionState.Final,
            "interrupted" => CaptionState.Interrupted,
            _ => CaptionState.Partial,
        };

    private static TranslationState ParseTranslationState(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "not_provided" => TranslationState.NotProvided,
            "pending" => TranslationState.Pending,
            "partial" => TranslationState.Partial,
            "final" => TranslationState.Final,
            "interrupted" => TranslationState.Interrupted,
            _ => TranslationState.NotProvided,
        };

    private void TriggerRuntimeFault(ICohereRemoteTransport transport, string message)
    {
        CancellationTokenSource? ctsToCancel;
        TaskCompletionSource? flushedTcs;

        lock (_sync)
        {
            if (_disposed || _stopping || _status == EngineStatus.Faulted || !ReferenceEquals(_activeTransport, transport))
            {
                return;
            }

            _activeTransport = null;
            _status = EngineStatus.Faulted;
            ctsToCancel = _cts;
            flushedTcs = _flushedTcs;
            _flushedTcs = null;

            try
            {
                ctsToCancel?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        flushedTcs?.TrySetCanceled();
        FlushOpenSegmentsAndEmit();
        SafeInvokeStatus(EngineStatus.Faulted, message);
    }

    private void FlushOpenSegmentsAndEmit()
    {
        List<CaptionSegment> interrupted;
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            if (_openSegments.Count == 0)
            {
                return;
            }

            interrupted = new List<CaptionSegment>(_openSegments.Count);
            foreach (var segment in _openSegments.Values)
            {
                interrupted.Add(segment with
                {
                    SourceState = segment.SourceState == CaptionState.Partial
                        ? CaptionState.Interrupted
                        : segment.SourceState,
                    TranslationState = segment.TranslationState is TranslationState.Pending or TranslationState.Partial
                        ? TranslationState.Interrupted
                        : segment.TranslationState,
                    UpdatedAt = now,
                });
            }

            _openSegments.Clear();
        }

        SafeInvokeCaption(CaptionUpdate.Upsert(interrupted.ToArray()), isInterruptCleanup: true);
    }

    private void CompleteOrFaultStart(CancellationTokenSource connectCts, string faultMessage)
    {
        ReleaseConnectCts(connectCts);
        if (IsStoppingOrDisposed())
        {
            SetStatusIfConnecting(EngineStatus.Stopped, null);
            return;
        }

        SetStatus(EngineStatus.Faulted, faultMessage);
        throw new InvalidOperationException(faultMessage);
    }

    private void ReleaseConnectCts(CancellationTokenSource connectCts)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_connectCts, connectCts))
            {
                _connectCts = null;
            }
        }

        connectCts.Dispose();
    }

    private ICohereRemoteTransport? TakeDisposableTransport()
    {
        lock (_sync)
        {
            var transport = _disposableTransport;
            _disposableTransport = null;
            return transport;
        }
    }

    private bool IsStopping()
    {
        lock (_sync)
        {
            return _stopping;
        }
    }

    private bool IsStoppingOrDisposed()
    {
        lock (_sync)
        {
            return _stopping || _disposed;
        }
    }

    private void SetStatus(EngineStatus status, string? message)
    {
        lock (_sync)
        {
            _status = status;
        }

        SafeInvokeStatus(status, message);
    }

    private void SetStatusIfConnecting(EngineStatus status, string? message)
    {
        bool changed = false;
        lock (_sync)
        {
            if (_status == EngineStatus.Connecting)
            {
                _status = status;
                changed = true;
            }
        }

        if (changed)
        {
            SafeInvokeStatus(status, message);
        }
    }

    private void SafeInvokeCaption(CaptionUpdate update, bool isInterruptCleanup = false)
    {
        lock (_sync)
        {
            if (!isInterruptCleanup && (_disposed || _status == EngineStatus.Faulted))
            {
                return;
            }
        }

        try
        {
            CaptionUpdated?.Invoke(this, update);
        }
        catch
        {
        }
    }

    private void SafeInvokeStatus(EngineStatus status, string? message)
    {
        try
        {
            StatusChanged?.Invoke(this, new EngineStatusChangedEventArgs(status, message));
        }
        catch
        {
        }
    }

    private static async Task SafeCloseAndDisposeAsync(ICohereRemoteTransport transport, TimeSpan closeTimeout)
    {
        try
        {
            if (transport.IsOpen)
            {
                using var closeCts = new CancellationTokenSource(closeTimeout);
                var closeTask = transport.CloseAsync(closeCts.Token);
                _ = closeTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                await closeTask.WaitAsync(closeCts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
        }
        finally
        {
            try
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }
}
