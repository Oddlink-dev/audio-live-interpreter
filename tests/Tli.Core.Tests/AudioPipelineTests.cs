using NAudio.Wave;
using Tli.Core.Audio;

namespace Tli.Core.Tests;

public class AudioPipelineTests
{
    [Fact]
    public async Task Queue_Overflow_DropsOldestAndCounts()
    {
        var queue = new BoundedAudioQueue(3);
        for (long i = 1; i <= 5; i++)
            Assert.True(queue.TryWrite(Chunk(i)));
        queue.Complete();

        Assert.Equal(2, queue.DroppedCount);

        var sequences = new List<long>();
        await foreach (var chunk in queue.ReadAllAsync(CancellationToken.None))
            sequences.Add(chunk.Sequence);
        Assert.Equal(new long[] { 3, 4, 5 }, sequences);
    }

    [Fact]
    public void Queue_TryWrite_DoesNotBlockWhenFull()
    {
        var queue = new BoundedAudioQueue(3);

        var write = Task.Run(() =>
        {
            for (long i = 0; i < 1000; i++)
                queue.TryWrite(Chunk(i));
        });

        Assert.True(write.Wait(TimeSpan.FromSeconds(5)), "가득 찬 큐에 쓰기가 대기 없이 끝나야 한다");
        Assert.Equal(997, queue.DroppedCount);
    }

    [Fact]
    public void Converter_48kStereoFloat_To16kMonoPcm16_Length()
    {
        var converter = new EngineFormatConverter(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2));

        int samples = 0;
        for (int i = 0; i < 100; i++)
            samples += converter.Convert(FloatStereoBytes(480, 0f, 0f)).Length / 2;

        Assert.InRange(samples, 15200, 16000);
    }

    [Fact]
    public void Converter_Downmix_AveragesChannels()
    {
        var converter = new EngineFormatConverter(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2));

        // L=1.0, R=0.0 → 평균 0.5. L만 또는 R만 복사하면 32767 또는 0이 되어 실패한다.
        var output = new List<short>();
        for (int i = 0; i < 100; i++)
            output.AddRange(ToShorts(converter.Convert(FloatStereoBytes(480, 1.0f, 0.0f))));

        var afterWarmUp = output.Skip(output.Count - 8000);
        Assert.All(afterWarmUp, s => Assert.InRange((double)s, 16384 * 0.95, 16384 * 1.05));
    }

    [Fact]
    public void Converter_Downmix_ThreeChannels_AveragesAllChannels()
    {
        var converter = new EngineFormatConverter(WaveFormat.CreateIeeeFloatWaveFormat(48000, 3));

        // (0.9 + 0.3 - 0.3) / 3 = 0.3 → 약 9830
        var output = new List<short>();
        for (int i = 0; i < 100; i++)
            output.AddRange(ToShorts(converter.Convert(InterleavedFloatBytes(480, 3, 0.9f, 0.3f, -0.3f))));

        var afterWarmUp = output.Skip(output.Count - 8000);
        Assert.All(afterWarmUp, s => Assert.InRange((double)s, 9830 * 0.95, 9830 * 1.05));
    }

    [Fact]
    public void Converter_16kMonoPcm16_PassThrough()
    {
        var converter = new EngineFormatConverter(EngineFormatConverter.TargetFormat);
        byte[] input = { 1, 2, 3, 4, 5, 6 };

        Assert.Equal(input, converter.Convert(input));
    }

    [Fact]
    public void Converter_ExtensibleFloat_Accepted()
    {
        var format = new WaveFormatExtensible(48000, 32, 2, useIeeeFloat: true, validBitsPerSample: 32, channelMask: 3);
        var converter = new EngineFormatConverter(format);

        var output = converter.Convert(FloatStereoBytes(4800, 0.5f, 0.5f));

        Assert.NotEmpty(output);
    }

    [Fact]
    public void Converter_UnsupportedFormat_Throws()
    {
        Assert.Throws<NotSupportedException>(() => new EngineFormatConverter(new WaveFormat(48000, 24, 2)));
    }

    [Fact]
    public void Peak_FloatAndPcm16()
    {
        var floats = BitConverter.GetBytes(0.25f).Concat(BitConverter.GetBytes(-0.75f)).ToArray();
        var floatPeak = EngineFormatConverter.Peak(floats, WaveFormat.CreateIeeeFloatWaveFormat(48000, 1));
        Assert.InRange(floatPeak, 0.7499f, 0.7501f);

        var pcm = BitConverter.GetBytes((short)16384).Concat(BitConverter.GetBytes((short)-8192)).ToArray();
        var pcmPeak = EngineFormatConverter.Peak(pcm, new WaveFormat(16000, 16, 1));
        Assert.InRange(pcmPeak, 0.4999f, 0.5001f);
    }

    private static AudioChunk Chunk(long sequence) => new(sequence, TimeSpan.Zero, new byte[] { (byte)sequence });

    private static byte[] FloatStereoBytes(int frames, float left, float right)
    {
        var bytes = new byte[frames * 2 * sizeof(float)];
        for (int f = 0; f < frames; f++)
        {
            BitConverter.TryWriteBytes(bytes.AsSpan(f * 8), left);
            BitConverter.TryWriteBytes(bytes.AsSpan(f * 8 + 4), right);
        }
        return bytes;
    }

    private static byte[] InterleavedFloatBytes(int frames, int channels, params float[] values)
    {
        var bytes = new byte[frames * channels * sizeof(float)];
        for (int f = 0; f < frames; f++)
        {
            for (int c = 0; c < channels; c++)
                BitConverter.TryWriteBytes(bytes.AsSpan((f * channels + c) * sizeof(float)), values[c]);
        }
        return bytes;
    }

    private static short[] ToShorts(byte[] bytes)
    {
        var shorts = new short[bytes.Length / 2];
        for (int i = 0; i < shorts.Length; i++)
            shorts[i] = BitConverter.ToInt16(bytes, i * 2);
        return shorts;
    }
}
