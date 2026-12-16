using System.Buffers.Binary;

namespace Tli.Engines.Vad;

/// <summary>16kHz mono PCM16 LE 1프레임 단위 음성 활동 감지기.</summary>
public interface IVoiceActivityDetector
{
    int FrameBytes { get; }
    bool IsSpeech(ReadOnlySpan<byte> pcm16Frame);
    void Reset();
}

public sealed record EnergyVadOptions
{
    public int FrameSamples { get; init; } = 512;            // 32ms @ 16kHz
    public float StartRmsThreshold { get; init; } = 0.015f;  // 발화 시작 임계값 (상한)
    public float ContinueRmsThreshold { get; init; } = 0.008f; // 발화 유지 임계값 (하한)
}

/// <summary>RMS 에너지 + 히스테리시스 기반 1차 VAD 구현.</summary>
public sealed class EnergyVad : IVoiceActivityDetector
{
    private readonly int _frameSamples;
    private readonly float _startThreshold;
    private readonly float _continueThreshold;
    private bool _inSpeech;

    public EnergyVad(EnergyVadOptions? options = null)
    {
        var opt = options ?? new EnergyVadOptions();
        if (opt.FrameSamples <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "FrameSamples는 0보다 커야 합니다.");
        }

        if (opt.ContinueRmsThreshold < 0f || opt.StartRmsThreshold < opt.ContinueRmsThreshold)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "StartRmsThreshold >= ContinueRmsThreshold >= 0 이어야 합니다.");
        }

        _frameSamples = opt.FrameSamples;
        _startThreshold = opt.StartRmsThreshold;
        _continueThreshold = opt.ContinueRmsThreshold;
        FrameBytes = _frameSamples * 2;
    }

    public int FrameBytes { get; }

    public bool IsSpeech(ReadOnlySpan<byte> pcm16Frame)
    {
        if (pcm16Frame.Length != FrameBytes)
        {
            throw new ArgumentException($"프레임 길이는 {FrameBytes}바이트여야 합니다.", nameof(pcm16Frame));
        }

        double sumSq = 0.0;
        for (int i = 0; i < FrameBytes; i += 2)
        {
            short sample = BinaryPrimitives.ReadInt16LittleEndian(pcm16Frame.Slice(i, 2));
            double normalized = sample / 32768.0;
            sumSq += normalized * normalized;
        }

        float rms = (float)Math.Sqrt(sumSq / _frameSamples);
        _inSpeech = _inSpeech ? rms >= _continueThreshold : rms >= _startThreshold;
        return _inSpeech;
    }

    public void Reset() => _inSpeech = false;
}
