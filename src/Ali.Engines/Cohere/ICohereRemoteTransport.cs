using System.Net.WebSockets;
using System.Text;

namespace Ali.Engines.Cohere;

/// <summary>Cohere 원격 WebSocket 전송 계층 추상화(단위 테스트에서 가짜 전송으로 대체).</summary>
public interface ICohereRemoteTransport : IAsyncDisposable
{
    bool IsOpen { get; }
    Task ConnectAsync(Uri endpoint, CancellationToken ct);
    Task SendTextAsync(string json, CancellationToken ct);
    ValueTask SendBinaryAsync(ReadOnlyMemory<byte> payload, CancellationToken ct);
    Task<string?> ReceiveTextAsync(CancellationToken ct);
    Task CloseAsync(CancellationToken ct);
}

/// <summary>ClientWebSocket 기반 Cohere 원격 서버 전송 구현.</summary>
public sealed class ClientWebSocketCohereTransport : ICohereRemoteTransport
{
    private const int MaxMessageBytes = 1024 * 1024;

    private readonly ClientWebSocket _ws = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    public bool IsOpen => Volatile.Read(ref _disposed) == 0 && _ws.State == WebSocketState.Open;

    public async Task ConnectAsync(Uri endpoint, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(endpoint);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!endpoint.IsAbsoluteUri
            || endpoint.Scheme is not ("ws" or "wss")
            || string.IsNullOrWhiteSpace(endpoint.Host))
        {
            throw new ArgumentException("원격 서버 주소는 ws:// 또는 wss:// 절대 URI여야 합니다.", nameof(endpoint));
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        await _ws.ConnectAsync(endpoint, linkedCts.Token).ConfigureAwait(false);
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
            _sendLock.Dispose();
        }

        return ValueTask.CompletedTask;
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
