using Ali.Core.Audio;
using Ali.Engines.Vad;

namespace Ali.Engines.Tests;

public sealed class VadAudioSegmenterTests
{
    private const int SampleRate = 16000;
    private const int BytesPerSecond = SampleRate * 2;

    [Fact]
    public void ShortBurstBelowMinDuration_IsDiscarded()
    {
        var vad = new EnergyVad();
        var segmenter = new VadAudioSegmenter(vad, new SegmenterOptions
        {
            PreRoll = TimeSpan.FromMilliseconds(300),
            MinSpeechDuration = TimeSpan.FromMilliseconds(500),
            Hangover = TimeSpan.FromMilliseconds(600)
        });

        var emitted = new List<AudioSegment>();
        long seq = 0;
        TimeSpan t = TimeSpan.Zero;

        // 무음 400ms → 짧은 잡음 160ms → 무음 800ms
        PushAudio(segmenter, emitted, ref seq, ref t, ms: 400, amplitude: 0f);
        PushAudio(segmenter, emitted, ref seq, ref t, ms: 160, amplitude: 0.1f);
        PushAudio(segmenter, emitted, ref seq, ref t, ms: 800, amplitude: 0f);

        Assert.Empty(emitted);
    }

    [Fact]
    public void SpeechThenHangover_EmitsFinalWithPreRoll()
    {
        var vad = new EnergyVad();
        var segmenter = new VadAudioSegmenter(vad, new SegmenterOptions
        {
            PreRoll = TimeSpan.FromMilliseconds(320),     // 10프레임
            MinSpeechDuration = TimeSpan.FromMilliseconds(500),
            Hangover = TimeSpan.FromMilliseconds(640),    // 20프레임
            PartialInterval = TimeSpan.FromSeconds(10)    // Partial 미발생
        });

        var emitted = new List<AudioSegment>();
        long seq = 0;
        TimeSpan t = TimeSpan.Zero;

        PushAudio(segmenter, emitted, ref seq, ref t, ms: 640, amplitude: 0f);
        PushAudio(segmenter, emitted, ref seq, ref t, ms: 640, amplitude: 0.1f);
        PushAudio(segmenter, emitted, ref seq, ref t, ms: 640, amplitude: 0f);

        var final = Assert.Single(emitted);
        Assert.Equal(AudioSegmentKind.Final, final.Kind);
        Assert.Equal(1, final.UtteranceSeq);
        // pre-roll(320ms) + speech(640ms) + hangover(640ms) = 1600ms = 51200바이트
        Assert.Equal(MsToBytes(1600), final.Pcm16Data.Length);
        Assert.Equal(TimeSpan.FromMilliseconds(320), final.StartedAt);
    }

    [Fact]
    public void ContinuousSpeech_EmitsPartialAtInterval()
    {
        var vad = new EnergyVad();
        var segmenter = new VadAudioSegmenter(vad, new SegmenterOptions
        {
            PreRoll = TimeSpan.Zero,
            MinSpeechDuration = TimeSpan.FromMilliseconds(500),
            Hangover = TimeSpan.FromMilliseconds(600),
            PartialInterval = TimeSpan.FromMilliseconds(640) // 20프레임
        });

        var emitted = new List<AudioSegment>();
        long seq = 0;
        TimeSpan t = TimeSpan.Zero;

        PushAudio(segmenter, emitted, ref seq, ref t, ms: 1600, amplitude: 0.1f);

        Assert.Equal(2, emitted.Count);
        Assert.All(emitted, s =>
        {
            Assert.Equal(AudioSegmentKind.Partial, s.Kind);
            Assert.Equal(1, s.UtteranceSeq);
        });
        Assert.True(emitted[1].Pcm16Data.Length > emitted[0].Pcm16Data.Length);
    }

    [Fact]
    public void PartialTick_WhenWorkerBusy_IsSkippedNotQueued()
    {
        var vad = new EnergyVad();
        var segmenter = new VadAudioSegmenter(vad, new SegmenterOptions
        {
            PreRoll = TimeSpan.Zero,
            MinSpeechDuration = TimeSpan.FromMilliseconds(320),
            Hangover = TimeSpan.FromMilliseconds(320),
            PartialInterval = TimeSpan.FromMilliseconds(320)
        });

        var emitted = new List<AudioSegment>();
        long seq = 0;
        TimeSpan t = TimeSpan.Zero;

        // busy=true 동안 Partial 틱 2회 모두 건너뜀
        PushAudio(segmenter, emitted, ref seq, ref t, ms: 640, amplitude: 0.1f, partialBusy: true);
        Assert.Empty(emitted);

        // 무음 hangover → Final은 busy여도 건너뛰지 않고 반드시 방출
        PushAudio(segmenter, emitted, ref seq, ref t, ms: 320, amplitude: 0f, partialBusy: true);
        var final = Assert.Single(emitted);
        Assert.Equal(AudioSegmentKind.Final, final.Kind);
    }

