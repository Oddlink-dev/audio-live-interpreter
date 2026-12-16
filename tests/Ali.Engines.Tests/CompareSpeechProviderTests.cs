using Ali.Core.Audio;
using Ali.Core.Captions;
using Ali.Core.Engines;
using Ali.Core.Settings;
using Ali.Engines.Cohere;
using Ali.Engines.Compare;
using Ali.Engines.Secrets;

namespace Ali.Engines.Tests;

public sealed class CompareSpeechProviderTests
{
    [Fact]
    public async Task SendAudio_ForwardsSameChunkAndTimestampToBothEngines()
    {
        var primary = new StubSpeechProvider("Soniox");
        var secondary = new StubSpeechProvider("Whisper");

        await using var compare = new CompareSpeechProvider(primary, secondary);
        await compare.StartAsync(CancellationToken.None);

        byte[] payload = Enumerable.Range(0, 320).Select(i => (byte)(i & 0xFF)).ToArray();
        var chunk = new AudioChunk(42, TimeSpan.FromSeconds(1.5), payload);
        await compare.SendAudioAsync(chunk, CancellationToken.None);

        await primary.WaitForChunksAsync(1);
        await secondary.WaitForChunksAsync(1);

        Assert.Equal(42, primary.ReceivedChunks[0].Sequence);
        Assert.Equal(42, secondary.ReceivedChunks[0].Sequence);
        Assert.Equal(TimeSpan.FromSeconds(1.5), primary.ReceivedChunks[0].CapturedAt);
        Assert.Equal(TimeSpan.FromSeconds(1.5), secondary.ReceivedChunks[0].CapturedAt);
        Assert.Equal(payload, primary.ReceivedChunks[0].Data);
        Assert.Equal(payload, secondary.ReceivedChunks[0].Data);
    }

    [Fact]
    public async Task SlowSecondaryEngine_DropsOwnQueueWithoutBlockingPrimary()
    {
        var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new StubSpeechProvider("Soniox");
        var secondary = new StubSpeechProvider("Whisper") { BlockOnSend = blocker.Task };

        await using var compare = new CompareSpeechProvider(primary, secondary, perEngineQueueCapacity: 3);
        await compare.StartAsync(CancellationToken.None);

        for (int i = 1; i <= 15; i++)
        {
            await compare.SendAudioAsync(new AudioChunk(i, TimeSpan.FromMilliseconds(i * 100), new byte[320]), CancellationToken.None);
            await primary.WaitForChunksAsync(i);
        }

        var metrics = compare.GetMetrics();

        Assert.Equal(15, primary.ReceivedChunks.Count);
        Assert.Equal(0, metrics.Primary.DroppedChunks);
        Assert.True(metrics.Secondary.DroppedChunks >= 10);

        blocker.TrySetResult();
    }

    [Fact]
    public async Task OneEngineFaults_OtherEngineContinues_MetricsRecordError()
    {
        var primary = new StubSpeechProvider("Soniox");
        var secondary = new StubSpeechProvider("Whisper") { ThrowOnStart = new FileNotFoundException("missing") };

        await using var compare = new CompareSpeechProvider(primary, secondary);
        var relayed = new List<CaptionSegment>();
        compare.CaptionUpdated += (_, u) => relayed.AddRange(u.Segments);

        await compare.StartAsync(CancellationToken.None);
        Assert.Equal(EngineStatus.Running, compare.Status);

        primary.EmitCaption("S-1", "hello", CaptionState.Final);

        var metrics = compare.GetMetrics();
        Assert.Equal(1, metrics.Secondary.ErrorCount);
        Assert.Equal(EngineStatus.Faulted, metrics.Secondary.Status);
        Assert.Single(relayed);
        Assert.Equal("Soniox", relayed[0].EngineName);
    }

