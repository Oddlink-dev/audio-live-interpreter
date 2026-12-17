using Ali.Core.Audio;
using Ali.Core.Captions;
using Ali.Core.Display;
using Ali.Core.Engines;
using Ali.Core.Settings;

namespace Ali.Core.Tests;

public class IntegrationLogicTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private static CaptionSegment Seg(string id, string? engine, CaptionState state = CaptionState.Partial, string text = "t") => new()
    {
        SentenceId = id,
        SourceText = text,
        SourceState = state,
        UpdatedAt = T0,
        EngineName = engine,
    };

    // ---- EnginePreflight (FR-023) ----
    [Theory]
    [InlineData("fake")]
    public void Preflight_OtherEngines_AlwaysStartable(string engineId)
    {
        var result = EnginePreflight.Evaluate(
            engineId,
            () => throw new InvalidOperationException("호출되면 안 됨"),
            null,
            _ => false,
            hasRemoteToken: () => throw new InvalidOperationException("호출되면 안 됨"));

        Assert.True(result.CanStart);
        Assert.Empty(result.Notices);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Preflight_Cohere_DependsOnRemoteToken(bool hasToken)
    {
        var result = EnginePreflight.Evaluate(
            EngineIds.Cohere,
            () => throw new InvalidOperationException("호출되면 안 됨"),
            null,
            _ => throw new InvalidOperationException("호출되면 안 됨"),
            hasRemoteToken: () => hasToken);

        Assert.Equal(hasToken, result.CanStart);
        if (hasToken)
        {
            Assert.Empty(result.Notices);
        }
        else
        {
            Assert.Equal([EnginePreflight.MissingRemoteToken], result.Notices);
        }
    }

    [Fact]
    public void Preflight_Soniox_MissingKey_BlocksWithFixedNotice()
    {
        var result = EnginePreflight.Evaluate(EngineIds.Soniox, () => false, null, _ => false);

        Assert.False(result.CanStart);
        Assert.Equal(["Soniox API 키가 없습니다 — [설정]에서 입력하세요"], result.Notices);
    }

    [Fact]
    public void Preflight_Soniox_KeyPresent_Starts_WithoutCheckingWhisperModel()
    {
        var result = EnginePreflight.Evaluate(EngineIds.Soniox, () => true, null, _ => throw new InvalidOperationException());

        Assert.True(result.CanStart);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(@"C:\models\missing.bin", false)]
    [InlineData(@"C:\models\ggml.bin", true)]
    public void Preflight_Whisper_RequiresExistingFile(string? path, bool exists)
    {
        var result = EnginePreflight.Evaluate(EngineIds.Whisper, () => throw new InvalidOperationException(), path,
            p => exists && p == @"C:\models\ggml.bin");

        Assert.Equal(exists, result.CanStart);
        Assert.Equal(exists ? 0 : 1, result.Notices.Count);
        if (!exists) Assert.Equal("Whisper 모델 파일이 없습니다 — [설정]에서 선택하세요", result.Notices[0]);
    }

    [Fact]
    public void Preflight_Compare_OneMissing_StartsWithNotice_BothMissing_Blocks()
    {
        var oneMissing = EnginePreflight.Evaluate(EngineIds.Compare, () => false, @"C:\m.bin", _ => true);
        var bothMissing = EnginePreflight.Evaluate(EngineIds.Compare, () => false, null, _ => false);

        Assert.True(oneMissing.CanStart);
        Assert.Equal([EnginePreflight.MissingSonioxKey], oneMissing.Notices);
        Assert.False(bothMissing.CanStart);
        Assert.Equal([EnginePreflight.MissingSonioxKey, EnginePreflight.MissingWhisperModel], bothMissing.Notices);
    }

    // ---- 외부 전송 표시 (FR-021, PRD 08) ----
    [Theory]
    [InlineData("soniox", "외부 전송: Soniox")]
    [InlineData("compare", "외부 전송: Soniox")]
    [InlineData("whisper", "외부 전송: 없음")]
    [InlineData("fake", "외부 전송: 없음")]
    [InlineData(null, "외부 전송: 없음")]
    public void Transmission_Text_ByActiveEngine(string? engineId, string expected) =>
        Assert.Equal(expected, EngineTransmission.StatusText(engineId));

    // ---- 비교 모드 라우팅 (FR-012, AC-05) ----
    [Fact]
    public void Router_SplitsByEngineName_AndKeepsIndependentLists()
    {
        var router = new CompareCaptionRouter();
        router.SetEngines("Soniox", "Whisper");

        router.Apply(CaptionUpdate.Upsert(Seg("s1", "Soniox"), Seg("w1", "Whisper")));
        router.Apply(CaptionUpdate.Upsert(Seg("s1", "Soniox", CaptionState.Final, "확정")));

        Assert.Single(router.Left.Rows);
        Assert.Single(router.Right.Rows);
        Assert.Equal(CaptionState.Final, router.Left.Rows[0].SourceState);
        Assert.Equal(CaptionState.Partial, router.Right.Rows[0].SourceState);
    }

    [Fact]
    public void Router_UnknownOrMissingEngineName_IsDropped()
    {
        var router = new CompareCaptionRouter();
        router.SetEngines("Soniox", "Whisper");

        var changed = router.Apply(CaptionUpdate.Upsert(Seg("x", null), Seg("y", "Other")));

        Assert.False(changed);
        Assert.Empty(router.Left.Rows);
        Assert.Empty(router.Right.Rows);
    }

    [Fact]
    public void Router_Replace_AppliesOnlyToSegmentsSide()
    {
        var router = new CompareCaptionRouter();
        router.SetEngines("Soniox", "Whisper");
        router.Apply(CaptionUpdate.Upsert(Seg("a", "Soniox"), Seg("b", "Soniox"), Seg("w", "Whisper")));

        router.Apply(CaptionUpdate.Replace(["a", "b"], Seg("ab", "Soniox", CaptionState.Final)));

        Assert.Equal(["ab"], router.Left.Rows.Select(r => r.SentenceId));
        Assert.Equal(["w"], router.Right.Rows.Select(r => r.SentenceId));
    }

    [Fact]
    public void Router_NotConfigured_Throws() =>
        Assert.Throws<InvalidOperationException>(() => new CompareCaptionRouter().Apply(CaptionUpdate.Upsert(Seg("a", "Soniox"))));

    [Fact]
    public void Router_FinalizeOpenRows_InterruptsBothSides()
    {
        var router = new CompareCaptionRouter();
        router.SetEngines("Soniox", "Whisper");
        router.Apply(CaptionUpdate.Upsert(Seg("a", "Soniox"), Seg("w", "Whisper")));

        Assert.Equal(2, router.FinalizeOpenRows());
        Assert.Equal(CaptionState.Interrupted, router.Left.Rows[0].SourceState);
        Assert.Equal(CaptionState.Interrupted, router.Right.Rows[0].SourceState);
    }

    [Fact]
    public void CompareLabel_HasEngineTimeAndPartialFinalLabel()
    {
        var store = new CaptionStore();
        store.Apply(CaptionUpdate.Upsert(Seg("a", "Whisper")));
        var row = store.Rows[0];
        var time = T0.ToLocalTime().ToString("HH:mm:ss");

        Assert.Equal($"Whisper · {time} · 부분", row.CompareLabel);

        store.Apply(CaptionUpdate.Upsert(Seg("a", "Whisper", CaptionState.Final)));
        Assert.Equal($"Whisper · {time} · 확정", row.CompareLabel);
    }

    [Fact]
    public void WhisperOnlyRow_ShowsTranslationNotProvidedLabel()
    {
        var store = new CaptionStore();
        store.Apply(CaptionUpdate.Upsert(Seg("a", "Whisper", CaptionState.Final)));

        Assert.Equal("번역 미제공", store.Rows[0].TargetLabel);   // FR-011
    }

    // ---- 상태줄 표기 ----
    [Fact]
    public void Latency_NullIsUnmeasured_ValueHasOneDecimal()
    {
        Assert.Equal("미측정", StatusBarText.Latency(null));
        Assert.Equal("1.2초", StatusBarText.Latency(TimeSpan.FromMilliseconds(1234)));
    }

    // A3: 음수(도착이 오디오 끝보다 이르게 측정됨)나 0 근처 음수가 "-0.0초"로 보이면 안 된다.
    [Theory]
    [InlineData(-1, "0.0초")]
    [InlineData(-40, "0.0초")]
    [InlineData(-4999, "0.0초")]
    [InlineData(0, "0.0초")]
    [InlineData(40, "0.0초")]
    [InlineData(1234, "1.2초")]
    public void Latency_NegativeAndNearZero_NeverShowsMinusSign(int milliseconds, string expected) =>
        Assert.Equal(expected, StatusBarText.Latency(TimeSpan.FromMilliseconds(milliseconds)));

    [Fact]
    public void ChunkStart_SubtractsChunkDuration_AndClampsAtZero()
    {
        var format = new NAudio.Wave.WaveFormat(48000, 16, 2);   // 192000 B/s
        Assert.Equal(TimeSpan.FromMilliseconds(990), EngineFormatConverter.ChunkStart(TimeSpan.FromSeconds(1), 1920, format));   // 10ms 청크
        Assert.Equal(TimeSpan.Zero, EngineFormatConverter.ChunkStart(TimeSpan.FromMilliseconds(5), 1920, format));
        Assert.Equal(TimeSpan.FromSeconds(1), EngineFormatConverter.ChunkStart(TimeSpan.FromSeconds(1), 0, format));
    }

    [Fact]
    public void ProcessCpuMeter_FirstSampleNull_ThenNormalizedByCores()
    {
        var cpu = TimeSpan.Zero;
        var wall = TimeSpan.Zero;
        var meter = new ProcessCpuMeter(() => cpu, () => wall, processorCount: 4);

        Assert.Null(meter.Sample());

        cpu += TimeSpan.FromSeconds(2);
        wall += TimeSpan.FromSeconds(1);
        Assert.Equal(50.0, meter.Sample()!.Value, 6);   // 1초 동안 코어 2개분 / 4코어
    }

    [Fact]
    public void ProcessCpuMeter_NoWallProgress_ReturnsNull_AndClampsTo100()
    {
        var cpu = TimeSpan.Zero;
        var wall = TimeSpan.Zero;
        var meter = new ProcessCpuMeter(() => cpu, () => wall, processorCount: 1);
        meter.Sample();

        Assert.Null(meter.Sample());

        cpu += TimeSpan.FromSeconds(5);
        wall += TimeSpan.FromSeconds(1);
        Assert.Equal(100.0, meter.Sample());
    }

    // ---- 설정 입력 ----
    [Theory]
    [InlineData("en", true, "en")]
    [InlineData(" KO ", true, "ko")]
    [InlineData("", true, "")]
    [InlineData(null, true, "")]
    [InlineData("pt-BR", true, "pt-br")]
    [InlineData("english", false, "english")]
    [InlineData("e", false, "e")]
    public void LanguageHint_Normalizes(string? input, bool ok, string expected)
    {
        Assert.Equal(ok, SettingsInput.TryNormalizeLanguageHint(input, out var value));
        Assert.Equal(expected, value);
    }

    [Theory]
    [InlineData("", true, "stt-rt-v6")]
    [InlineData("  stt-rt-v7 ", true, "stt-rt-v7")]
    [InlineData("bad model!", false, "bad model!")]
    public void ModelName_Normalizes(string input, bool ok, string expected)
    {
        Assert.Equal(ok, SettingsInput.TryNormalizeModelName(input, out var value));
        Assert.Equal(expected, value);
    }

    [Fact]
    public void NormalizePath_TrimsQuotes_EmptyIsNull()
    {
        Assert.Null(SettingsInput.NormalizePath("  "));
        Assert.Equal(@"C:\m\a.bin", SettingsInput.NormalizePath("  \"C:\\m\\a.bin\" "));
    }

    [Fact]
    public void EngineState_Labels()
    {
        Assert.Equal("재연결 중", StatusBarText.EngineState(EngineStatus.Reconnecting));
        Assert.Equal("중지", StatusBarText.EngineState(EngineStatus.Stopped));
    }
}
