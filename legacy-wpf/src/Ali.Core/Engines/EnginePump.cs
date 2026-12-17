using NAudio.Wave;
using Ali.Core.Audio;

namespace Ali.Core.Engines;

/// <summary>
/// 큐 → 형식 변환 → SendAudioAsync 전용 루프. 엔진 지연을 캡처 경로와 격리한다.
/// 루프 예외는 보관하고 종료한다(재시도 없음).
/// </summary>
public sealed class EnginePump : IAsyncDisposable
{
    private readonly BoundedAudioQueue _queue;
    private readonly ISpeechProvider _provider;
    private readonly WaveFormat _sourceFormat;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private long _sentBytes;
    private Exception? _fault;

    /// <param name="sourceFormat">실제 캡처 형식(R12).</param>
    public EnginePump(BoundedAudioQueue queue, ISpeechProvider provider, WaveFormat sourceFormat)
    {
        _queue = queue;
        _provider = provider;
        _sourceFormat = sourceFormat;
    }

    public long SentBytes => Interlocked.Read(ref _sentBytes);

    /// <summary>루프 예외. OperationCanceledException(취소)은 장애가 아니다.</summary>
    public Exception? Fault => Volatile.Read(ref _fault);

    /// <summary>임의 스레드에서 발생한다.</summary>
    public event EventHandler<Exception>? Faulted;

    public void Start()
    {
        if (_loop is not null)
        {
            throw new InvalidOperationException("펌프가 이미 시작되었습니다.");
        }

        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _queue.Complete();
        if (_loop is { } loop)
        {
            await loop.ConfigureAwait(false);
        }

        _cts.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            // 형식이 지원되지 않으면 여기서 던져 Fault가 된다(N7 경로).
            var converter = new EngineFormatConverter(_sourceFormat);
            await foreach (var chunk in _queue.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var converted = converter.Convert(chunk.Data);
                if (converted.Length == 0)
                {
                    continue;
                }

                await _provider.SendAudioAsync(new AudioChunk(chunk.Sequence, chunk.CapturedAt, converted), ct)
                    .ConfigureAwait(false);
                Interlocked.Add(ref _sentBytes, converted.Length);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _fault, ex);
            Faulted?.Invoke(this, ex);
        }
    }
}