    [Fact]
    public void SpeechExceedingMaxDuration_ForceCutsWithOverlapAndIncrementsSeq()
    {
        var vad = new EnergyVad();
        var segmenter = new VadAudioSegmenter(vad, new SegmenterOptions
        {
            PreRoll = TimeSpan.Zero,
            MinSpeechDuration = TimeSpan.FromMilliseconds(320),
            Hangover = TimeSpan.FromMilliseconds(640),
            MaxSegmentDuration = TimeSpan.FromMilliseconds(1280), // 40프레임
            ForcedCutOverlap = TimeSpan.FromMilliseconds(320),    // 10프레임
            PartialInterval = TimeSpan.FromSeconds(10)
        });

        var emitted = new List<AudioSegment>();
        long seq = 0;
        TimeSpan t = TimeSpan.Zero;

        // 1280ms 발화 → 1차 강제 절단 (seq=1)
        PushAudio(segmenter, emitted, ref seq, ref t, ms: 1280, amplitude: 0.1f);
        var first = Assert.Single(emitted);
        Assert.Equal(AudioSegmentKind.Final, first.Kind);
        Assert.Equal(1, first.UtteranceSeq);
        Assert.Equal(MsToBytes(1280), first.Pcm16Data.Length);

        // 추가 320ms 발화 + 640ms 무음 → seq=2 확정, 앞머리에 320ms 오버랩 포함(총 320+320+640 = 1280ms)
        PushAudio(segmenter, emitted, ref seq, ref t, ms: 320, amplitude: 0.1f);
        PushAudio(segmenter, emitted, ref seq, ref t, ms: 640, amplitude: 0f);

        Assert.Equal(2, emitted.Count);
        var second = emitted[1];
        Assert.Equal(AudioSegmentKind.Final, second.Kind);
        Assert.Equal(2, second.UtteranceSeq);
        Assert.Equal(TimeSpan.FromMilliseconds(960), second.StartedAt);
        Assert.Equal(MsToBytes(1280), second.Pcm16Data.Length);
    }

    [Fact]
    public void ArbitraryChunkSizes_AccumulatesFramesAccurately()
    {
        var vad = new EnergyVad();
        var segmenter = new VadAudioSegmenter(vad, new SegmenterOptions
        {
            PreRoll = TimeSpan.Zero,
            MinSpeechDuration = TimeSpan.FromMilliseconds(500),
            Hangover = TimeSpan.FromMilliseconds(640),
            PartialInterval = TimeSpan.FromSeconds(10)
        });

        var emitted = new List<AudioSegment>();
        long seq = 0;
        TimeSpan t = TimeSpan.Zero;

        // 10ms(320B) 단위로 640ms 음성 + 640ms 무음 입력 (32ms 프레임의 비약수)
        PushAudio(segmenter, emitted, ref seq, ref t, ms: 640, amplitude: 0.1f, chunkMs: 10);
        PushAudio(segmenter, emitted, ref seq, ref t, ms: 640, amplitude: 0f, chunkMs: 10);

        var final = Assert.Single(emitted);
        Assert.Equal(AudioSegmentKind.Final, final.Kind);
        Assert.Equal(MsToBytes(1280), final.Pcm16Data.Length);
    }

    [Fact]
    public void Flush_EmitsPendingSpeechAsFinal()
    {
        var vad = new EnergyVad();
        var segmenter = new VadAudioSegmenter(vad, new SegmenterOptions
        {
            PreRoll = TimeSpan.Zero,
            MinSpeechDuration = TimeSpan.FromMilliseconds(500),
            Hangover = TimeSpan.FromMilliseconds(640),
            PartialInterval = TimeSpan.FromSeconds(10)
        });

        var emitted = new List<AudioSegment>();
        long seq = 0;
        TimeSpan t = TimeSpan.Zero;

        PushAudio(segmenter, emitted, ref seq, ref t, ms: 640, amplitude: 0.1f);
        Assert.Empty(emitted);

        var flushed = segmenter.Flush(t);
        Assert.NotNull(flushed);
        Assert.Equal(AudioSegmentKind.Final, flushed.Kind);
        Assert.Equal(1, flushed.UtteranceSeq);
        Assert.Equal(MsToBytes(640), flushed.Pcm16Data.Length);
        Assert.Null(segmenter.Flush(t));
    }

    private static void PushAudio(
        VadAudioSegmenter segmenter,
        List<AudioSegment> sink,
        ref long seq,
        ref TimeSpan cursor,
        int ms,
        float amplitude,
        int chunkMs = 32,
        bool partialBusy = false)
    {
        int totalBytes = MsToBytes(ms);
        int chunkBytes = MsToBytes(chunkMs);
        int remaining = totalBytes;

        while (remaining > 0)
        {
            int take = Math.Min(chunkBytes, remaining);
            byte[] data = amplitude == 0f
                ? new byte[take]
                : EnergyVadTests.CreateConstantLevelFrame(take, amplitude);

            var chunk = new AudioChunk(++seq, cursor, data);
            sink.AddRange(segmenter.Push(chunk, partialBusy));

            cursor += TimeSpan.FromTicks((long)take * TimeSpan.TicksPerSecond / BytesPerSecond);
            remaining -= take;
        }
    }

    private static int MsToBytes(int ms) => ms * BytesPerSecond / 1000;
}
