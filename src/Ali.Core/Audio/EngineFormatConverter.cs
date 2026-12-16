using System.Runtime.InteropServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Ali.Core.Audio;

/// <summary>실제 캡처 형식을 엔진 입력 형식(16kHz mono PCM16)으로 바꾸는 단일 변환 지점(ADR 0001 #1).</summary>
public sealed class EngineFormatConverter
{
    private const int TargetRate = 16000;

    private readonly WaveFormat _source;
    private readonly bool _passThrough;
    private readonly BufferedWaveProvider _buffer;
    private readonly ISampleProvider _output;

    public static WaveFormat TargetFormat { get; } = new WaveFormat(TargetRate, 16, 1);

    /// <summary>
    /// A3: AudioChunk.CapturedAt은 "청크 시작" 시각이다(공급자들이 CapturedAt + 길이를 청크 끝으로 쓴다).
    /// 캡처 콜백이 데이터를 받은 시각(deliveredAt)은 청크 끝에 해당하므로, 길이만큼 빼서 시작 시각을 만든다. 0 아래로 내려가지 않는다.
    /// 순수 계산이라 캡처 콜백(잠금·대기 금지)에서 불러도 된다.
    /// </summary>
    public static TimeSpan ChunkStart(TimeSpan deliveredAt, int byteCount, WaveFormat format)
    {
        if (format.AverageBytesPerSecond <= 0 || byteCount <= 0) return deliveredAt;

        var start = deliveredAt - TimeSpan.FromSeconds(byteCount / (double)format.AverageBytesPerSecond);
        return start < TimeSpan.Zero ? TimeSpan.Zero : start;
    }

    public EngineFormatConverter(WaveFormat sourceFormat)
    {
        _source = sourceFormat.AsStandardWaveFormat();
        if (!IsSupported(_source))
            throw new NotSupportedException($"지원하지 않는 캡처 형식입니다: {_source}");

        _passThrough = _source.SampleRate == TargetRate && _source.Channels == 1
                       && _source.Encoding == WaveFormatEncoding.Pcm && _source.BitsPerSample == 16;

        _buffer = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(_source.SampleRate, 1), TimeSpan.FromSeconds(2))
        {
            ReadFully = false,
            DiscardOnBufferOverflow = true,
        };
        ISampleProvider samples = _buffer.ToSampleProvider();
        _output = _source.SampleRate == TargetRate ? samples : new WdlResamplingSampleProvider(samples, TargetRate);
    }

    /// <summary>상태를 유지하는 스트리밍 변환. 입력이 짧으면 빈 배열을 반환할 수 있다.</summary>
    public byte[] Convert(ReadOnlySpan<byte> source)
    {
        if (_passThrough) return source.ToArray();

        var mono = ToMonoFloat(source);
        _buffer.AddSamples(MemoryMarshal.AsBytes(mono.AsSpan()));
        return ReadPcm16();
    }

    /// <summary>0..1 피크. 지원하지 않는 형식이면 0이다.</summary>
    public static float Peak(ReadOnlySpan<byte> source, WaveFormat format)
    {
        var std = format.AsStandardWaveFormat();
        if (!IsSupported(std)) return 0f;

        int bytesPerSample = std.BitsPerSample / 8;
        bool isFloat = std.Encoding == WaveFormatEncoding.IeeeFloat;
        float peak = 0f;
        for (int offset = 0; offset + bytesPerSample <= source.Length; offset += bytesPerSample)
        {
            float abs = Math.Abs(ReadSample(source.Slice(offset), isFloat));
            if (abs > peak) peak = abs;
        }
        return Math.Min(peak, 1f);
    }

    private static bool IsSupported(WaveFormat f) =>
        (f.Encoding == WaveFormatEncoding.IeeeFloat && f.BitsPerSample == 32)
        || (f.Encoding == WaveFormatEncoding.Pcm && f.BitsPerSample == 16);

    private static float ReadSample(ReadOnlySpan<byte> sample, bool isFloat) =>
        isFloat ? BitConverter.ToSingle(sample) : BitConverter.ToInt16(sample) / 32768f;

    private float[] ToMonoFloat(ReadOnlySpan<byte> source)
    {
        int channels = _source.Channels;
        int bytesPerSample = _source.BitsPerSample / 8;
        int frameBytes = bytesPerSample * channels;
        bool isFloat = _source.Encoding == WaveFormatEncoding.IeeeFloat;

        int frames = source.Length / frameBytes;
        var mono = new float[frames];
        for (int f = 0; f < frames; f++)
        {
            float sum = 0f;
            for (int c = 0; c < channels; c++)
                sum += ReadSample(source.Slice(f * frameBytes + c * bytesPerSample), isFloat);
            mono[f] = sum / channels;
        }
        return mono;
    }

    private byte[] ReadPcm16()
    {
        var pcm = new List<short>();
        var block = new float[4096];
        int read;
        while ((read = _output.Read(block)) > 0)
        {
            for (int i = 0; i < read; i++)
                pcm.Add(ToPcm16(block[i]));
        }

        var samples = CollectionsMarshal.AsSpan(pcm);
        var bytes = new byte[samples.Length * sizeof(short)];
        MemoryMarshal.AsBytes(samples).CopyTo(bytes);
        return bytes;
    }

    private static short ToPcm16(float value)
    {
        float clamped = Math.Clamp(value, -1f, 1f);
        return (short)Math.Round(clamped * 32767f);
    }
}