    [Fact]
    public async Task SlowPrimaryStart_DoesNotDelayFastSecondaryFromReceivingAudio()
    {
        var releasePrimaryStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new StubSpeechProvider("Soniox") { BlockOnStart = releasePrimaryStart.Task };
        var secondary = new StubSpeechProvider("Whisper");

        await using var compare = new CompareSpeechProvider(primary, secondary);
        await compare.StartAsync(CancellationToken.None);
        Assert.Equal(EngineStatus.Running, compare.Status);

        byte[] payload = [1, 2, 3, 4];
        await compare.SendAudioAsync(new AudioChunk(1, TimeSpan.FromSeconds(1), payload), CancellationToken.None);

        // Soniox가 아직 접속 중이어도 Whisper는 즉시 청크를 수신한다
        await secondary.WaitForChunksAsync(1);
        Assert.Empty(primary.ReceivedChunks);

        // 이후 Soniox 접속 완료되면 대기 중이던 큐의 청크를 수신한다
        releasePrimaryStart.TrySetResult();
        await primary.WaitForChunksAsync(1);
        Assert.Equal(payload, primary.ReceivedChunks[0].Data);
    }

    [Fact]
    public async Task OneEngineFaultsDuringStartup_DoesNotEmitBothFaulted()
    {
        var releasePrimary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new StubSpeechProvider("Soniox") { BlockOnStart = releasePrimary.Task };
        var secondary = new StubSpeechProvider("Whisper") { ThrowOnStart = new FileNotFoundException("missing") };

        var messages = new List<string?>();
        await using var compare = new CompareSpeechProvider(primary, secondary);
        compare.StatusChanged += (_, e) => { lock (messages) { messages.Add(e.Message); } };

        var startTask = compare.StartAsync(CancellationToken.None);
        await Task.Delay(30);
        releasePrimary.TrySetResult();
        await startTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(EngineStatus.Running, compare.Status);
        Assert.DoesNotContain(CompareSpeechProvider.MsgBothFaulted, messages);
    }

    [Fact]
    public async Task GetMetrics_AfterStopAndDispose_PreservesFinalCountsAndLatencies()
    {
        var primary = new StubSpeechProvider("Soniox");
        var secondary = new StubSpeechProvider("Whisper");

        var compare = new CompareSpeechProvider(primary, secondary);
        await compare.StartAsync(CancellationToken.None);

        await compare.SendAudioAsync(new AudioChunk(1, TimeSpan.FromSeconds(1), new byte[3200]), CancellationToken.None);
        await primary.WaitForChunksAsync(1);
        await secondary.WaitForChunksAsync(1);

        primary.EmitCaption("S-1", "hello", CaptionState.Final);
        secondary.EmitCaption("W-1", "hello", CaptionState.Partial);

        await compare.StopAsync(CancellationToken.None);
        var afterStop = compare.GetMetrics();

        await compare.DisposeAsync();
        var afterDispose = compare.GetMetrics();

        Assert.Equal(1, afterStop.Primary.ReceivedChunks);
        Assert.Equal(1, afterStop.Primary.FinalUpdates);
        Assert.Equal(1, afterStop.Secondary.ReceivedChunks);
        Assert.Equal(1, afterStop.Secondary.PartialUpdates);
        Assert.True(afterStop.WorkingSetBytes > 0);
        Assert.Equal(afterStop, afterDispose);
    }

    [Fact]
    public async Task Stop_StopsBothEnginesInParallel()
    {
        var primaryStopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondaryStopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // 서로 상대방이 StopAsync에 진입할 때까지 대기 → 순차 정지라면 교착(타임아웃), 동시 정지라면 즉시 완료
        var primary = new StubSpeechProvider("Soniox")
        {
            OnStopAsync = async () =>
            {
                primaryStopEntered.TrySetResult();
                await secondaryStopEntered.Task;
            }
        };
        var secondary = new StubSpeechProvider("Whisper")
        {
            OnStopAsync = async () =>
            {
                secondaryStopEntered.TrySetResult();
                await primaryStopEntered.Task;
            }
        };

        await using var compare = new CompareSpeechProvider(primary, secondary);
        await compare.StartAsync(CancellationToken.None);

        await compare.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(EngineStatus.Stopped, compare.Status);
    }

    [Fact]
    public async Task TranslationCompare_IsDisabledWhenWhisperHasNoTranslator()
    {
        var primary = new StubSpeechProvider("Soniox");
        var secondary = new StubSpeechProvider("Whisper");

        await using var compare = new CompareSpeechProvider(primary, secondary, isTranslationCompareSupported: false);
        Assert.False(compare.IsTranslationCompareSupported);
        Assert.False(compare.GetMetrics().IsTranslationCompareSupported);
    }

