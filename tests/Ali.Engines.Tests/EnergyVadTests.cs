using System.Buffers.Binary;
using Ali.Engines.Vad;

namespace Ali.Engines.Tests;

public sealed class EnergyVadTests
{
    [Fact]
    public void SilenceFrame_ReturnsFalse()
    {
        var vad = new EnergyVad();
        byte[] silence = new byte[vad.FrameBytes];

        Assert.False(vad.IsSpeech(silence));
    }

    [Fact]
    public void LoudToneFrame_ReturnsTrue()
    {
        var vad = new EnergyVad();
        byte[] loud = CreateConstantLevelFrame(vad.FrameBytes, amplitude: 0.1f);

        Assert.True(vad.IsSpeech(loud));
    }

    [Fact]
    public void Hysteresis_BetweenContinueAndStart_StaysActiveOnlyAfterStart()
    {
        var vad = new EnergyVad(new EnergyVadOptions
        {
            FrameSamples = 512,
            StartRmsThreshold = 0.02f,
            ContinueRmsThreshold = 0.01f
        });

        byte[] mid = CreateConstantLevelFrame(vad.FrameBytes, amplitude: 0.015f);
        byte[] loud = CreateConstantLevelFrame(vad.FrameBytes, amplitude: 0.03f);
        byte[] quiet = CreateConstantLevelFrame(vad.FrameBytes, amplitude: 0.005f);

        Assert.False(vad.IsSpeech(mid));   // 시작 임계값(0.02) 미달
        Assert.True(vad.IsSpeech(loud));   // 발화 진입
        Assert.True(vad.IsSpeech(mid));    // 유지 임계값(0.01) 이상 → 발화 유지
        Assert.False(vad.IsSpeech(quiet)); // 유지 임계값 미달 → 발화 종료
        Assert.False(vad.IsSpeech(mid));   // 다시 시작 임계값 필요
    }

    [Fact]
    public void Reset_ClearsActiveSpeechState()
    {
        var vad = new EnergyVad(new EnergyVadOptions
        {
            FrameSamples = 512,
            StartRmsThreshold = 0.02f,
            ContinueRmsThreshold = 0.01f
        });

        byte[] loud = CreateConstantLevelFrame(vad.FrameBytes, amplitude: 0.03f);
        byte[] mid = CreateConstantLevelFrame(vad.FrameBytes, amplitude: 0.015f);

        Assert.True(vad.IsSpeech(loud));
        vad.Reset();
        Assert.False(vad.IsSpeech(mid));
    }

    internal static byte[] CreateConstantLevelFrame(int byteCount, float amplitude)
    {
        byte[] buffer = new byte[byteCount];
        short value = (short)Math.Clamp(Math.Round(amplitude * 32767f), short.MinValue, short.MaxValue);
        for (int i = 0; i < byteCount; i += 2)
        {
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(i, 2), value);
        }

        return buffer;
    }
}
