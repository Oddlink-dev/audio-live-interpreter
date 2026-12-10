using System.Threading.Channels;

namespace Tli.Core.Audio;

/// <summary>비차단 bounded 큐. 가득 차면 가장 오래된 청크를 버리고 누락 수를 센다.</summary>
public sealed class BoundedAudioQueue
{
    private readonly Channel<AudioChunk> _channel;
    private long _droppedCount;

    public BoundedAudioQueue(int capacity)
    {
        var options = new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        };
        _channel = Channel.CreateBounded<AudioChunk>(options, _ => Interlocked.Increment(ref _droppedCount));
    }

    public long DroppedCount => Interlocked.Read(ref _droppedCount);

    public int Count => _channel.Reader.Count;

    /// <summary>절대 대기하지 않는다. 가득 차면 가장 오래된 청크를 버린다.</summary>
    public bool TryWrite(AudioChunk chunk) => _channel.Writer.TryWrite(chunk);

    public IAsyncEnumerable<AudioChunk> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);

    public void Complete() => _channel.Writer.TryComplete();
}
