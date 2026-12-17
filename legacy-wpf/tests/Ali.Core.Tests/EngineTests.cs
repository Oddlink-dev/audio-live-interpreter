using NAudio.Wave;
using Ali.Core.Audio;
using Ali.Core.Captions;
using Ali.Core.Engines;

namespace Ali.Core.Tests;

public class EngineTests
{
    [Fact]
    public async Task Fake_RaisesScriptedUpdatesInOrder_ThenCompletes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var provider = new FakeSpeechProvider(
        [
            new FakeScriptStep(TimeSpan.Zero, Upsert("S-1", "a")),
            new FakeScriptStep(TimeSpan.Zero, Upsert("S-1", "b")),
            new FakeScriptStep(TimeSpan.Zero, Upsert("S-1", "c")),
        ]);
        var received = new List<string>();
        provider.CaptionUpdated += (_, update) => received.Add(update.Segments[0].SourceText);

        await provider.StartAsync(cts.Token);
        await provider.Completion.WaitAsync(cts.Token);

        Assert.Equal(new[] { "a", "b", "c" }, received);
    }

    [Fact]
    public async Task Fake_StopBeforeEnd_NoFurtherUpdates()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var provider = new FakeSpeechProvider(
        [
            new FakeScriptStep(TimeSpan.Zero, Upsert("S-1", "a")),
            new FakeScriptStep(TimeSpan.FromSeconds(10), Upsert("S-1", "b")),
            new FakeScriptStep(TimeSpan.Zero, Upsert("S-1", "c")),
        ]);
        var firstReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        provider.CaptionUpdated += (_, _) =>
        {
            Interlocked.Increment(ref count);
            firstReceived.TrySetResult();
        };

        await provider.StartAsync(cts.Token);
        await firstReceived.Task.WaitAsync(cts.Token);
        await provider.StopAsync(cts.Token);
        await provider.Completion.WaitAsync(cts.Token);

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Fake_SendAudio_CountsBytes_AndStampsAudioEndAndEngineName()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var provider = new FakeSpeechProvider([new FakeScriptStep(TimeSpan.Zero, Upsert("S-1", "a", CaptionState.Final))]);
        // 16kHz mono PCM16 기준 32000바이트 = 1초
        await provider.SendAudioAsync(new AudioChunk(1, TimeSpan.FromSeconds(5), new byte[32000]), cts.Token);
        CaptionSegment? segment = null;
        provider.CaptionUpdated += (_, update) => segment = update.Segments[0];

        await provider.StartAsync(cts.Token);
        await provider.Completion.WaitAsync(cts.Token);

        Assert.Equal(32000, provider.ReceivedBytes);
        Assert.NotNull(segment);
        Assert.Equal("가짜 엔진", segment.EngineName);
        Assert.Equal(TimeSpan.FromSeconds(6), segment.AudioEnd);
        Assert.Equal(TimeSpan.FromSeconds(4.5), segment.AudioStart);
    }

    [Fact]
    public async Task Fake_StartTwice_Throws()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var provider = new FakeSpeechProvider([new FakeScriptStep(TimeSpan.FromSeconds(10), Upsert("S-1", "a"))]);
        await provider.StartAsync(cts.Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.StartAsync(cts.Token));

        await provider.StopAsync(cts.Token);
    }

    [Fact]
    public async Task Fake_StopCancelledWhilePlaybackDrains_StatusBecomesStopped()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var provider = new FakeSpeechProvider([new FakeScriptStep(TimeSpan.Zero, Upsert("S-1", "a"))]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim(false);
        provider.CaptionUpdated += (_, _) =>
        {
            entered.TrySetResult();
            release.Wait();
        };
        await provider.StartAsync(cts.Token);
        await entered.Task.WaitAsync(cts.Token);

        try
        {
            // 재생 태스크가 콜백에 묶여 끝나지 않으므로 StopAsync의 대기가 ct 취소로 끝난다.
            using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.StopAsync(stopCts.Token));

            Assert.Equal(EngineStatus.Stopped, provider.Status);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public void Demo_AppliedToStore_HasMergeSplit_EndsWith40FinalRows()
    {
        var store = new CaptionStore();
        foreach (var step in FakeScripts.Demo("T-"))
        {
            store.Apply(step.Update);
        }

        Assert.Equal(40, store.Rows.Count);
        Assert.Contains(store.Rows, row => row.SentenceId == "T-S-0009");
        Assert.DoesNotContain(store.Rows, row => row.SentenceId == "T-S-0010");
        Assert.Contains(store.Rows, row => row.SentenceId == "T-S-0015-1");
        Assert.Contains(store.Rows, row => row.SentenceId == "T-S-0015-2");
        Assert.All(store.Rows, row =>
        {
            Assert.Equal(CaptionState.Final, row.SourceState);
            Assert.Equal(TranslationState.Final, row.TranslationState);
        });
    }

    [Fact]
    public void Demo_ContainsSourceFinalWithTranslationPendingStep()
    {
        var steps = FakeScripts.Demo("T-");

        Assert.Contains(steps, step => step.Update.Segments.Any(segment =>
            segment.SentenceId == "T-S-0000"
            && segment.SourceState == CaptionState.Final
            && segment.TranslationState == TranslationState.Pending));
    }

    [Fact]
    public async Task Demo_TwoInstances_HaveDisjointIds()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var first = await FirstSentenceIdAsync(cts.Token);
        var second = await FirstSentenceIdAsync(cts.Token);

        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task Pump_BlockedProvider_WriterNeverBlocks_AndDropsOldest()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var queue = new BoundedAudioQueue(5);
        var provider = new BlockingProvider();
        await using var pump = new EnginePump(queue, provider, EngineFormatConverter.TargetFormat);
        pump.Start();

        // 펌프가 Chunk(0)을 읽고 SendAudioAsync에서 막힌 것을 확인한 뒤에 쓴다.
        Assert.True(queue.TryWrite(Chunk(0)));
        await provider.Entered.Task.WaitAsync(cts.Token);

        var write = Task.Run(() =>
        {
            for (long i = 1; i <= 20; i++)
            {
                Assert.True(queue.TryWrite(Chunk(i)));
            }
        });
        await write.WaitAsync(TimeSpan.FromSeconds(5));

        // 용량 5에 1..20을 쓰면 6..20의 15건이 가장 오래된 것부터 버려진다.
        Assert.Equal(15, queue.DroppedCount);
    }

    [Fact]
    public async Task Pump_StartTwice_Throws()
    {
        var queue = new BoundedAudioQueue(5);
        await using var pump = new EnginePump(queue, new RecordingProvider(), EngineFormatConverter.TargetFormat);
        pump.Start();

        Assert.Throws<InvalidOperationException>(() => pump.Start());
    }

    [Fact]
    public async Task Pump_NonPassthroughFormat_ConvertsAndCountsSentBytes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var queue = new BoundedAudioQueue(5);
        var provider = new RecordingProvider();
        var pump = new EnginePump(queue, provider, WaveFormat.CreateIeeeFloatWaveFormat(48000, 2));
        pump.Start();

        // 100ms 분량의 48kHz 스테레오 float 무음
        queue.TryWrite(new AudioChunk(1, TimeSpan.Zero, new byte[4800 * 2 * sizeof(float)]));
        var chunk = await provider.Received.Task.WaitAsync(cts.Token);
        await pump.DisposeAsync();

        Assert.NotEmpty(chunk.Data);
        Assert.Equal(chunk.Data.Length, pump.SentBytes);
        Assert.Null(pump.Fault);
    }

    [Fact]
    public async Task Pump_UnsupportedFormat_FaultsAndRaisesFaulted()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var faulted = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pump = new EnginePump(new BoundedAudioQueue(5), new RecordingProvider(), new WaveFormat(48000, 24, 2));
        pump.Faulted += (_, ex) => faulted.TrySetResult(ex);
        pump.Start();

        var ex = await faulted.Task.WaitAsync(cts.Token);
        await pump.DisposeAsync();

        Assert.IsType<NotSupportedException>(ex);
        Assert.Same(ex, pump.Fault);
        Assert.Equal(0, pump.SentBytes);
    }

    [Fact]
    public async Task Pump_Dispose_CancelsBlockedSend()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var queue = new BoundedAudioQueue(5);
        var provider = new BlockingProvider();
        var pump = new EnginePump(queue, provider, EngineFormatConverter.TargetFormat);
        pump.Start();
        queue.TryWrite(Chunk(0));
        await provider.Entered.Task.WaitAsync(cts.Token);

        await pump.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Null(pump.Fault);
    }

    [Fact]
    public async Task Pump_ForwardsConvertedAudio_PreservesCapturedAt()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var queue = new BoundedAudioQueue(5);
        var provider = new RecordingProvider();
        await using var pump = new EnginePump(queue, provider, EngineFormatConverter.TargetFormat);
        pump.Start();

        var data = Enumerable.Range(0, 320).Select(b => (byte)b).ToArray();
        queue.TryWrite(new AudioChunk(7, TimeSpan.FromSeconds(3.25), data));

        var chunk = await provider.Received.Task.WaitAsync(cts.Token);
        Assert.Equal(7, chunk.Sequence);
        Assert.Equal(TimeSpan.FromSeconds(3.25), chunk.CapturedAt);
        Assert.Equal(data, chunk.Data);
    }

    [Fact]
    public async Task Catalog_Default_OnlyFakeSupported_IncludesCohereUnsupported()
    {
        var catalog = EngineCatalog.CreateDefault();

        var supported = catalog.All.Where(option => option.IsSupported).Select(option => option.Id).ToList();
        Assert.Equal(new[] { "fake" }, supported);
        var cohere = Assert.Single(catalog.All, option => option.Id == "cohere");
        Assert.False(cohere.IsSupported);
        Assert.Throws<NotSupportedException>(() => catalog.Create("cohere"));

        await using var provider = catalog.Create("fake");
        Assert.IsType<FakeSpeechProvider>(provider);
    }

    [Fact]
    public void Catalog_Register_SameIdReplaces_UnsupportedCreateThrows()
    {
        var catalog = new EngineCatalog();
        catalog.Register(new EngineOption("first", "첫째", true), () => new FakeSpeechProvider([]));
        catalog.Register(new EngineOption("second", "둘째", false), null);

        catalog.Register(new EngineOption("first", "첫째 (미지원)", false), null);

        Assert.Equal(2, catalog.All.Count);
        Assert.Equal("first", catalog.All[0].Id);
        Assert.False(catalog.All[0].IsSupported);
        Assert.Throws<NotSupportedException>(() => catalog.Create("first"));
        Assert.Throws<ArgumentException>(() => catalog.Register(new EngineOption("bad", "잘못됨", true), null));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("ws://100.92.119.24:8790/ws/transcribe", true)]
    [InlineData("wss://nano.internal:8443/ws/transcribe", true)]
    [InlineData("wss://ali.oddlink.kr/ws/transcribe", true)]
    [InlineData("http://100.92.119.24:8790/ws/transcribe", false)]
    [InlineData("https://nano.internal/ws/transcribe", false)]
    [InlineData("ws://ali.oddlink.kr/ws/transcribe", false)]
    [InlineData("ws://192.168.0.10:8790/ws/transcribe", false)]
    [InlineData("wss://@ali.oddlink.kr/ws/transcribe", false)]
    [InlineData("ws://", false)]
    [InlineData("ws:///ws/transcribe", false)]
    [InlineData("not-a-url", false)]
    public void Preflight_Cohere_ValidatesRemoteServerUrl(string? url, bool expectedCanStart)
    {
        var result = EnginePreflight.Evaluate(
            EngineIds.Cohere,
            () => throw new InvalidOperationException("Soniox 키 확인이 호출되면 안 됨"),
            null,
            _ => throw new InvalidOperationException("Whisper 파일 확인이 호출되면 안 됨"),
            url,
            () => true);

        Assert.Equal(expectedCanStart, result.CanStart);
        if (expectedCanStart)
        {
            Assert.Empty(result.Notices);
        }
        else
        {
            Assert.Equal([EnginePreflight.InvalidRemoteServerUrl], result.Notices);
        }
    }

    [Fact]
    public void Preflight_Cohere_RequiresRemoteToken_FailClosed()
    {
        var omitted = EnginePreflight.Evaluate(
            EngineIds.Cohere,
            () => throw new InvalidOperationException("Soniox 키 확인이 호출되면 안 됨"),
            null,
            _ => throw new InvalidOperationException("Whisper 파일 확인이 호출되면 안 됨"),
            "wss://ali.oddlink.kr/ws/transcribe");
        var missing = EnginePreflight.Evaluate(
            EngineIds.Cohere,
            () => throw new InvalidOperationException("Soniox 키 확인이 호출되면 안 됨"),
            null,
            _ => throw new InvalidOperationException("Whisper 파일 확인이 호출되면 안 됨"),
            "wss://ali.oddlink.kr/ws/transcribe",
            () => false);
        var bothInvalid = EnginePreflight.Evaluate(
            EngineIds.Cohere,
            () => throw new InvalidOperationException("Soniox 키 확인이 호출되면 안 됨"),
            null,
            _ => throw new InvalidOperationException("Whisper 파일 확인이 호출되면 안 됨"),
            "ws://ali.oddlink.kr/ws/transcribe",
            () => false);

        Assert.False(omitted.CanStart);
        Assert.Equal([EnginePreflight.MissingRemoteToken], omitted.Notices);
        Assert.False(missing.CanStart);
        Assert.Equal([EnginePreflight.MissingRemoteToken], missing.Notices);
        Assert.False(bothInvalid.CanStart);
        Assert.Equal([EnginePreflight.InvalidRemoteServerUrl, EnginePreflight.MissingRemoteToken], bothInvalid.Notices);
    }

    [Theory]
    [InlineData(EngineIds.Fake)]
    [InlineData(EngineIds.Soniox)]
    [InlineData(EngineIds.Whisper)]
    [InlineData(EngineIds.Compare)]
    public void Preflight_NonCohere_DoesNotInvokeHasRemoteToken(string engineId)
    {
        var result = EnginePreflight.Evaluate(
            engineId,
            () => true,
            @"C:\models\ggml.bin",
            _ => true,
            "wss://ali.oddlink.kr/ws/transcribe",
            () => throw new InvalidOperationException("Cohere 토큰 확인이 호출되면 안 됨"));

        Assert.True(result.CanStart);
        Assert.Empty(result.Notices);
    }

    [Fact]
    public void Transmission_Cohere_IsPrivateRemoteServer_AndDoesNotSendExternally()
    {
        Assert.Equal("cohere", EngineIds.Cohere);
        Assert.False(EngineTransmission.SendsExternally(EngineIds.Cohere));
        Assert.Equal("전송: 원격 서버 (사설)", EngineTransmission.StatusText(EngineIds.Cohere));
        Assert.Equal("전송: 대기 (원격 서버)", EngineTransmission.StatusText(null, EngineIds.Cohere, running: false));
        Assert.Equal("전송: 원격 서버 (사설)", EngineTransmission.StatusText(EngineIds.Cohere, EngineIds.Cohere, running: true));
        Assert.Equal("외부 전송: 없음", EngineTransmission.StatusText(null, EngineIds.Cohere, running: true));
    }

    [Theory]
    [InlineData(null, false, "전송: 원격 서버 (사설)", "전송: 대기 (원격 서버)")]
    [InlineData("", false, "전송: 원격 서버 (사설)", "전송: 대기 (원격 서버)")]
    [InlineData("ws://100.92.119.24:8790/ws/transcribe", false, "전송: 원격 서버 (사설)", "전송: 대기 (원격 서버)")]
    [InlineData("ws://localhost:8790/ws/transcribe", false, "전송: 원격 서버 (사설)", "전송: 대기 (원격 서버)")]
    [InlineData("wss://ali.oddlink.kr/ws/transcribe", true, "외부 전송: 원격 서버 (암호화)", "외부 전송: 없음(대기) — 시작하면 원격 서버로 전송(암호화)")]
    public void Transmission_Cohere_DistinguishesPrivateAndPublicRemoteServer(
        string? remoteServerUrl,
        bool expectedExternal,
        string expectedActive,
        string expectedStandby)
    {
        Assert.Equal(expectedExternal, EngineTransmission.SendsExternally(EngineIds.Cohere, remoteServerUrl));
        Assert.Equal(expectedActive, EngineTransmission.StatusText(EngineIds.Cohere, remoteServerUrl));
        Assert.Equal(expectedActive, EngineTransmission.StatusText(EngineIds.Cohere, EngineIds.Cohere, running: true, remoteServerUrl));
        Assert.Equal(expectedStandby, EngineTransmission.StatusText(null, EngineIds.Cohere, running: false, remoteServerUrl));
        Assert.Equal("외부 전송: 없음", EngineTransmission.StatusText(null, EngineIds.Cohere, running: true, remoteServerUrl));
    }

    private static CaptionUpdate Upsert(string id, string text, CaptionState state = CaptionState.Partial) =>
        CaptionUpdate.Upsert(new CaptionSegment
        {
            SentenceId = id,
            SourceText = text,
            SourceState = state,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

    private static AudioChunk Chunk(long sequence) =>
        new(sequence, TimeSpan.FromMilliseconds(sequence * 10), new byte[320]);

    private static async Task<string> FirstSentenceIdAsync(CancellationToken ct)
    {
        var provider = FakeSpeechProvider.CreateDemo();
        var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.CaptionUpdated += (_, update) => first.TrySetResult(update.Segments[0].SentenceId);

        await provider.StartAsync(ct);
        var id = await first.Task.WaitAsync(ct);
        await provider.StopAsync(ct);
        return id;
    }

    private abstract class StubProvider : ISpeechProvider
    {
        public string Name => "스텁";
        public EngineStatus Status => EngineStatus.Running;
        public event EventHandler<CaptionUpdate>? CaptionUpdated { add { } remove { } }
        public event EventHandler<EngineStatusChangedEventArgs>? StatusChanged { add { } remove { } }
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public abstract ValueTask SendAudioAsync(AudioChunk chunk, CancellationToken ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>SendAudioAsync에서 ct가 취소될 때까지 막힌다.</summary>
    private sealed class BlockingProvider : StubProvider
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask SendAudioAsync(AudioChunk chunk, CancellationToken ct)
        {
            Entered.TrySetResult();
            await _gate.Task.WaitAsync(ct);
        }
    }

    private sealed class RecordingProvider : StubProvider
    {
        public TaskCompletionSource<AudioChunk> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask SendAudioAsync(AudioChunk chunk, CancellationToken ct)
        {
            Received.TrySetResult(chunk);
            return ValueTask.CompletedTask;
        }
    }
}
