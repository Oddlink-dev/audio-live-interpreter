using Tli.Core.Audio;
using Tli.Core.Captions;
using Tli.Core.Engines;
using Tli.Engines.Secrets;

namespace Tli.Engines.Soniox;

/// <summary>Soniox 실시간 WebSocket 어댑터(ISpeechProvider). 키 가드·토큰 상태기·상한 있는 지수 백오프 재연결을 포함한다.</summary>
public sealed class SonioxSpeechProvider : ISpeechProvider
{
    public const string MsgMissingApiKey = "Soniox API 키가 설정되지 않았습니다 — [설정]에서 API 키를 입력하세요.";
    public const string MsgConnecting = "Soniox 서버에 연결 중입니다.";
    public const string MsgInitialConnectFailed = "Soniox 서버 초기 연결에 실패했습니다 — 네트워크와 설정을 확인하세요.";
    public const string MsgReconnectExhausted = "Soniox 연결 복구에 실패했습니다 — 중지 후 다시 시도하세요.";

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StopDrainTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan KeepAliveCheckInterval = TimeSpan.FromSeconds(15);

    private static int _instanceCount;

    private readonly SonioxOptions _options;
    private readonly ISecretStore _secretStore;
    private readonly Func<ISonioxTransport> _transportFactory;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly SonioxTranscriptAssembler _assembler;

    private readonly object _sync = new();
    private EngineStatus _status = EngineStatus.Stopped;
    private ISonioxTransport? _activeTransport;
    private TimeSpan? _connectionAudioOrigin;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private Task? _keepAliveTask;
    private long _lastSendUtcTicks;
    private bool _stopping;

    public SonioxSpeechProvider(
        SonioxOptions options,
        ISecretStore secretStore,
        Func<ISonioxTransport>? transportFactory = null,
        TimeProvider? timeProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _transportFactory = transportFactory ?? (() => new ClientWebSocketSonioxTransport());
        _timeProvider = timeProvider ?? TimeProvider.System;
        _delayAsync = delayAsync ?? ((d, ct) => Task.Delay(d, ct));
        string prefix = $"X{Interlocked.Increment(ref _instanceCount)}-";
        _assembler = new SonioxTranscriptAssembler(prefix, Name, _options.SoftSplitCharLimit);
    }

    public string Name => "Soniox";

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

        lock (_sync)
        {
            if (_status is EngineStatus.Connecting or EngineStatus.Running or EngineStatus.Reconnecting)
            {
                throw new InvalidOperationException("Soniox 엔진이 이미 실행 중입니다.");
            }
        }

