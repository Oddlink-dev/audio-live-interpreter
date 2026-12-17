using Ali.Core.Captions;
using Ali.Core.Engines;

namespace Ali.Core.Tests;

public class CaptionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private static CaptionSegment Seg(
        string id,
        string text = "원문",
        CaptionState source = CaptionState.Partial,
        TranslationState translation = TranslationState.NotProvided,
        string? target = null,
        TimeSpan? audioEnd = null,
        DateTimeOffset? at = null,
        string? sourceLanguage = null) => new()
    {
        SentenceId = id,
        SourceText = text,
        SourceState = source,
        TranslationState = translation,
        TargetText = target,
        AudioEnd = audioEnd,
        UpdatedAt = at ?? T0,
        SourceLanguage = sourceLanguage,
    };

    [Fact]
    public void Upsert_NewId_AppendsRow()
    {
        var store = new CaptionStore();

        store.Apply(CaptionUpdate.Upsert(Seg("a"), Seg("b")));

        Assert.Equal(2, store.Rows.Count);
        Assert.Equal("a", store.Rows[0].SentenceId);
        Assert.Equal("b", store.Rows[1].SentenceId);
    }

    [Fact]
    public void Upsert_ExistingId_UpdatesSameRowInstanceAndIndex()
    {
        var store = new CaptionStore();
        store.Apply(CaptionUpdate.Upsert(Seg("a"), Seg("b")));
        var row = store.Rows[1];

        var changed = store.Apply(CaptionUpdate.Upsert(Seg("b", text: "원문 갱신")));

        Assert.True(changed);
        Assert.Same(row, store.Rows[1]);
        Assert.Equal(2, store.Rows.Count);
        Assert.Equal("원문 갱신", row.SourceText);
    }

    [Fact]
    public void Upsert_SameContent_ReturnsFalseAndNoPropertyChanged()
    {
        var store = new CaptionStore();
        store.Apply(CaptionUpdate.Upsert(Seg("a", at: T0)));
        var raised = new List<string?>();
        store.Rows[0].PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        var changed = store.Apply(CaptionUpdate.Upsert(Seg("a", at: T0.AddSeconds(1))));

        Assert.False(changed);
        Assert.Empty(raised);
    }

    [Fact]
    public void Replace_Merge_TwoRowsBecomeOneAtFirstIndex()
    {
        var store = new CaptionStore();
        store.Apply(CaptionUpdate.Upsert(Seg("a"), Seg("b"), Seg("c")));

        store.Apply(CaptionUpdate.Replace(new[] { "a", "b" }, Seg("ab", text: "합친 문장")));

        Assert.Equal(2, store.Rows.Count);
        Assert.Equal("ab", store.Rows[0].SentenceId);
        Assert.Equal("합친 문장", store.Rows[0].SourceText);
        Assert.Equal("c", store.Rows[1].SentenceId);
    }

    [Fact]
    public void Replace_Split_OneRowBecomesTwoInOrder()
    {
        var store = new CaptionStore();
        store.Apply(CaptionUpdate.Upsert(Seg("x"), Seg("y")));

        store.Apply(CaptionUpdate.Replace(new[] { "x" }, Seg("x1"), Seg("x2")));

        Assert.Equal(3, store.Rows.Count);
        Assert.Equal("x1", store.Rows[0].SentenceId);
        Assert.Equal("x2", store.Rows[1].SentenceId);
        Assert.Equal("y", store.Rows[2].SentenceId);
    }

    [Fact]
    public void Replace_UnknownIds_AppendsAtEnd()
    {
        var store = new CaptionStore();
        store.Apply(CaptionUpdate.Upsert(Seg("a")));

        store.Apply(CaptionUpdate.Replace(new[] { "zz" }, Seg("n1"), Seg("n2")));

        Assert.Equal(3, store.Rows.Count);
        Assert.Equal("a", store.Rows[0].SentenceId);
        Assert.Equal("n1", store.Rows[1].SentenceId);
        Assert.Equal("n2", store.Rows[2].SentenceId);
    }

    [Fact]
    public void Apply_DuplicateIdsInUpdate_Throws()
    {
        var store = new CaptionStore();

        Assert.Throws<ArgumentException>(() => store.Apply(CaptionUpdate.Upsert(Seg("a"), Seg("a"))));
        Assert.Empty(store.Rows);
    }

    [Fact]
    public void Apply_TranslatedStateWithoutText_Throws()
    {
        var store = new CaptionStore();

        Assert.Throws<ArgumentException>(() => store.Apply(CaptionUpdate.Upsert(
            Seg("a", translation: TranslationState.Final, target: null))));
        Assert.Empty(store.Rows);
    }

    [Theory]
    [InlineData(TranslationState.NotProvided)]
    [InlineData(TranslationState.Pending)]
    public void Apply_UntranslatedStateWithTargetText_Throws(TranslationState state)
    {
        var store = new CaptionStore();

        Assert.Throws<ArgumentException>(() => store.Apply(CaptionUpdate.Upsert(
            Seg("a", translation: state, target: "유령 텍스트"))));
        Assert.Empty(store.Rows);
    }

    [Theory]
    [InlineData(CaptionState.Partial, "^인식 중$")]
    [InlineData(CaptionState.Final, @"^확정 · \d{2}:\d{2}:\d{2}$")]
    [InlineData(CaptionState.Interrupted, "^중단됨$")]
    public void Labels_SourceStates(CaptionState state, string expectedPattern)
    {
        var row = new CaptionRow(Seg("a", source: state, at: T0));

        Assert.Matches(expectedPattern, row.SourceLabel);
    }

    [Theory]
    [InlineData(TranslationState.NotProvided, "^번역 미제공$")]
    [InlineData(TranslationState.Pending, "^번역 대기$")]
    [InlineData(TranslationState.Partial, "^번역 갱신 중$")]
    [InlineData(TranslationState.Final, @"^확정 · \d{2}:\d{2}:\d{2}$")]
    [InlineData(TranslationState.Interrupted, "^중단됨$")]
    public void Labels_TranslationStates(TranslationState state, string expectedPattern)
    {
        var target = (state is TranslationState.Partial or TranslationState.Final) ? "번역" : null;
        var row = new CaptionRow(Seg("a", translation: state, target: target, at: T0));

        Assert.Matches(expectedPattern, row.TargetLabel);
    }

    [Fact]
    public void SourceFinal_TranslationPending_ThenFinal_SameRow()
    {
        var store = new CaptionStore();
        store.Apply(CaptionUpdate.Upsert(Seg("a", source: CaptionState.Final, translation: TranslationState.Pending)));
        var row = store.Rows[0];

        store.Apply(CaptionUpdate.Upsert(Seg("a", source: CaptionState.Final,
            translation: TranslationState.Final, target: "번역 완료")));

        Assert.Single(store.Rows);
        Assert.Same(row, store.Rows[0]);
        Assert.Equal(TranslationState.Final, row.TranslationState);
        Assert.Equal("번역 완료", row.TargetText);
        Assert.Equal(CaptionState.Final, row.SourceState);
    }

    [Fact]
    public void SourceLabel_KeepsSourceFinalTime_WhenTranslationArrivesLater()
    {
        var store = new CaptionStore();
        store.Apply(CaptionUpdate.Upsert(Seg("a", source: CaptionState.Final, translation: TranslationState.Pending, at: T0)));

        store.Apply(CaptionUpdate.Upsert(Seg("a", source: CaptionState.Final,
            translation: TranslationState.Final, target: "번역", at: T0.AddMinutes(1))));

        var row = store.Rows[0];
        Assert.Equal($"확정 · {T0.ToLocalTime():HH:mm:ss}", row.SourceLabel);
        Assert.Equal($"확정 · {T0.AddMinutes(1).ToLocalTime():HH:mm:ss}", row.TargetLabel);
    }

    [Fact]
    public void FinalizeOpenRows_InterruptsPartialAndPending_LeavesFinal()
    {
        var store = new CaptionStore();
        store.Apply(CaptionUpdate.Upsert(
            Seg("a", source: CaptionState.Partial, translation: TranslationState.Pending),
            Seg("b", source: CaptionState.Final, translation: TranslationState.Final, target: "t"),
            Seg("c", source: CaptionState.Partial, translation: TranslationState.Partial, target: "t")));

        var count = store.FinalizeOpenRows();

        Assert.Equal(2, count);
        Assert.Equal(CaptionState.Interrupted, store.Rows[0].SourceState);
        Assert.Equal(TranslationState.Interrupted, store.Rows[0].TranslationState);
        Assert.Equal(CaptionState.Final, store.Rows[1].SourceState);
        Assert.Equal(TranslationState.Final, store.Rows[1].TranslationState);
        Assert.Equal(CaptionState.Interrupted, store.Rows[2].SourceState);
        Assert.Equal(TranslationState.Interrupted, store.Rows[2].TranslationState);
    }

    [Fact]
    public void FinalLatency_UsesFinalSegmentsWithAudioEnd_ElseNull()
    {
        var update = CaptionUpdate.Upsert(
            Seg("a", source: CaptionState.Final, audioEnd: TimeSpan.FromSeconds(7)),
            Seg("b", source: CaptionState.Partial, audioEnd: TimeSpan.FromSeconds(9)),
            Seg("c", source: CaptionState.Final, audioEnd: null),
            Seg("d", source: CaptionState.Final, audioEnd: TimeSpan.FromSeconds(5)));

        Assert.Equal(TimeSpan.FromSeconds(5), update.FinalLatency(TimeSpan.FromSeconds(10)));

        var none = CaptionUpdate.Upsert(Seg("e", source: CaptionState.Partial, audioEnd: TimeSpan.FromSeconds(1)));
        Assert.Null(none.FinalLatency(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void AutoFollow_ContentAddedWhileFollowing_RequestsScroll()
    {
        var tracker = new AutoFollowTracker();

        var scroll = tracker.OnScrollChanged(verticalOffset: 100, verticalChange: 0, scrollableHeight: 100,
            extentHeightChange: 50, viewportHeightChange: 0);

        Assert.True(scroll);
        Assert.True(tracker.IsFollowing);
    }

    [Fact]
    public void AutoFollow_UserScrolledUp_StopsAndIgnoresNewContent()
    {
        var tracker = new AutoFollowTracker();

        var scrolled = tracker.OnScrollChanged(verticalOffset: 50, verticalChange: -50, scrollableHeight: 100,
            extentHeightChange: 0, viewportHeightChange: 0);
        var grew = tracker.OnScrollChanged(verticalOffset: 50, verticalChange: 0, scrollableHeight: 150,
            extentHeightChange: 50, viewportHeightChange: 0);

        Assert.False(scrolled);
        Assert.False(grew);
        Assert.False(tracker.IsFollowing);
    }

    [Fact]
    public void AutoFollow_UserReturnsToBottom_Resumes()
    {
        var tracker = new AutoFollowTracker();
        tracker.OnScrollChanged(verticalOffset: 50, verticalChange: -50, scrollableHeight: 100,
            extentHeightChange: 0, viewportHeightChange: 0);

        tracker.OnScrollChanged(verticalOffset: 100, verticalChange: 50, scrollableHeight: 100,
            extentHeightChange: 0, viewportHeightChange: 0);

        Assert.True(tracker.IsFollowing);
    }

    [Fact]
    public void AutoFollow_UserScrollDuringContentGrowth_StopsFollowing()
    {
        var tracker = new AutoFollowTracker();

        var scroll = tracker.OnScrollChanged(verticalOffset: 50, verticalChange: -50, scrollableHeight: 100,
            extentHeightChange: 20, viewportHeightChange: 0);

        Assert.False(scroll);
        Assert.False(tracker.IsFollowing);
    }

    [Fact]
    public void AutoFollow_Resume_ForcesFollowing()
    {
        var tracker = new AutoFollowTracker();
        tracker.OnScrollChanged(verticalOffset: 50, verticalChange: -50, scrollableHeight: 100,
            extentHeightChange: 0, viewportHeightChange: 0);

        tracker.Resume();

        Assert.True(tracker.IsFollowing);
        Assert.True(tracker.OnScrollChanged(verticalOffset: 100, verticalChange: 0, scrollableHeight: 100,
            extentHeightChange: 30, viewportHeightChange: 0));
    }

    [Fact]
    public void AutoFollow_ScrollDownAndContentGrowthInOneEvent_KeepsFollowing()
    {
        var tracker = new AutoFollowTracker();

        // ScrollToEnd()가 40px 내려간 이동분과 80px 행 추가가 같은 레이아웃 패스에 합쳐져 들어온 경우
        var scroll = tracker.OnScrollChanged(verticalOffset: 540, verticalChange: 40, scrollableHeight: 620,
            extentHeightChange: 80, viewportHeightChange: 0);

        Assert.True(scroll);
        Assert.True(tracker.IsFollowing);
    }

    // A2: 문장 분할/병합(행 교체)으로 Extent가 줄면서 오프셋이 함께 밀려 "맨 아래"가 아니게 된 이벤트는 사용자 스크롤이 아니다.
    [Fact]
    public void AutoFollow_ReplaceShrinksExtentAndShiftsOffset_WhileFollowing_KeepsFollowingAndScrolls()
    {
        var tracker = new AutoFollowTracker();

        // 맨 아래(500/500)를 따라가던 중 행 교체로 Extent가 60 줄고, 오프셋도 60 밀렸지만 새 맨 아래(560)에는 못 미친다.
        var scroll = tracker.OnScrollChanged(verticalOffset: 440, verticalChange: -60, scrollableHeight: 500,
            extentHeightChange: -60, viewportHeightChange: 0);

        Assert.True(scroll);
        Assert.True(tracker.IsFollowing);
    }

    [Fact]
    public void AutoFollow_ViewportGrows_OffsetClampedUp_WhileFollowing_KeepsFollowing()
    {
        var tracker = new AutoFollowTracker();

        var scroll = tracker.OnScrollChanged(verticalOffset: 380, verticalChange: -40, scrollableHeight: 400,
            extentHeightChange: 0, viewportHeightChange: 40);

        Assert.True(scroll);
        Assert.True(tracker.IsFollowing);
    }

    [Fact]
    public void AutoFollow_ShrinkWhileNotFollowing_NotAtBottom_StaysStopped()
    {
        var tracker = new AutoFollowTracker();
        tracker.OnScrollChanged(verticalOffset: 50, verticalChange: -50, scrollableHeight: 100,
            extentHeightChange: 0, viewportHeightChange: 0);

        var scroll = tracker.OnScrollChanged(verticalOffset: 40, verticalChange: -10, scrollableHeight: 300,
            extentHeightChange: -60, viewportHeightChange: 0);

        Assert.False(scroll);
        Assert.False(tracker.IsFollowing);
    }

    [Fact]
    public void AutoFollow_ShrinkClampsNotFollowingViewToBottom_ResumesFollowing()
    {
        var tracker = new AutoFollowTracker();
        tracker.OnScrollChanged(verticalOffset: 50, verticalChange: -50, scrollableHeight: 100,
            extentHeightChange: 0, viewportHeightChange: 0);

        tracker.OnScrollChanged(verticalOffset: 40, verticalChange: -10, scrollableHeight: 40,
            extentHeightChange: -60, viewportHeightChange: 0);

        Assert.True(tracker.IsFollowing);   // 맨 아래에 닿은 상태는 기존 규칙대로 따라가기를 켠다
    }

    [Fact]
    public void AutoFollow_UserScrollUpWithoutContentShrink_StillStopsFollowing()
    {
        var tracker = new AutoFollowTracker();

        var scroll = tracker.OnScrollChanged(verticalOffset: 440, verticalChange: -60, scrollableHeight: 500,
            extentHeightChange: 0, viewportHeightChange: 0);

        Assert.False(scroll);
        Assert.False(tracker.IsFollowing);
    }

    [Fact]
    public void SourceLanguage_PropagatesOnCreate_AndNotifiesWhenChanged()
    {
        var store = new CaptionStore();
        store.Apply(CaptionUpdate.Upsert(Seg("a", sourceLanguage: "en")));
        var row = store.Rows[0];
        Assert.Equal("en", row.SourceLanguage);

        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        Assert.False(store.Apply(CaptionUpdate.Upsert(Seg("a", sourceLanguage: "en", at: T0.AddSeconds(1)))));
        Assert.Empty(raised);

        Assert.True(store.Apply(CaptionUpdate.Upsert(Seg("a", sourceLanguage: "ja"))));
        Assert.Equal("ja", row.SourceLanguage);
        Assert.Equal(new[] { nameof(CaptionRow.SourceLanguage) }, raised);

        raised.Clear();
        Assert.True(store.Apply(CaptionUpdate.Upsert(Seg("a", sourceLanguage: null))));
        Assert.Null(row.SourceLanguage);
        Assert.Equal(new[] { nameof(CaptionRow.SourceLanguage) }, raised);
    }

    [Fact]
    public void ReplaceAll_ReplacesExistingRows_AndSupportsLargeBatch()
    {
        var store = new CaptionStore();
        store.Apply(CaptionUpdate.Upsert(Seg("old-1"), Seg("old-2")));

        var batch = Enumerable.Range(0, 5000)
            .Select(i => Seg($"S-{i:00000}", text: $"line {i}", source: CaptionState.Final,
                translation: TranslationState.Final, target: $"번역 {i}", at: T0.AddSeconds(i), sourceLanguage: "en"))
            .ToArray();

        store.ReplaceAll(batch);

        Assert.Equal(5000, store.Rows.Count);
        Assert.Equal("S-00000", store.Rows[0].SentenceId);
        Assert.Equal("en", store.Rows[0].SourceLanguage);
        Assert.Equal("S-04999", store.Rows[^1].SentenceId);
        Assert.DoesNotContain(store.Rows, r => r.SentenceId == "old-1");

        store.ReplaceAll(Array.Empty<CaptionSegment>());
        Assert.Empty(store.Rows);
    }

    [Fact]
    public void ReplaceAll_InvalidSegments_ThrowsAndLeavesExistingRowsUntouched()
    {
        var store = new CaptionStore();
        store.Apply(CaptionUpdate.Upsert(
            Seg("keep-1", text: "기존1", sourceLanguage: "ko"),
            Seg("keep-2", text: "기존2", sourceLanguage: "en")));
        var originalFirst = store.Rows[0];
        var originalSecond = store.Rows[1];

        Assert.Throws<ArgumentException>(() => store.ReplaceAll(new[] { Seg("dup"), Seg("dup") }));
        Assert.Throws<ArgumentException>(() => store.ReplaceAll(new[] { Seg("x", translation: TranslationState.Final, target: null) }));
        Assert.Throws<ArgumentException>(() => store.ReplaceAll(new[] { Seg("x", translation: TranslationState.Pending, target: "유령") }));

        Assert.Equal(2, store.Rows.Count);
        Assert.Same(originalFirst, store.Rows[0]);
        Assert.Same(originalSecond, store.Rows[1]);
        Assert.Equal("기존1", store.Rows[0].SourceText);
        Assert.Equal("기존2", store.Rows[1].SourceText);
    }

    [Fact]
    public void CompareCaptionRouter_Clear_ResetsStoresAndEngineNames()
    {
        var router = new CompareCaptionRouter();
        router.SetEngines("Soniox", "Whisper");
        router.Apply(CaptionUpdate.Upsert(
            new CaptionSegment { SentenceId = "s1", SourceText = "hello", SourceState = CaptionState.Partial, UpdatedAt = T0, EngineName = "Soniox" },
            new CaptionSegment { SentenceId = "w1", SourceText = "world", SourceState = CaptionState.Partial, UpdatedAt = T0, EngineName = "Whisper" }));

        Assert.True(router.IsConfigured);
        Assert.Single(router.Left.Rows);
        Assert.Single(router.Right.Rows);

        router.Clear();

        Assert.False(router.IsConfigured);
        Assert.Null(router.LeftName);
        Assert.Null(router.RightName);
        Assert.Empty(router.Left.Rows);
        Assert.Empty(router.Right.Rows);
        Assert.Throws<InvalidOperationException>(() => router.Apply(CaptionUpdate.Upsert(
            new CaptionSegment { SentenceId = "s2", SourceText = "after", SourceState = CaptionState.Partial, UpdatedAt = T0, EngineName = "Soniox" })));
    }

    [Fact]
    public void FakeScripts_Demo_SetsEnglishSourceLanguageAndSequentialTimestamps()
    {
        var steps = FakeScripts.Demo("D-");
        Assert.All(steps, step => Assert.All(step.Update.Segments, seg =>
        {
            Assert.Equal("en", seg.SourceLanguage);
            Assert.False(string.IsNullOrWhiteSpace(seg.SourceText));
        }));

        var store = new CaptionStore();
        foreach (var step in steps)
        {
            store.Apply(step.Update);
        }

        Assert.Equal(40, store.Rows.Count);
        Assert.StartsWith("Sample caption sentence ", store.Rows[0].SourceText);
        Assert.Equal("Medium length source 1", store.Rows[1].SourceText);
        Assert.Equal("Short source 7", store.Rows[7].SourceText);
        Assert.Equal(TimeSpan.FromSeconds(1), store.Rows[1].UpdatedAt - store.Rows[0].UpdatedAt);
        Assert.Equal(TimeSpan.FromSeconds(39), store.Rows[^1].UpdatedAt - store.Rows[0].UpdatedAt);

        for (var i = 1; i < store.Rows.Count; i++)
        {
            Assert.True(store.Rows[i - 1].UpdatedAt <= store.Rows[i].UpdatedAt);
        }

        Assert.All(store.Rows, row => Assert.Equal("en", row.SourceLanguage));
    }
}
