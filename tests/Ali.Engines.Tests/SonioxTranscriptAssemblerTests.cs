using Ali.Core.Captions;
using Ali.Engines.Soniox;

namespace Ali.Engines.Tests;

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

    [Fact]
    public void SourceLanguage_NonFinalRetransmissions_DoNotOverrideFinalMajority()
    {
        var assembler = new SonioxTranscriptAssembler("X1-");

        // 확정 토큰 1개가 "ko"를 기록한 뒤, 비확정 토큰이 여러 메시지에 걸쳐 "en"을 반복 재전송해도 확정 언어 "ko"가 우선된다
        var u1 = assembler.Process(Msg(Tok("안녕", true, "original", 0, 100, language: "ko")), Now);
        Assert.Equal("ko", Assert.Single(u1).Segments[0].SourceLanguage);

        for (int i = 0; i < 4; i++)
        {
            var u = assembler.Process(Msg(
                Tok(" hel", false, "original", 100, 200, language: "en"),
                Tok("lo", false, "original", 200, 300, language: "en")), Now);
            Assert.Equal("ko", Assert.Single(u).Segments[0].SourceLanguage);
        }

        // 이후 확정 토큰도 1개뿐인 "en"이 추가되더라도, 과거 비확정 재전송이 누적되지 않았으므로 기존 확정 "ko"와 동률 우선이 유지된다
        var uFinalTie = assembler.Process(Msg(Tok(" world", true, "original", 100, 300, language: "en")), Now);
        Assert.Equal("ko", Assert.Single(uFinalTie).Segments[0].SourceLanguage);
    }

    [Fact]
    public void SourceLanguage_NonFinalCounts_ResetPerProcessMessage()
    {
        var assembler = new SonioxTranscriptAssembler("X1-");

        var u1 = assembler.Process(Msg(
            Tok("hel", false, "original", 0, 100, language: "en"),
            Tok("lo", false, "original", 100, 200, language: "en")), Now);
        Assert.Equal("en", Assert.Single(u1).Segments[0].SourceLanguage);

        // 다음 메시지에서 비확정 토큰이 새 언어로 교체되면 이전 메시지의 비확정 카운트가 남지 않는다
        var u2 = assembler.Process(Msg(Tok("こんにちは", false, "original", 0, 200, language: "ja")), Now);
        Assert.Equal("ja", Assert.Single(u2).Segments[0].SourceLanguage);
    }

    [Fact]
    public void SourceLanguage_NormalizesCaseAndWhitespace_AndExcludesUnd()
    {
        var assembler = new SonioxTranscriptAssembler("X1-");

        var u1 = assembler.Process(Msg(
            Tok("a", false, "original", 0, 50, language: "und"),
            Tok("b", false, "original", 50, 100, language: " UND "),
            Tok("c", true, "original", 100, 150, language: " EN ")), Now);
        Assert.Equal("en", Assert.Single(u1).Segments[0].SourceLanguage);

        // 확정 "und" 2개가 추가되어도 "und"는 무시되어 "en"이 유지된다
        var u2 = assembler.Process(Msg(
            Tok("d", true, "original", 150, 200, language: "und"),
            Tok("e", true, "original", 200, 250, language: " UND ")), Now);
        Assert.Equal("en", Assert.Single(u2).Segments[0].SourceLanguage);

        // 새 문장에서 "und"·공백만 오면 null
        assembler.Process(Msg(Tok("<end>", true, "none")), Now);
        var u3 = assembler.Process(Msg(
            Tok("?", false, "original", 300, 350, language: "und"),
            Tok("!", false, "original", 350, 400, language: "   ")), Now);
        Assert.Null(Assert.Single(u3).Segments[0].SourceLanguage);
    }

    [Fact]
    public void SourceLanguage_TranslationTokenSourceLanguage_ActsStrictlyAsFallback()
    {
        // 1) 원문 언어가 있으면 번역 토큰의 SourceLanguage가 덮어쓰지 않는다 (비확정 원문 > 확정 번역 폴백 포함)
        var assembler = new SonioxTranscriptAssembler("X1-");
        var uWithOrig = assembler.Process(Msg(
            Tok("안녕", false, "original", 0, 100, language: "ko"),
            Tok("Hello", true, "translation", sourceLanguage: "en")), Now);
        Assert.Equal("ko", Assert.Single(uWithOrig).Segments[0].SourceLanguage);

        // 2) 활성 문장의 원문 언어가 없으면 번역 토큰의 SourceLanguage를 정규화해 폴백 보강하고 비확정 폴백은 메시지마다 초기화한다
        var assemblerFallbackActive = new SonioxTranscriptAssembler("X2-");
        var uNonFinalFallback1 = assemblerFallbackActive.Process(Msg(
            Tok("Hello", true, "original", 0, 100, language: null),
            Tok("안", false, "translation", sourceLanguage: "fr")), Now);
        Assert.Equal("fr", Assert.Single(uNonFinalFallback1).Segments[0].SourceLanguage);

        var uFallbackActive = assemblerFallbackActive.Process(Msg(
            Tok("안녕", true, "translation", sourceLanguage: " EN ")), Now);
        Assert.Equal("en", Assert.Single(uFallbackActive).Segments[0].SourceLanguage);

        // 3) <end> 직후 후행 번역 도착 시, 직전 종결 원문 언어가 없었을 때만 보강한다
        var assemblerFallbackClosed = new SonioxTranscriptAssembler("X3-");
        var uClosed = assemblerFallbackClosed.Process(Msg(
            Tok("Hello.", true, "original", 0, 100, language: "und"),
            Tok("<end>", true, "none")), Now);
        Assert.Null(Assert.Single(uClosed).Segments[0].SourceLanguage);

        var uEnriched = assemblerFallbackClosed.Process(Msg(
            Tok("안녕하세요.", true, "translation", sourceLanguage: " EN ")), Now);
        Assert.Equal("en", Assert.Single(uEnriched).Segments[0].SourceLanguage);
    }

    [Fact]
    public void SourceLanguage_PropagatesAcrossPartialEndTrailingTranslationAndSoftSplit()
    {
        var assembler = new SonioxTranscriptAssembler("X1-", softSplitCharLimit: 40);

        // 경로 1: BuildActivePartialUpdate
        var uPartial = assembler.Process(Msg(Tok("We need", false, "original", 0, 100, language: " EN ")), Now);
        var segPartial = Assert.Single(uPartial).Segments[0];
        Assert.Equal(CaptionState.Partial, segPartial.SourceState);
        Assert.Equal("en", segPartial.SourceLanguage);

        // 경로 2: FinalizeActiveSentence (<end>)
        var uEnd = assembler.Process(Msg(
            Tok("We need to verify.", true, "original", 0, 300, language: "en"),
            Tok("<end>", true, "none")), Now);
        var segEnd = Assert.Single(uEnd).Segments[0];
        Assert.Equal(CaptionState.Final, segEnd.SourceState);
        Assert.Equal("en", segEnd.SourceLanguage);

        // 경로 3: dirtyLastClosed (후행 번역에서 직전 종결 언어 유지)
        var uTrailing = assembler.Process(Msg(
            Tok("확인해야 합니다.", true, "translation", sourceLanguage: null)), Now);
        var segTrailing = Assert.Single(uTrailing).Segments[0];
        Assert.Equal(TranslationState.Final, segTrailing.TranslationState);
        Assert.Equal("en", segTrailing.SourceLanguage);

        // 경로 4: FinalizeActiveSentence (soft-split) + ClearActiveBuffers 후 다음 문장 카운터 초기화 확인
        string longJapanese = new string('あ', 42) + "。";
        var uSoftSplit = assembler.Process(Msg(
            Tok(longJapanese, true, "original", 400, 900, language: "ja"),
            Tok("번역 완료.", true, "translation")), Now);
        var segSoft = Assert.Single(uSoftSplit).Segments[0];
        Assert.Equal(CaptionState.Final, segSoft.SourceState);
        Assert.Equal("ja", segSoft.SourceLanguage);

        var uNextSentence = assembler.Process(Msg(Tok("다음", false, "original", 1000, 1100, language: "ko")), Now);
        Assert.Equal("ko", Assert.Single(uNextSentence).Segments[0].SourceLanguage);
    }

    [Fact]
    public void SourceLanguage_PropagatesAcrossBothFlushActiveBranches()
    {
        // FlushActive 경로 5: 활성 미종결 문장
        var assemblerActive = new SonioxTranscriptAssembler("X1-");
        assemblerActive.Process(Msg(
            Tok("Active open", false, "original", 300, 450, language: "de")), Now);

        var flushedActive = assemblerActive.FlushActive(Now);
        Assert.NotNull(flushedActive);
        var activeSeg = Assert.Single(flushedActive.Segments);
        Assert.Equal(CaptionState.Interrupted, activeSeg.SourceState);
        Assert.Equal("de", activeSeg.SourceLanguage);

        // FlushActive 경로 6: 직전 종결 문장(_lastClosedId, 번역 대기)
        var assemblerClosed = new SonioxTranscriptAssembler("X2-");
        assemblerClosed.Process(Msg(
            Tok("Pending trans.", true, "original", 0, 200, language: "fr"),
            Tok("<end>", true, "none")), Now);

        var flushedClosed = assemblerClosed.FlushActive(Now);
        Assert.NotNull(flushedClosed);
        var closedSeg = Assert.Single(flushedClosed.Segments);
        Assert.Equal(CaptionState.Final, closedSeg.SourceState);
        Assert.Equal(TranslationState.Interrupted, closedSeg.TranslationState);
        Assert.Equal("fr", closedSeg.SourceLanguage);
    }

    [Fact]
    public void SourceLanguage_PropagatesAcrossBothFinalizeOnStreamFinishedBranches()
    {
        // FinalizeOnStreamFinished 경로 7a: 활성 문장
        var assemblerActive = new SonioxTranscriptAssembler("X1-");
        assemblerActive.Process(Msg(
            Tok("Closing active", true, "original", 0, 200, language: "es"),
            Tok("마무리", true, "translation")), Now);
        var finishedMsg = new SonioxServerMessage(Array.Empty<SonioxToken>(), true, null, null, null, null, null, null);
        var updatesActive = assemblerActive.Process(finishedMsg, Now);
        var segActive = Assert.Single(Assert.Single(updatesActive).Segments);
        Assert.Equal(CaptionState.Final, segActive.SourceState);
        Assert.Equal("es", segActive.SourceLanguage);

        // FinalizeOnStreamFinished 경로 7b: _lastClosedId (번역 미수신 상태로 스트림 종료)
        var assemblerClosed = new SonioxTranscriptAssembler("X2-");
        assemblerClosed.Process(Msg(
            Tok("Closed pending.", true, "original", 0, 200, language: "it"),
            Tok("<end>", true, "none")), Now);
        var updatesClosed = assemblerClosed.Process(finishedMsg, Now);
        var segClosed = Assert.Single(Assert.Single(updatesClosed).Segments);
        Assert.Equal(CaptionState.Final, segClosed.SourceState);
        Assert.Equal(TranslationState.Interrupted, segClosed.TranslationState);
        Assert.Equal("it", segClosed.SourceLanguage);
    }

    private static SonioxToken Tok(
        string text,
        bool isFinal,
        string status,
        int? startMs = null,
        int? endMs = null,
        string? language = null,
        string? sourceLanguage = null)
        => new(text, isFinal, status, language, sourceLanguage, startMs, endMs);

    private static SonioxServerMessage Msg(params SonioxToken[] tokens)
        => new(tokens, false, null, null, null, null, null, null);
}
