using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using Ali.Core.Settings;
using Ali.Engines.Secrets;

namespace Ali.Engines.Cohere;

/// <summary>원격 서버 레이트 리미트(429) 또는 연결 정원 초과(503) 전용 예외. 내부 예외·헤더를 노출하지 않는다.</summary>
public sealed class CohereRateLimitException : Exception
{
    public CohereRateLimitException()
        : base(CohereRemoteSpeechProvider.MsgRateLimited)
    {
    }

    public CohereRateLimitException(string message)
        : base(string.IsNullOrWhiteSpace(message) ? CohereRemoteSpeechProvider.MsgRateLimited : message)
    {
    }
}

/// <summary>Cohere 원격 WebSocket 전송 계층 추상화(단위 테스트에서 가짜 전송으로 대체).</summary>
public interface ICohereRemoteTransport : IAsyncDisposable
{
    bool IsOpen { get; }
    Task ConnectAsync(Uri endpoint, string? bearerToken, CancellationToken ct);
    Task SendTextAsync(string json, CancellationToken ct);
    ValueTask SendBinaryAsync(ReadOnlyMemory<byte> payload, CancellationToken ct);
    Task<string?> ReceiveTextAsync(CancellationToken ct);
    Task CloseAsync(CancellationToken ct);
}

/// <summary>ClientWebSocket 기반 Cohere 원격 서버 전송 구현.</summary>
public sealed class ClientWebSocketCohereTransport : ICohereRemoteTransport
{
    private const int MaxMessageBytes = 1024 * 1024;
    private const int RuntimeTokenRevokedCloseCode = 4001;

    private readonly ClientWebSocket _ws = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private HttpMessageInvoker? _invoker;
    private int _disposed;

    public bool IsOpen => Volatile.Read(ref _disposed) == 0 && _ws.State == WebSocketState.Open;

    public override string ToString() => nameof(ClientWebSocketCohereTransport);

    public async Task ConnectAsync(Uri endpoint, string? bearerToken, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(endpoint);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!SettingsInput.IsAllowedWebSocketUri(endpoint))
        {
            throw new ArgumentException(CohereRemoteSpeechProvider.MsgInvalidEndpoint, nameof(endpoint));
        }

        if (string.IsNullOrWhiteSpace(bearerToken))
        {
            throw new UnauthorizedAccessException(CohereRemoteSpeechProvider.MsgMissingToken);
        }

        if (!RemoteTokenFormat.IsValid(bearerToken))
        {
            throw new UnauthorizedAccessException(CohereRemoteSpeechProvider.MsgAuthFailure);
        }

        _ws.Options.CollectHttpResponseDetails = true;
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        _ws.Options.SetRequestHeader("Authorization", $"Bearer {bearerToken}");

        // 사설 ws://는 시스템 프록시 우회(평문 토큰 유출 방지), 공용 wss://는 3xx 리다이렉트 차단.
        var handler = CreateSocketsHandler(endpoint);
        var invoker = new HttpMessageInvoker(handler, disposeHandler: true);
        Interlocked.Exchange(ref _invoker, invoker)?.Dispose();

        if (Volatile.Read(ref _disposed) != 0)
        {
            DisposeInvoker();
            ObjectDisposedException.ThrowIf(true, this);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        try
        {
            await _ws.ConnectAsync(endpoint, invoker, linkedCts.Token).ConfigureAwait(false);
        }
        catch (WebSocketException) when (_ws.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            DisposeInvoker();
            throw new UnauthorizedAccessException(CohereRemoteSpeechProvider.MsgAuthFailure);
        }
        catch (WebSocketException) when (_ws.HttpStatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            DisposeInvoker();
            throw new CohereRateLimitException(CohereRemoteSpeechProvider.MsgRateLimited);
        }
        catch
        {
            DisposeInvoker();
            throw;
        }
    }

    public async Task SendTextAsync(string json, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(json);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        byte[] bytes = Encoding.UTF8.GetBytes(json);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);

        await _sendLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, linkedCts.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            ReleaseSendLockSafely();
        }
    }

    public async ValueTask SendBinaryAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (payload.IsEmpty)
        {
            return;
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);

        await _sendLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _ws.SendAsync(payload, WebSocketMessageType.Binary, endOfMessage: true, linkedCts.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            ReleaseSendLockSafely();
        }
    }

    public async Task<string?> ReceiveTextAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        byte[] buffer = new byte[4096];
        using var ms = new MemoryStream();

        while (true)
        {
            var result = await _ws.ReceiveAsync(buffer, linkedCts.Token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if ((int?)result.CloseStatus == RuntimeTokenRevokedCloseCode)
                {
                    throw new UnauthorizedAccessException(CohereRemoteSpeechProvider.MsgAuthFailure);
                }

                return null;
            }

            if (result.Count > 0)
            {
                if (ms.Length + result.Count > MaxMessageBytes)
                {
                    throw new InvalidDataException("수신 WebSocket 메시지 크기 상한을 초과했습니다.");
                }

                ms.Write(buffer, 0, result.Count);
            }

            if (result.EndOfMessage)
            {
                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    ms.SetLength(0);
                    continue;
                }

                return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            }
        }
    }

    public async Task CloseAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        await _sendLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) == 0 && _ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "client_stop", linkedCts.Token)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            ReleaseSendLockSafely();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            // 대기 중인 WaitAsync/SendAsync/CloseAsync/ReceiveAsync를 즉시 깨운다(타이머·WaitHandle 미사용이므로 Dispose 생략해 동시 Link 레이스 방지).
            try
            {
                _disposeCts.Cancel();
            }
            catch
            {
            }

            try
            {
                _ws.Abort();
            }
            catch
            {
            }

            _ws.Dispose();
            DisposeInvoker();
            _sendLock.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    internal static SocketsHttpHandler CreateSocketsHandler(Uri endpoint)
    {
        bool isPrivateWs = string.Equals(endpoint.Scheme, "ws", StringComparison.OrdinalIgnoreCase);
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = !isPrivateWs,
        };
    }

    private void DisposeInvoker()
    {
        Interlocked.Exchange(ref _invoker, null)?.Dispose();
    }

    private void ReleaseSendLockSafely()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _sendLock.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