        string? apiKey = _secretStore.Get(SecretKeys.SonioxApiKey);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            SetStatus(EngineStatus.Faulted, MsgMissingApiKey);
            throw new InvalidOperationException(MsgMissingApiKey);
        }

        SetStatus(EngineStatus.Connecting, MsgConnecting);

        ISonioxTransport transport;
        try
        {
            transport = await ConnectAndConfigureAsync(apiKey, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetStatus(EngineStatus.Stopped, null);
            throw;
        }
        catch (Exception ex)
        {
            var decision = SonioxErrorClassifier.ClassifyException(ex);
            string msg = !decision.ShouldReconnect ? decision.UserMessage : MsgInitialConnectFailed;
            SetStatus(EngineStatus.Faulted, msg);
            throw new InvalidOperationException(msg);
        }

        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            _stopping = false;
            _activeTransport = transport;
            _connectionAudioOrigin = null;
            _cts = cts;
            Interlocked.Exchange(ref _lastSendUtcTicks, _timeProvider.GetUtcNow().UtcTicks);
            _receiveTask = Task.Run(() => ReceiveLoopAsync(transport, apiKey, cts.Token));
            _keepAliveTask = Task.Run(() => KeepAliveLoopAsync(cts.Token));
        }

        SetStatus(EngineStatus.Running, null);
    }

    public async ValueTask SendAudioAsync(AudioChunk chunk, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(chunk);

        ISonioxTransport? transport;
        lock (_sync)
        {
            if (_status != EngineStatus.Running || _activeTransport is null || !_activeTransport.IsOpen)
            {
                // 재연결 중이거나 정지 상태에서는 오디오를 누적·재전송하지 않고 폐기(PRD 07)
                return;
            }

            _connectionAudioOrigin ??= chunk.CapturedAt;
            transport = _activeTransport;
        }

        try
        {
            await transport.SendAudioAsync(chunk.Data, ct).ConfigureAwait(false);
            Interlocked.Exchange(ref _lastSendUtcTicks, _timeProvider.GetUtcNow().UtcTicks);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 전송 오류로 인한 연결 끊김 복구는 수신 루프에서 처리
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        ISonioxTransport? transport;
        CancellationTokenSource? cts;
        Task? receiveTask;
        Task? keepAliveTask;

        lock (_sync)
        {
            _stopping = true;
            transport = _activeTransport;
            _activeTransport = null;
            cts = _cts;
            _cts = null;
            receiveTask = _receiveTask;
            _receiveTask = null;
            keepAliveTask = _keepAliveTask;
            _keepAliveTask = null;
        }

        try
        {
            // 1) 열린 연결이 있을 때만 공식 계약대로 빈 Text 프레임 전송 후 finished 응답을 제한 시간 내 수신한다
            //    재연결 대기 중(transport == null)에는 드레인 대기를 건너뛰고 즉시 백오프를 취소한다.
            if (transport is not null && transport.IsOpen)
            {
                try
                {
                    await transport.SendEndOfStreamAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                }

                if (receiveTask is not null && !receiveTask.IsCompleted)
                {
                    using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var timeoutTask = Task.Delay(StopDrainTimeout, drainCts.Token);
                    var finished = await Task.WhenAny(receiveTask, timeoutTask).ConfigureAwait(false);
                    drainCts.Cancel();
                    if (finished != receiveTask && ct.IsCancellationRequested)
                    {
                        ct.ThrowIfCancellationRequested();
                    }
                }
            }
        }
        finally
        {
            // 2) ct 취소 여부와 무관하게 루프·전송·CTS 정리는 CancellationToken.None으로 끝까지 완료
            cts?.Cancel();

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

            if (keepAliveTask is not null)
            {
                try
                {
                    await keepAliveTask.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            if (transport is not null)
            {
                await SafeCloseAndDisposeAsync(transport).ConfigureAwait(false);
            }

            cts?.Dispose();
            FlushActiveAndEmit();

            if (Status != EngineStatus.Faulted)
            {
                SetStatus(EngineStatus.Stopped, null);
            }
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));

    public override string ToString() => nameof(SonioxSpeechProvider);

    private async Task<ISonioxTransport> ConnectAndConfigureAsync(string apiKey, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ConnectTimeout);

        ISonioxTransport transport = _transportFactory();
        try
        {
            await transport.ConnectAsync(_options.Endpoint, apiKey, timeoutCts.Token).ConfigureAwait(false);
            string configJson = SonioxProtocolCodec.BuildConfigJson(_options);
            await transport.SendTextAsync(configJson, timeoutCts.Token).ConfigureAwait(false);
            Interlocked.Exchange(ref _lastSendUtcTicks, _timeProvider.GetUtcNow().UtcTicks);
            return transport;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await SafeCloseAndDisposeAsync(transport).ConfigureAwait(false);
            throw new TimeoutException("Soniox 연결 시간이 초과되었습니다.");
        }
        catch
        {
            await SafeCloseAndDisposeAsync(transport).ConfigureAwait(false);
            throw;
        }
    }

    private async Task KeepAliveLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(KeepAliveCheckInterval, ct).ConfigureAwait(false);
                if (IsStopping())
                {
                    return;
                }

                long lastTicks = Interlocked.Read(ref _lastSendUtcTicks);
                TimeSpan idle = TimeSpan.FromTicks(_timeProvider.GetUtcNow().UtcTicks - lastTicks);
                if (idle < KeepAliveCheckInterval)
                {
                    continue;
                }

                ISonioxTransport? transport;
                lock (_sync)
                {
                    if (_status != EngineStatus.Running || _activeTransport is null || !_activeTransport.IsOpen)
                    {
                        continue;
                    }

                    transport = _activeTransport;
                }

                try
                {
                    await transport.SendTextAsync(SonioxProtocolCodec.BuildKeepAliveJson(), ct).ConfigureAwait(false);
                    Interlocked.Exchange(ref _lastSendUtcTicks, _timeProvider.GetUtcNow().UtcTicks);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch
                {
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task ReceiveLoopAsync(ISonioxTransport currentTransport, string apiKey, CancellationToken ct)
    {
        int reconnectAttempts = 0;

        while (!ct.IsCancellationRequested)
        {
            ISonioxTransport transport = currentTransport;

            SonioxErrorDecision? disconnectDecision = null;

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    string? json = await transport.ReceiveTextAsync(ct).ConfigureAwait(false);
                    if (json is null)
                    {
                        if (IsStopping())
                        {
                            return;
                        }

                        disconnectDecision = new SonioxErrorDecision(
                            SonioxErrorKind.Transient,
                            ShouldReconnect: true,
                            SonioxErrorClassifier.MsgTransient);
                        break;
                    }

                    SonioxServerMessage msg = SonioxProtocolCodec.ParseServerMessage(json);
                    if (msg.ErrorCode is not null || !string.IsNullOrWhiteSpace(msg.ErrorType))
                    {
                        disconnectDecision = SonioxErrorClassifier.Classify(msg.ErrorCode, msg.ErrorType);
                        break;
                    }

                    // 정상 응답을 실제로 수신했을 때만 재시도 카운터를 초기화한다
                    reconnectAttempts = 0;
                    TimeSpan? origin;
                    lock (_sync)
                    {
                        origin = _connectionAudioOrigin;
                    }

                    var updates = _assembler.Process(msg, _timeProvider.GetUtcNow(), origin);
                    foreach (var update in updates)
                    {
                        SafeInvokeCaption(update);
                    }

                    if (msg.Finished)
                    {
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (IsStopping())
                {
                    return;
                }

                disconnectDecision = SonioxErrorClassifier.ClassifyException(ex);
            }

            if (ct.IsCancellationRequested || IsStopping() || disconnectDecision is null)
            {
                return;
            }

            // 기존 연결 정리 및 열린 문장 Interrupted 확정
            lock (_sync)
            {
                if (ReferenceEquals(_activeTransport, transport))
                {
                    _activeTransport = null;
                }
            }

            await SafeCloseAndDisposeAsync(transport).ConfigureAwait(false);
            FlushActiveAndEmit();

            if (!disconnectDecision.ShouldReconnect)
            {
                SetStatus(EngineStatus.Faulted, disconnectDecision.UserMessage);
                return;
            }

            if (disconnectDecision.Kind == SonioxErrorKind.MaxDurationReached)
            {
                SetStatus(EngineStatus.Reconnecting, disconnectDecision.UserMessage);
                try
                {
                    var next = await ConnectAndConfigureAsync(apiKey, ct).ConfigureAwait(false);
                    if (!TryActivateReconnectedTransport(next, ct))
                    {
                        await SafeCloseAndDisposeAsync(next).ConfigureAwait(false);
                        return;
                    }

                    currentTransport = next;
                    SetStatus(EngineStatus.Running, null);
                    continue;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    var innerDecision = SonioxErrorClassifier.ClassifyException(ex);
                    if (!innerDecision.ShouldReconnect)
                    {
                        SetStatus(EngineStatus.Faulted, innerDecision.UserMessage);
                        return;
                    }
                }
            }

            bool reconnected = false;
            while (!ct.IsCancellationRequested && !IsStopping())
            {
                reconnectAttempts++;
                if (reconnectAttempts > _options.MaxReconnectAttempts)
                {
                    SetStatus(EngineStatus.Faulted, MsgReconnectExhausted);
                    return;
                }

                TimeSpan delay = ComputeBackoff(reconnectAttempts);
                SetStatus(
                    EngineStatus.Reconnecting,
                    $"Soniox 연결이 끊어져 재연결 중입니다 ({reconnectAttempts}/{_options.MaxReconnectAttempts}).");

                try
                {
                    await _delayAsync(delay, ct).ConfigureAwait(false);
                    if (IsStopping() || ct.IsCancellationRequested)
                    {
                        return;
                    }

                    var next = await ConnectAndConfigureAsync(apiKey, ct).ConfigureAwait(false);
                    if (!TryActivateReconnectedTransport(next, ct))
                    {
                        await SafeCloseAndDisposeAsync(next).ConfigureAwait(false);
                        return;
                    }

                    // reconnectAttempts는 여기서 0으로 되돌리지 않는다 — 정상 서버 메시지 수신 시에만 초기화
                    currentTransport = next;
                    SetStatus(EngineStatus.Running, null);
                    reconnected = true;
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    var innerDecision = SonioxErrorClassifier.ClassifyException(ex);
                    if (!innerDecision.ShouldReconnect)
                    {
                        SetStatus(EngineStatus.Faulted, innerDecision.UserMessage);
                        return;
                    }
                }
            }

            if (!reconnected)
            {
                return;
            }
        }
    }

    private bool TryActivateReconnectedTransport(ISonioxTransport next, CancellationToken ct)
    {
        lock (_sync)
        {
            if (_stopping || ct.IsCancellationRequested)
            {
                return false;
            }

            _activeTransport = next;
            _connectionAudioOrigin = null;
            return true;
        }
    }

    private TimeSpan ComputeBackoff(int attempt)
    {
        double multiplier = Math.Pow(2, Math.Max(0, attempt - 1));
        double ms = _options.InitialBackoff.TotalMilliseconds * multiplier;
        double capped = Math.Min(ms, _options.MaxBackoff.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(Math.Max(0, capped));
    }

    private void FlushActiveAndEmit()
    {
        TimeSpan? origin;
        lock (_sync)
        {
            origin = _connectionAudioOrigin;
        }

        var flushed = _assembler.FlushActive(_timeProvider.GetUtcNow(), origin);
        if (flushed is not null)
        {
            SafeInvokeCaption(flushed);
        }
    }

    private void SafeInvokeCaption(CaptionUpdate update)
    {
        try
        {
            CaptionUpdated?.Invoke(this, update);
        }
        catch
        {
            // 자막 구독자 예외를 엔진 연결 오류와 격리
        }
    }

    private bool IsStopping()
    {
        lock (_sync)
        {
            return _stopping;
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

    private static async Task SafeCloseAndDisposeAsync(ISonioxTransport transport)
    {
        try
        {
            if (transport.IsOpen)
            {
                await transport.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
        }

        try
        {
            await transport.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }
}
