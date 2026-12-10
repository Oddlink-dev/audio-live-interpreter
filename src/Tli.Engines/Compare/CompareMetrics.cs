using Tli.Core.Captions;
using Tli.Core.Engines;

namespace Tli.Engines.Compare;

public sealed record EngineMetricSnapshot(
    string EngineName,
    EngineStatus Status,
    long ReceivedChunks,
    long DroppedChunks,
    long PartialUpdates,
    long FinalUpdates,
    TimeSpan? FirstPartialLatency,
    TimeSpan? LastFinalLatency,
    int ErrorCount,
    string? LastMessage);

public sealed record CompareMetricsSnapshot(
    EngineMetricSnapshot Primary,
    EngineMetricSnapshot Secondary,
    bool IsTranslationCompareSupported,
    long WorkingSetBytes);

/// <summary>비교 모드 내 단일 엔진의 메트릭을 메모리에서 스레드 안전하게 집계한다.</summary>
internal sealed class EngineCompareTracker
{
    private readonly string _engineName;
    private readonly object _sync = new();

    private EngineStatus _status = EngineStatus.Stopped;
    private long _receivedChunks;
    private long _partialUpdates;
    private long _finalUpdates;
    private TimeSpan? _firstPartialLatency;
    private TimeSpan? _lastFinalLatency;
    private int _errorCount;
    private string? _lastMessage;

    public EngineCompareTracker(string engineName)
    {
        _engineName = engineName;
    }

    public void RecordChunk() => Interlocked.Increment(ref _receivedChunks);

    public void RecordStatus(EngineStatus status, string? message)
    {
        lock (_sync)
        {
            _status = status;
            if (message is not null)
            {
                _lastMessage = message;
            }

            if (status == EngineStatus.Faulted)
            {
                _errorCount++;
            }
        }
    }

    public void RecordCaption(CaptionUpdate update, TimeSpan? sessionClockNow)
    {
        bool hasFinal = false;
        bool hasPartial = false;

        foreach (var seg in update.Segments)
        {
            if (seg.SourceState == CaptionState.Final)
            {
                hasFinal = true;
            }
            else if (seg.SourceState == CaptionState.Partial)
            {
                hasPartial = true;
            }
        }

        lock (_sync)
        {
            if (hasPartial)
            {
                _partialUpdates++;
                if (_firstPartialLatency is null && sessionClockNow is { } now)
                {
                    var audioEnd = update.Segments.FirstOrDefault(s => s.AudioEnd is not null)?.AudioEnd;
                    if (audioEnd is { } end)
                    {
                        _firstPartialLatency = now - end;
                    }
                }
            }

            if (hasFinal)
            {
                _finalUpdates++;
                if (sessionClockNow is { } now)
                {
                    var finalLatency = update.FinalLatency(now);
                    if (finalLatency is not null)
                    {
                        _lastFinalLatency = finalLatency;
                    }
                }
            }
        }
    }

    public EngineMetricSnapshot Snapshot(long droppedChunks)
    {
        lock (_sync)
        {
            return new EngineMetricSnapshot(
                _engineName,
                _status,
                Interlocked.Read(ref _receivedChunks),
                droppedChunks,
                _partialUpdates,
                _finalUpdates,
                _firstPartialLatency,
                _lastFinalLatency,
                _errorCount,
                _lastMessage);
        }
    }
}
