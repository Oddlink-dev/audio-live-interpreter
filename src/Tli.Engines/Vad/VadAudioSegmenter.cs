using Tli.Core.Audio;

namespace Tli.Engines.Vad;

public enum AudioSegmentKind { Partial, Final }

public sealed record AudioSegment(
    long UtteranceSeq,
    AudioSegmentKind Kind,
    TimeSpan StartedAt,
    TimeSpan EndedAt,
    byte[] Pcm16Data);

public sealed record SegmenterOptions
{
    public int SampleRate { get; init; } = 16000;
    public TimeSpan PreRoll { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan MinSpeechDuration { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan Hangover { get; init; } = TimeSpan.FromMilliseconds(600);
    public TimeSpan MaxSegmentDuration { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan ForcedCutOverlap { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan PartialInterval { get; init; } = TimeSpan.FromMilliseconds(1200);
}

/// <summary>16kHz mono PCM16 스트림을 VAD 기반 발화 구간(Partial/Final)으로 분할한다.</summary>
public sealed class VadAudioSegmenter
{
    private readonly IVoiceActivityDetector _vad;
    private readonly int _frameBytes;
    private readonly int _bytesPerSecond;
    private readonly int _preRollFrames;
    private readonly int _minSpeechBytes;
    private readonly int _hangoverBytes;
    private readonly int _maxSegmentBytes;
    private readonly int _overlapBytes;
    private readonly int _partialIntervalBytes;

    private readonly List<byte> _pending = [];
    private readonly Queue<byte[]> _preRollRing = new();
    private readonly List<byte> _speechBuffer = [];

    private long _utteranceSeq;
    private bool _inUtterance;
    private TimeSpan _utteranceStart;
    private int _activeSpeechBytes;
    private int _silenceRunBytes;
    private int _bytesSinceLastPartial;

    public VadAudioSegmenter(IVoiceActivityDetector vad, SegmenterOptions? options = null)
    {
        _vad = vad ?? throw new ArgumentNullException(nameof(vad));
        var opt = options ?? new SegmenterOptions();

        if (opt.SampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "SampleRate는 0보다 커야 합니다.");
        }

        if (_vad.FrameBytes <= 0 || _vad.FrameBytes % 2 != 0)
        {
            throw new ArgumentException("VAD FrameBytes는 양의 짝수여야 합니다.", nameof(vad));
        }

        if (opt.PreRoll < TimeSpan.Zero || opt.MinSpeechDuration < TimeSpan.Zero ||
            opt.Hangover <= TimeSpan.Zero || opt.PartialInterval <= TimeSpan.Zero ||
            opt.MaxSegmentDuration <= opt.MinSpeechDuration ||
            opt.ForcedCutOverlap < TimeSpan.Zero || opt.ForcedCutOverlap >= opt.MaxSegmentDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "구간 분할기 시간 설정이 유효하지 않습니다.");
        }

        _frameBytes = _vad.FrameBytes;
        _bytesPerSecond = opt.SampleRate * 2;
        double frameSeconds = (double)_frameBytes / _bytesPerSecond;

        _preRollFrames = opt.PreRoll == TimeSpan.Zero
            ? 0
            : (int)Math.Ceiling(opt.PreRoll.TotalSeconds / frameSeconds);
        _minSpeechBytes = DurationToEvenBytes(opt.MinSpeechDuration);
        _hangoverBytes = DurationToEvenBytes(opt.Hangover);
        _maxSegmentBytes = DurationToEvenBytes(opt.MaxSegmentDuration);
        _overlapBytes = DurationToEvenBytes(opt.ForcedCutOverlap);
        _partialIntervalBytes = DurationToEvenBytes(opt.PartialInterval);
    }

    public IReadOnlyList<AudioSegment> Push(AudioChunk chunk, bool partialBusy = false)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        if (chunk.Data.Length == 0)
        {
            return Array.Empty<AudioSegment>();
        }

        _pending.AddRange(chunk.Data);
        if (_pending.Count < _frameBytes)
        {
            return Array.Empty<AudioSegment>();
        }

        List<AudioSegment>? emitted = null;
        TimeSpan chunkEnd = chunk.CapturedAt + BytesToDuration(chunk.Data.Length);
        TimeSpan bufferStart = chunkEnd - BytesToDuration(_pending.Count);
        if (bufferStart < TimeSpan.Zero)
        {
            bufferStart = TimeSpan.Zero;
        }

        int consumed = 0;
        byte[] frame = new byte[_frameBytes];

        while (_pending.Count - consumed >= _frameBytes)
        {
            _pending.CopyTo(consumed, frame, 0, _frameBytes);
            TimeSpan frameStart = bufferStart + BytesToDuration(consumed);
            TimeSpan frameEnd = frameStart + BytesToDuration(_frameBytes);
            consumed += _frameBytes;

            ProcessFrame(frame, frameStart, frameEnd, partialBusy, ref emitted);
        }

        if (consumed > 0)
        {
            _pending.RemoveRange(0, consumed);
        }

        return emitted is null ? Array.Empty<AudioSegment>() : emitted;
    }

    public AudioSegment? Flush(TimeSpan endTime)
    {
        if (!_inUtterance)
        {
            return null;
        }

        AudioSegment? result = null;
        if (_activeSpeechBytes >= _minSpeechBytes && _speechBuffer.Count > 0)
        {
            result = new AudioSegment(
                _utteranceSeq,
                AudioSegmentKind.Final,
                _utteranceStart,
                endTime < _utteranceStart ? _utteranceStart : endTime,
                _speechBuffer.ToArray());
        }

        ClearUtteranceState();
        return result;
    }

    public void Reset()
    {
        _pending.Clear();
        _preRollRing.Clear();
        ClearUtteranceState();
        _vad.Reset();
    }

    private void ProcessFrame(
        byte[] frame,
        TimeSpan frameStart,
        TimeSpan frameEnd,
        bool partialBusy,
        ref List<AudioSegment>? emitted)
    {
        bool isSpeech = _vad.IsSpeech(frame);

        if (!_inUtterance)
        {
            if (!isSpeech)
            {
                EnqueuePreRoll(frame);
                return;
            }

            _inUtterance = true;
            _utteranceSeq++;
            _speechBuffer.Clear();

            int preRollBytes = 0;
            while (_preRollRing.Count > 0)
            {
                byte[] buffered = _preRollRing.Dequeue();
                _speechBuffer.AddRange(buffered);
                preRollBytes += buffered.Length;
            }

            TimeSpan start = frameStart - BytesToDuration(preRollBytes);
            _utteranceStart = start < TimeSpan.Zero ? TimeSpan.Zero : start;
            _speechBuffer.AddRange(frame);
            _activeSpeechBytes = _frameBytes;
            _silenceRunBytes = 0;
            _bytesSinceLastPartial = _frameBytes;
            return;
        }

        _speechBuffer.AddRange(frame);
        _bytesSinceLastPartial += _frameBytes;

        if (isSpeech)
        {
            _activeSpeechBytes += _silenceRunBytes + _frameBytes;
            _silenceRunBytes = 0;
        }
        else
        {
            _silenceRunBytes += _frameBytes;
        }

        if (_silenceRunBytes >= _hangoverBytes)
        {
            if (_activeSpeechBytes >= _minSpeechBytes)
            {
                emitted ??= [];
                emitted.Add(new AudioSegment(
                    _utteranceSeq,
                    AudioSegmentKind.Final,
                    _utteranceStart,
                    frameEnd,
                    _speechBuffer.ToArray()));
            }

            ClearUtteranceState();
            return;
        }

        if (_speechBuffer.Count >= _maxSegmentBytes)
        {
            emitted ??= [];
            emitted.Add(new AudioSegment(
                _utteranceSeq,
                AudioSegmentKind.Final,
                _utteranceStart,
                frameEnd,
                _speechBuffer.ToArray()));

            int overlapCount = Math.Min(_overlapBytes, _speechBuffer.Count);
            byte[] overlap = overlapCount > 0
                ? _speechBuffer.GetRange(_speechBuffer.Count - overlapCount, overlapCount).ToArray()
                : Array.Empty<byte>();

            _utteranceSeq++;
            _speechBuffer.Clear();
            if (overlap.Length > 0)
            {
                _speechBuffer.AddRange(overlap);
            }

            TimeSpan nextStart = frameEnd - BytesToDuration(overlap.Length);
            _utteranceStart = nextStart < TimeSpan.Zero ? TimeSpan.Zero : nextStart;
            _activeSpeechBytes = overlap.Length;
            _silenceRunBytes = 0;
            _bytesSinceLastPartial = 0;
            return;
        }

        // 발화가 멈춰 hangover 무음으로 진입 중일 때는 Partial을 새로 쏘지 않아 직후 Final이 밀리지 않게 한다
        if (_bytesSinceLastPartial >= _partialIntervalBytes && _silenceRunBytes == 0)
        {
            _bytesSinceLastPartial = 0;
            if (!partialBusy && _activeSpeechBytes > 0)
            {
                emitted ??= [];
                emitted.Add(new AudioSegment(
                    _utteranceSeq,
                    AudioSegmentKind.Partial,
                    _utteranceStart,
                    frameEnd,
                    _speechBuffer.ToArray()));
            }
        }
    }

    private void EnqueuePreRoll(byte[] frame)
    {
        if (_preRollFrames == 0)
        {
            return;
        }

        byte[] copy = new byte[frame.Length];
        Buffer.BlockCopy(frame, 0, copy, 0, frame.Length);
        _preRollRing.Enqueue(copy);
        while (_preRollRing.Count > _preRollFrames)
        {
            _preRollRing.Dequeue();
        }
    }

    private void ClearUtteranceState()
    {
        _inUtterance = false;
        _speechBuffer.Clear();
        _activeSpeechBytes = 0;
        _silenceRunBytes = 0;
        _bytesSinceLastPartial = 0;
    }

    private int DurationToEvenBytes(TimeSpan duration)
    {
        int bytes = (int)Math.Round(duration.TotalSeconds * _bytesPerSecond);
        return bytes - (bytes % 2);
    }

    private TimeSpan BytesToDuration(int byteCount)
        => TimeSpan.FromTicks((long)byteCount * TimeSpan.TicksPerSecond / _bytesPerSecond);
}
