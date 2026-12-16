using System.Net;
using System.Net.WebSockets;
using System.Text;

namespace Tli.Engines.Soniox;

/// <summary>Soniox WebSocket 전송 계층 추상화(단위 테스트에서 가짜 전송으로 대체).</summary>
public interface ISonioxTransport : IAsyncDisposable
{
    bool IsOpen { get; }
    Task ConnectAsync(Uri endpoint, string apiKey, CancellationToken ct);
    Task SendTextAsync(string json, CancellationToken ct);
    ValueTask SendAudioAsync(ReadOnlyMemory<byte> pcm16, CancellationToken ct);
    Task SendEndOfStreamAsync(CancellationToken ct);
    Task<string?> ReceiveTextAsync(CancellationToken ct);
    Task CloseAsync(CancellationToken ct);
}

/// <summary>ClientWebSocket 기반 Soniox 전송 구현. API 키는 Authorization 헤더에만 전달한다.</summary>
public sealed class ClientWebSocketSonioxTransport : ISonioxTransport
{
    private const int MaxMessageBytes = 1024 * 1024; // 1 MiB 수신 상한

    private readonly ClientWebSocket _ws = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public bool IsOpen => _ws.State == WebSocketState.Open;

    public async Task ConnectAsync(Uri endpoint, string apiKey, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(endpoint);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("API 키는 비어 있을 수 없습니다.", nameof(apiKey));
        }

        _ws.Options.CollectHttpResponseDetails = true;
        _ws.Options.SetRequestHeader("Authorization", $"Bearer {apiKey}");

        try
        {
            await _ws.ConnectAsync(endpoint, ct).ConfigureAwait(false);
        }
        catch (WebSocketException) when (_ws.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new UnauthorizedAccessException(SonioxErrorClassifier.MsgAuthFailure);
        }
        catch (WebSocketException) when (_ws.HttpStatusCode is HttpStatusCode.PaymentRequired or HttpStatusCode.BadRequest)
        {
            throw new HttpRequestException(
                SonioxErrorClassifier.MsgInvalidRequest,
                inner: null,
                statusCode: _ws.HttpStatusCode);
        }
    }

    public async Task SendTextAsync(string json, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        byte[] bytes = Encoding.UTF8.GetBytes(json);

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async ValueTask SendAudioAsync(ReadOnlyMemory<byte> pcm16, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (pcm16.IsEmpty)
        {
            return;
        }

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _ws.SendAsync(pcm16, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Soniox 공식 계약: 빈 Text 프레임("")으로 오디오 스트림 종료를 알린다.</summary>
    public static (ReadOnlyMemory<byte> Payload, WebSocketMessageType MessageType, bool EndOfMessage) CreateEndOfStreamFrame()
        => (ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text, true);

    public async Task SendEndOfStreamAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                var frame = CreateEndOfStreamFrame();
                await _ws.SendAsync(frame.Payload, frame.MessageType, frame.EndOfMessage, ct)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<string?> ReceiveTextAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        byte[] buffer = new byte[4096];
        using var ms = new MemoryStream();

        while (true)
        {
            var result = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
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
                return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            }
        }
    }

    public async Task CloseAsync(CancellationToken ct)
    {
        if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "client_stop", ct).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync()
    {
        _ws.Dispose();
        _sendLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