    [Fact]
    public void EngineRegistration_RegistersSonioxWhisperCompareInCatalog()
    {
        var catalog = EngineCatalog.CreateDefault();
        var secrets = new DummySecretStore();

        EngineRegistration.RegisterAll(catalog, () => new AppSettings(), secrets);

        var byId = catalog.All.ToDictionary(o => o.Id);
        Assert.True(byId["soniox"].IsSupported);
        Assert.True(byId["whisper"].IsSupported);
        Assert.True(byId["compare"].IsSupported);
        Assert.True(byId["cohere"].IsSupported);

        Assert.NotNull(catalog.Create("soniox"));
        Assert.NotNull(catalog.Create("whisper"));
        Assert.IsType<CompareSpeechProvider>(catalog.Create("compare"));
        Assert.IsType<CohereRemoteSpeechProvider>(catalog.Create("cohere"));
    }

    [Theory]
    [InlineData("en", "ko", new[] { "en", "ko" })]
    [InlineData("", "ja", new[] { "en", "ja" })]
    [InlineData("ko", "ko", new[] { "ko" })]
    [InlineData(" ja ", "en", new[] { "ja", "en" })]
    public void BuildLanguageHints_UsesSourceAndTarget(string source, string target, string[] expected)
    {
        Assert.Equal(expected, EngineRegistration.BuildLanguageHints(source, target));
    }

    private sealed class DummySecretStore : ISecretStore
    {
        public string? Get(string key) => null;
        public void Set(string key, string value) { }
        public bool Delete(string key) => false;
        public bool Exists(string key) => false;
    }

    private sealed class StubSpeechProvider(string name) : ISpeechProvider
    {
        private readonly object _sync = new();
        private TaskCompletionSource? _chunkWaiter;
        private int _waitTarget;

        public string Name => name;
        public EngineStatus Status { get; private set; } = EngineStatus.Stopped;
        public List<AudioChunk> ReceivedChunks { get; } = [];
        public Exception? ThrowOnStart { get; init; }
        public Task? BlockOnStart { get; init; }
        public Task? BlockOnSend { get; init; }
        public Func<Task>? OnStopAsync { get; init; }

        public event EventHandler<CaptionUpdate>? CaptionUpdated;
        public event EventHandler<EngineStatusChangedEventArgs>? StatusChanged;

        public async Task StartAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (BlockOnStart is not null)
            {
                await BlockOnStart.WaitAsync(ct).ConfigureAwait(false);
            }

            if (ThrowOnStart is not null)
            {
                Status = EngineStatus.Faulted;
                StatusChanged?.Invoke(this, new EngineStatusChangedEventArgs(EngineStatus.Faulted, "실패"));
                throw ThrowOnStart;
            }

            Status = EngineStatus.Running;
            StatusChanged?.Invoke(this, new EngineStatusChangedEventArgs(EngineStatus.Running, null));
        }

        public async ValueTask SendAudioAsync(AudioChunk chunk, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (BlockOnSend is not null)
            {
                await BlockOnSend.WaitAsync(ct).ConfigureAwait(false);
            }

            lock (_sync)
            {
                ReceivedChunks.Add(chunk);
                if (_chunkWaiter is not null && ReceivedChunks.Count >= _waitTarget)
                {
                    _chunkWaiter.TrySetResult();
                }
            }
        }

        public async Task StopAsync(CancellationToken ct)
        {
            if (OnStopAsync is not null)
            {
                await OnStopAsync().WaitAsync(ct).ConfigureAwait(false);
            }

            Status = EngineStatus.Stopped;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void EmitCaption(string id, string text, CaptionState state)
        {
            CaptionUpdated?.Invoke(this, CaptionUpdate.Upsert(new CaptionSegment
            {
                SentenceId = id,
                SourceText = text,
                SourceState = state,
                UpdatedAt = DateTimeOffset.UtcNow,
                TranslationState = TranslationState.NotProvided,
                EngineName = null // CompareSpeechProvider가 Name으로 채워 주는지 검증
            }));
        }

        public Task WaitForChunksAsync(int count)
        {
            lock (_sync)
            {
                if (ReceivedChunks.Count >= count)
                {
                    return Task.CompletedTask;
                }

                _waitTarget = count;
                _chunkWaiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _chunkWaiter.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }
}
