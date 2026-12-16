using Tli.Core.Captions;
using Tli.Engines.Soniox;

namespace Tli.Engines.Tests;

public sealed class SonioxTranscriptAssemblerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NonFinalTokens_AreReplacedEveryMessage()
    {
        var assembler = new SonioxTranscriptAssembler("X1-");

        var u1 = assembler.Process(Msg(Tok("Hel", false, "original", 0, 100)), Now);
        var u2 = assembler.Process(Msg(Tok("Hello", false, "original", 0, 200)), Now);

        Assert.Equal("Hel", Assert.Single(u1).Segments[0].SourceText);
        var seg2 = Assert.Single(u2).Segments[0];
        Assert.Equal("Hello", seg2.SourceText);
        Assert.Equal("X1-S-0001", seg2.SentenceId);
        Assert.Equal(CaptionState.Partial, seg2.SourceState);
        Assert.Equal(TranslationState.Pending, seg2.TranslationState);
        Assert.Null(seg2.TargetText);
    }

    [Fact]
    public void FinalTokens_AccumulateAndPersist()
    {
        var assembler = new SonioxTranscriptAssembler("X1-");

        assembler.Process(Msg(Tok("Hello", true, "original", 0, 200)), Now);
        var u2 = assembler.Process(Msg(Tok(" world", true, "original", 200, 400)), Now);

        var seg = Assert.Single(u2).Segments[0];
        Assert.Equal("Hello world", seg.SourceText);
        Assert.Equal(TimeSpan.Zero, seg.AudioStart);
        Assert.Equal(TimeSpan.FromMilliseconds(400), seg.AudioEnd);
        Assert.Equal("Soniox", seg.EngineName);
    }

    [Fact]
    public void EndToken_FinalizesSentenceAndAdvancesId()
    {
        var assembler = new SonioxTranscriptAssembler("X1-");

        var u1 = assembler.Process(Msg(
            Tok("Hello.", true, "original", 0, 300),
            Tok("안녕하세요.", true, "translation"),
            Tok("<end>", true, "none")), Now);

        var final1 = Assert.Single(u1).Segments[0];
        Assert.Equal("X1-S-0001", final1.SentenceId);
        Assert.Equal("Hello.", final1.SourceText);
        Assert.Equal("안녕하세요.", final1.TargetText);
        Assert.Equal(CaptionState.Final, final1.SourceState);
        Assert.Equal(TranslationState.Final, final1.TranslationState);

        var u2 = assembler.Process(Msg(Tok("Next", false, "original", 500, 700)), Now);
        Assert.Equal("X1-S-0002", Assert.Single(u2).Segments[0].SentenceId);
    }

    [Fact]
    public void TrailingTranslationAfterEnd_UpdatesPreviousClosedSentence()
    {
        var assembler = new SonioxTranscriptAssembler("X1-");

        // <end> 시점에 번역이 아직 안 옴 → Source Final, Translation Pending
        var u1 = assembler.Process(Msg(
            Tok("We need to verify.", true, "original", 100, 500),
            Tok("<end>", true, "none")), Now);

        var closed = Assert.Single(u1).Segments[0];
        Assert.Equal("X1-S-0001", closed.SentenceId);
        Assert.Equal(CaptionState.Final, closed.SourceState);
        Assert.Equal(TranslationState.Pending, closed.TranslationState);
        Assert.Null(closed.TargetText);

        // 직후 번역 토큰 후행 도착 → 이전 문장 ID(X1-S-0001)를 Translation Final로 보강
        var u2 = assembler.Process(Msg(Tok("확인해야 합니다.", true, "translation")), Now);
        var enriched = Assert.Single(u2).Segments[0];
        Assert.Equal("X1-S-0001", enriched.SentenceId);
        Assert.Equal("We need to verify.", enriched.SourceText);
        Assert.Equal("확인해야 합니다.", enriched.TargetText);
        Assert.Equal(CaptionState.Final, enriched.SourceState);
        Assert.Equal(TranslationState.Final, enriched.TranslationState);
    }

    [Fact]
    public void LongUtteranceWithoutEnd_SplitsOnlyWhenBothSidesEndWithPunctuation()
    {
        var assembler = new SonioxTranscriptAssembler("X1-", softSplitCharLimit: 40);
        string longSentence = new string('a', 42) + ".";

        // 원문만 종결부호 있고 번역은 아직 미완결 → 분할하지 않음
        var u1 = assembler.Process(Msg(
            Tok(longSentence, true, "original", 0, 1000),
            Tok("아직 번역 중", true, "translation")), Now);
        Assert.Equal(CaptionState.Partial, Assert.Single(u1).Segments[0].SourceState);

        // 번역도 종결부호로 완료 → 보수적 분할로 Final 확정 + 다음 ID 준비
        var u2 = assembler.Process(Msg(Tok("입니다.", true, "translation")), Now);
        var seg = Assert.Single(u2).Segments[0];
        Assert.Equal("X1-S-0001", seg.SentenceId);
        Assert.Equal(CaptionState.Final, seg.SourceState);
        Assert.Equal(TranslationState.Final, seg.TranslationState);

        var u3 = assembler.Process(Msg(Tok("Second", false, "original", 1100, 1200)), Now);
        Assert.Equal("X1-S-0002", Assert.Single(u3).Segments[0].SentenceId);
    }

    [Fact]
    public void FlushActive_MarksOpenSentenceAndPendingTranslationAsInterrupted()
    {
        var assembler = new SonioxTranscriptAssembler("X1-");
        assembler.Process(Msg(Tok("Unfinished", true, "original", 0, 200)), Now);

        var flushed = assembler.FlushActive(Now);
        Assert.NotNull(flushed);
        var seg = Assert.Single(flushed.Segments);
        Assert.Equal("X1-S-0001", seg.SentenceId);
        Assert.Equal(CaptionState.Interrupted, seg.SourceState);
        Assert.Equal(TranslationState.Interrupted, seg.TranslationState);
        Assert.Null(seg.TargetText);
        Assert.Null(assembler.FlushActive(Now));
    }

    [Fact]
    public void FlushActive_AlsoInterruptsPreviousClosedSentenceWithPendingTranslation()
    {
        var assembler = new SonioxTranscriptAssembler("X1-");
        assembler.Process(Msg(
            Tok("Done source.", true, "original", 0, 200),
            Tok("<end>", true, "none")), Now);

        var flushed = assembler.FlushActive(Now);
        Assert.NotNull(flushed);
        var seg = Assert.Single(flushed.Segments);
        Assert.Equal("X1-S-0001", seg.SentenceId);
        Assert.Equal(CaptionState.Final, seg.SourceState);
        Assert.Equal(TranslationState.Interrupted, seg.TranslationState);
        Assert.Null(seg.TargetText);
    }

    [Fact]
    public void FinishedMessage_FinalizesOpenSentence()
    {
        var assembler = new SonioxTranscriptAssembler("X1-");
        assembler.Process(Msg(
            Tok("Closing", true, "original", 0, 200),
            Tok("마무리", true, "translation")), Now);

        var finishedMsg = new SonioxServerMessage(Array.Empty<SonioxToken>(), true, null, null, null, null, null, null);
        var updates = assembler.Process(finishedMsg, Now);

        var seg = Assert.Single(Assert.Single(updates).Segments);
        Assert.Equal(CaptionState.Final, seg.SourceState);
        Assert.Equal(TranslationState.Final, seg.TranslationState);
        Assert.Equal("마무리", seg.TargetText);
    }

    [Fact]
    public void TokenOrder_OriginalAndTranslationInterleaved_StaysAlignedInSameId()
    {
        var assembler = new SonioxTranscriptAssembler("X1-");

        var updates = assembler.Process(Msg(
            Tok("Good", true, "original", 0, 100),
            Tok("좋은", true, "translation"),
            Tok(" morning", false, "original", 100, 250),
            Tok(" 아침", false, "translation")), Now, audioOrigin: TimeSpan.FromSeconds(10));

        var seg = Assert.Single(updates).Segments[0];
        Assert.Equal("X1-S-0001", seg.SentenceId);
        Assert.Equal("Good morning", seg.SourceText);
        Assert.Equal("좋은 아침", seg.TargetText);
        Assert.Equal(CaptionState.Partial, seg.SourceState);
        Assert.Equal(TranslationState.Partial, seg.TranslationState);
        Assert.Equal(TimeSpan.FromSeconds(10), seg.AudioStart);
        Assert.Equal(TimeSpan.FromMilliseconds(10250), seg.AudioEnd);
    }

    private static SonioxToken Tok(
        string text,
        bool isFinal,
        string status,
        int? startMs = null,
        int? endMs = null)
        => new(text, isFinal, status, null, null, startMs, endMs);

    private static SonioxServerMessage Msg(params SonioxToken[] tokens)
        => new(tokens, false, null, null, null, null, null, null);
}
