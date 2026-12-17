using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Ali.Core.Audio;
using Ali.Core.Captions;
using Ali.Core.Engines;
using Ali.Core.Settings;
using Ali.Engines.Cohere;
using Ali.Engines.Secrets;

namespace Ali.Engines.Tests;

public sealed class CohereRemoteSpeechProviderTests
{
    private const string DefaultTestToken = "ali_live_test_token_12345";
    [Fact]
    public void Options_NormalizeBlankLanguages()
    {
        var defaults = new CohereRemoteOptions();
        Assert.Equal(new Uri("ws://100.92.119.24:8790/ws/transcribe"), defaults.Endpoint);
        Assert.Equal("auto", defaults.SourceLanguageHint);
        Assert.Equal("ko", defaults.TargetLanguage);
        Assert.Equal(TimeSpan.FromSeconds(10), defaults.ConnectTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), defaults.FlushTimeout);

        var blank = new CohereRemoteOptions { SourceLanguageHint = "   ", TargetLanguage = "" };
        Assert.Equal("auto", blank.SourceLanguageHint);
        Assert.Equal("ko", blank.TargetLanguage);

        var trimmed = new CohereRemoteOptions { SourceLanguageHint = " en ", TargetLanguage = " ja " };
        Assert.Equal("en", trimmed.SourceLanguageHint);
        Assert.Equal("ja", trimmed.TargetLanguage);
    }

    [Fact]
    public void Protocol_BuildConfigAndFlushJson_MatchContract()
    {
        var configJson = CohereRemoteProtocol.BuildConfigJson("", "ko");
        using var configDoc = JsonDocument.Parse(configJson);
        Assert.Equal("config", configDoc.RootElement.GetProperty("type").GetString());
        Assert.Equal("auto", configDoc.RootElement.GetProperty("source_language").GetString());
        Assert.Equal("ko", configDoc.RootElement.GetProperty("target_language").GetString());

        var explicitConfigJson = CohereRemoteProtocol.BuildConfigJson("en", "ja");
        using var explicitDoc = JsonDocument.Parse(explicitConfigJson);
        Assert.Equal("en", explicitDoc.RootElement.GetProperty("source_language").GetString());
        Assert.Equal("ja", explicitDoc.RootElement.GetProperty("target_language").GetString());

        var flushJson = CohereRemoteProtocol.BuildFlushJson();
        using var flushDoc = JsonDocument.Parse(flushJson);
        Assert.Equal("flush", flushDoc.RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public void Protocol_ParseServerMessage_ParsesAckCaptionFlushedAndError()
    {
        var ack = CohereRemoteProtocol.ParseServerMessage("{\"type\":\"ack\",\"source_language\":\"auto\",\"target_language\":\"ko\"}");
        Assert.Equal("ack", ack.Type);

        var pending = CohereRemoteProtocol.ParseServerMessage(
            "{\"type\":\"caption\",\"sentence_id\":\"R-0001\",\"source_text\":\"Hello world\",\"source_language\":\"en\",\"source_state\":\"final\",\"target_text\":null,\"translation_state\":\"pending\",\"stt_ms\":120,\"mt_ms\":null}");
        Assert.Equal("caption", pending.Type);
        Assert.Equal("R-0001", pending.SentenceId);
        Assert.Equal("Hello world", pending.SourceText);
        Assert.Equal("en", pending.SourceLanguage);
        Assert.Equal("final", pending.SourceState);
        Assert.Null(pending.TargetText);
        Assert.Equal("pending", pending.TranslationState);

        var flushed = CohereRemoteProtocol.ParseServerMessage("{\"type\":\"flushed\"}");
        Assert.Equal("flushed", flushed.Type);

        var error = CohereRemoteProtocol.ParseServerMessage("{\"type\":\"error\",\"message\":\"CUDA OOM\"}");
        Assert.Equal("error", error.Type);
        Assert.Equal("CUDA OOM", error.Message);
    }

    [Fact]
    public async Task StartSendAudioAndReceiveCaptions_UpdatesCaptionStoreAndPropagatesSourceLanguage()
    {
        var transport = new FakeCohereRemoteTransport();
        var options = new CohereRemoteOptions
        {
            Endpoint = new Uri("ws://100.92.119.24:8790/ws/transcribe"),
            SourceLanguageHint = "",
            TargetLanguage = "ko",
        };
        await using var provider = new CohereRemoteSpeechProvider(options, CreateSecrets(), () => transport);

        Assert.Equal("Cohere Nano (원격)", provider.Name);
        Assert.Equal(EngineStatus.Stopped, provider.Status);

        var statuses = new List<EngineStatus>();
        var updates = new List<CaptionUpdate>();
        var finalTranslationReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        provider.StatusChanged += (_, e) => statuses.Add(e.Status);
        provider.CaptionUpdated += (_, update) =>
        {
            lock (updates)
            {
                updates.Add(update);
                if (update.Segments.Any(s => s.TranslationState == TranslationState.Final))
                {
                    finalTranslationReceived.TrySetResult();
                }
            }
        };

        await provider.StartAsync(CancellationToken.None);

        Assert.Equal(EngineStatus.Running, provider.Status);
        Assert.Equal([EngineStatus.Connecting, EngineStatus.Running], statuses);
        Assert.Equal(options.Endpoint, transport.ConnectedEndpoint);
        Assert.Single(transport.SentTexts);

        using (var cfg = JsonDocument.Parse(transport.SentTexts[0]))
        {
            Assert.Equal("config", cfg.RootElement.GetProperty("type").GetString());
            Assert.Equal("auto", cfg.RootElement.GetProperty("source_language").GetString());
            Assert.Equal("ko", cfg.RootElement.GetProperty("target_language").GetString());
        }

        byte[] pcm16 = [1, 2, 3, 4, 5, 6];
        await provider.SendAudioAsync(new AudioChunk(1, TimeSpan.FromSeconds(1), pcm16), CancellationToken.None);
        Assert.Single(transport.SentBinaries);
        Assert.Equal(pcm16, transport.SentBinaries[0]);

        transport.EnqueueServerJson("{\"type\":\"ack\",\"source_language\":\"auto\",\"target_language\":\"ko\"}");
        transport.EnqueueServerJson(
            "{\"type\":\"caption\",\"sentence_id\":\"R-0001\",\"source_text\":\"Good morning\",\"source_language\":\"EN\",\"source_state\":\"final\",\"target_text\":null,\"translation_state\":\"pending\"}");
        transport.EnqueueServerJson(
            "{\"type\":\"caption\",\"sentence_id\":\"R-0001\",\"source_text\":\"Good morning\",\"source_language\":\"en\",\"source_state\":\"final\",\"target_text\":\"좋은 아침입니다\",\"translation_state\":\"final\"}");

        await finalTranslationReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var store = new CaptionStore();
        lock (updates)
        {
            Assert.Equal(2, updates.Count);
            foreach (var update in updates)
            {
                store.Apply(update);
            }
        }

        var row = Assert.Single(store.Rows);
        Assert.EndsWith("R-0001", row.SentenceId, StringComparison.Ordinal);
        Assert.Equal("Good morning", row.SourceText);
        Assert.Equal(CaptionState.Final, row.SourceState);
        Assert.Equal("좋은 아침입니다", row.TargetText);
        Assert.Equal(TranslationState.Final, row.TranslationState);
        Assert.Equal("en", row.SourceLanguage);
        Assert.Equal("Cohere Nano (원격)", row.EngineName);

        // StopAsync: flush 전송 후 flushed 수신 시 즉시 정상 종료
        transport.OnTextSent = json =>
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.GetProperty("type").GetString() == "flush")
            {
                transport.EnqueueServerJson("{\"type\":\"flushed\"}");
            }
        };

        await provider.StopAsync(CancellationToken.None);

        Assert.Equal(EngineStatus.Stopped, provider.Status);
        Assert.Equal(2, transport.SentTexts.Count);
        using (var flush = JsonDocument.Parse(transport.SentTexts[1]))
        {
            Assert.Equal("flush", flush.RootElement.GetProperty("type").GetString());
        }
        Assert.True(transport.Disposed);
    }

    [Fact]
    public async Task TwoProviderInstances_ProduceDisjointSentenceIds()
    {
        var transport1 = new FakeCohereRemoteTransport();
        var transport2 = new FakeCohereRemoteTransport();
        await using var provider1 = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(), () => transport1);
        await using var provider2 = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(), () => transport2);

        var received = new List<CaptionUpdate>();
        var bothReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Capture(object? _, CaptionUpdate u)
        {
            lock (received)
            {
                received.Add(u);
                if (received.Count == 2) bothReceived.TrySetResult();
            }
        }

        provider1.CaptionUpdated += Capture;
        provider2.CaptionUpdated += Capture;

        await provider1.StartAsync(CancellationToken.None);
        await provider2.StartAsync(CancellationToken.None);

        transport1.EnqueueServerJson(
            "{\"type\":\"caption\",\"sentence_id\":\"R-0001\",\"source_text\":\"First\",\"source_language\":\"en\",\"source_state\":\"final\",\"target_text\":null,\"translation_state\":\"not_provided\"}");
        transport2.EnqueueServerJson(
            "{\"type\":\"caption\",\"sentence_id\":\"R-0001\",\"source_text\":\"Second\",\"source_language\":\"en\",\"source_state\":\"final\",\"target_text\":null,\"translation_state\":\"not_provided\"}");

        await bothReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var store = new CaptionStore();
        foreach (var update in received)
        {
            store.Apply(update);
        }

        Assert.Equal(2, store.Rows.Count);
        Assert.NotEqual(store.Rows[0].SentenceId, store.Rows[1].SentenceId);
    }

    [Fact]
    public async Task CaptionValidationContract_CoercesMismatchedTargetTextSafely()
    {
        var transport = new FakeCohereRemoteTransport();
        await using var provider = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(), () => transport);
        var updates = new List<CaptionUpdate>();
        var gotTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        provider.CaptionUpdated += (_, u) =>
        {
            lock (updates)
            {
                updates.Add(u);
                if (updates.Count == 2) gotTwo.TrySetResult();
            }
        };

        await provider.StartAsync(CancellationToken.None);

        // 서버가 not_provided에 빈 문자열을 보내거나 final에 null을 보내도 CaptionStore.Validate()를 위반하지 않는다.
        transport.EnqueueServerJson(
            "{\"type\":\"caption\",\"sentence_id\":\"R-0001\",\"source_text\":\"One\",\"source_state\":\"final\",\"target_text\":\"\",\"translation_state\":\"not_provided\"}");
        transport.EnqueueServerJson(
            "{\"type\":\"caption\",\"sentence_id\":\"R-0002\",\"source_text\":\"Two\",\"source_state\":\"final\",\"target_text\":null,\"translation_state\":\"final\"}");

        await gotTwo.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var store = new CaptionStore();
        foreach (var update in updates)
        {
            store.Apply(update);
        }

        Assert.Null(store.Rows[0].TargetText);
        Assert.Equal(string.Empty, store.Rows[1].TargetText);
    }

    [Fact]
    public async Task StopAsync_WhenFlushTimesOut_InterruptsOpenRowsAndTransitionsToStopped()
    {
        var transport = new FakeCohereRemoteTransport();
        var options = new CohereRemoteOptions { FlushTimeout = TimeSpan.FromSeconds(5) };
        await using var provider = new CohereRemoteSpeechProvider(
            options,
            CreateSecrets(),
            () => transport,
            delayAsync: (_, _) => Task.CompletedTask);

        var updates = new List<CaptionUpdate>();
        var pendingArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.CaptionUpdated += (_, u) =>
        {
            lock (updates)
            {
                updates.Add(u);
                if (updates.Count == 1) pendingArrived.TrySetResult();
            }
        };

        await provider.StartAsync(CancellationToken.None);
        transport.EnqueueServerJson(
            "{\"type\":\"caption\",\"sentence_id\":\"R-0001\",\"source_text\":\"Open sentence\",\"source_language\":\"en\",\"source_state\":\"partial\",\"target_text\":null,\"translation_state\":\"pending\"}");

        await pendingArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 서버가 flushed를 보내지 않아도 delayAsync 완료 후 즉시 종료되고 미완료 행이 Interrupted로 정리된다.
        await provider.StopAsync(CancellationToken.None);

        Assert.Equal(EngineStatus.Stopped, provider.Status);
        var store = new CaptionStore();
        foreach (var update in updates)
        {
            store.Apply(update);
        }

        var row = Assert.Single(store.Rows);
        Assert.Equal(CaptionState.Interrupted, row.SourceState);
        Assert.Equal(TranslationState.Interrupted, row.TranslationState);
    }

    [Fact]
    public async Task ConnectFailure_TransitionsToFaulted_WithoutExposingRawExceptionMessage()
    {
        const string secretDetail = "INTERNAL_HOST_STACK_TRACE_SECRET";
        var transport = new FakeCohereRemoteTransport
        {
            ThrowOnConnect = new WebSocketException(secretDetail),
        };
        await using var provider = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(), () => transport);

        var statusEvents = new List<EngineStatusChangedEventArgs>();
        provider.StatusChanged += (_, e) => statusEvents.Add(e);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.StartAsync(CancellationToken.None));

        Assert.Equal(EngineStatus.Faulted, provider.Status);
        Assert.Equal(CohereRemoteSpeechProvider.MsgInitialConnectFailed, ex.Message);
        Assert.DoesNotContain(secretDetail, ex.Message);
        Assert.Contains(statusEvents, e => e.Status == EngineStatus.Faulted && e.Message == CohereRemoteSpeechProvider.MsgInitialConnectFailed);
        Assert.All(statusEvents, e =>
        {
            if (e.Message is not null) Assert.DoesNotContain(secretDetail, e.Message);
        });
        Assert.True(transport.Disposed);
    }

    [Fact]
    public async Task ServerErrorMessage_FaultsProvider_InterruptsOpenRows_AndNeverLeaksServerMessage()
    {
        const string rawServerError = "RAW_SERVER_CUDA_PATH_SECRET";
        var transport = new FakeCohereRemoteTransport();
        await using var provider = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(), () => transport);

        var statusMessages = new List<string?>();
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captionPending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = new List<CaptionUpdate>();

        provider.StatusChanged += (_, e) =>
        {
            statusMessages.Add(e.Message);
            if (e.Status == EngineStatus.Faulted) faulted.TrySetResult();
        };
        provider.CaptionUpdated += (_, u) =>
        {
            lock (updates) updates.Add(u);
            captionPending.TrySetResult();
        };

        await provider.StartAsync(CancellationToken.None);
        transport.EnqueueServerJson(
            "{\"type\":\"caption\",\"sentence_id\":\"R-0001\",\"source_text\":\"Half\",\"source_state\":\"final\",\"target_text\":null,\"translation_state\":\"pending\"}");
        await captionPending.Task.WaitAsync(TimeSpan.FromSeconds(5));

        transport.EnqueueServerJson($"{{\"type\":\"error\",\"message\":\"{rawServerError}\"}}");
        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(EngineStatus.Faulted, provider.Status);
        Assert.Contains(CohereRemoteSpeechProvider.MsgServerError, statusMessages);
        Assert.All(statusMessages, m =>
        {
            if (m is not null) Assert.DoesNotContain(rawServerError, m);
        });

        var store = new CaptionStore();
        lock (updates)
        {
            foreach (var u in updates) store.Apply(u);
        }
        Assert.Equal(TranslationState.Interrupted, Assert.Single(store.Rows).TranslationState);
    }

    [Fact]
    public async Task SendAudioFailure_TransitionsToFaultedSafely_WithoutLeakingException()
    {
        const string rawSendDetail = "SOCKET_BROKEN_RAW_DETAIL";
        var transport = new FakeCohereRemoteTransport
        {
            ThrowOnSendBinary = new WebSocketException(rawSendDetail),
        };
        await using var provider = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(), () => transport);

        var statusMessages = new List<string?>();
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.StatusChanged += (_, e) =>
        {
            statusMessages.Add(e.Message);
            if (e.Status == EngineStatus.Faulted) faulted.TrySetResult();
        };

        await provider.StartAsync(CancellationToken.None);
        await provider.SendAudioAsync(new AudioChunk(1, TimeSpan.Zero, new byte[320]), CancellationToken.None);
        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(EngineStatus.Faulted, provider.Status);
        Assert.Contains(CohereRemoteSpeechProvider.MsgSendFailed, statusMessages);
        Assert.All(statusMessages, m =>
        {
            if (m is not null) Assert.DoesNotContain(rawSendDetail, m);
        });
    }

    [Fact]
    public async Task ClientWebSocketTransport_RejectsInvalidEndpointWithoutConnecting()
    {
        await using var transport = new ClientWebSocketCohereTransport();
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            transport.ConnectAsync(new Uri("http://127.0.0.1:8790/ws/transcribe"), DefaultTestToken, CancellationToken.None));
        Assert.Contains(CohereRemoteSpeechProvider.MsgInvalidEndpoint, ex.Message);
        Assert.False(transport.IsOpen);
    }

    [Fact]
    public async Task StopAsync_WhenCloseAsyncHangs_TimesOutCloseAndAlwaysDisposesTransport()
    {
        var closeBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeCohereRemoteTransport
        {
            OnCloseAsync = _ =>
            {
                closeCalled.TrySetResult();
                return closeBlocked.Task; // ct를 무시하고 영원히 대기하는 CloseAsync 시뮬레이션
            },
            OnTextSentJson = (t, json) =>
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.GetProperty("type").GetString() == "flush")
                {
                    t.EnqueueServerJson("{\"type\":\"flushed\"}");
                }
            },
        };

        await using var provider = new CohereRemoteSpeechProvider(
            new CohereRemoteOptions(),
            CreateSecrets(),
            () => transport,
            closeTimeout: TimeSpan.FromMilliseconds(50));

        await provider.StartAsync(CancellationToken.None);

        await provider.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(closeCalled.Task.IsCompleted);
        Assert.True(transport.Disposed);
        Assert.Equal(EngineStatus.Stopped, provider.Status);
    }

    [Fact]
    public async Task ConcurrentStartAsync_BlocksDuplicateEntry()
    {
        var connectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int transportCreated = 0;

        await using var provider = new CohereRemoteSpeechProvider(
            new CohereRemoteOptions(),
            CreateSecrets(),
            () =>
            {
                Interlocked.Increment(ref transportCreated);
                return new FakeCohereRemoteTransport
                {
                    OnConnectAsync = async ct =>
                    {
                        connectEntered.TrySetResult();
                        await releaseConnect.Task.WaitAsync(ct);
                    },
                };
            });

        var firstStart = provider.StartAsync(CancellationToken.None);
        await connectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.StartAsync(CancellationToken.None));
        Assert.Equal(1, transportCreated);

        releaseConnect.TrySetResult();
        await firstStart;
        Assert.Equal(EngineStatus.Running, provider.Status);
    }

    [Fact]
    public async Task StopAsync_WhileStartConnectIsPending_PreventsRunningResurrectionAndDisposesTransport()
    {
        var connectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeCohereRemoteTransport
        {
            OnConnectAsync = async _ =>
            {
                connectEntered.TrySetResult();
                await releaseConnect.Task; // StopAsync 이후 연결 완료되는 레이스 시뮬레이션
            },
        };

        await using var provider = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(), () => transport);
        var statuses = new List<EngineStatus>();
        provider.StatusChanged += (_, e) =>
        {
            lock (statuses) statuses.Add(e.Status);
        };

        var startTask = provider.StartAsync(CancellationToken.None);
        await connectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await provider.StopAsync(CancellationToken.None);
        releaseConnect.TrySetResult();
        await startTask;

        Assert.Equal(EngineStatus.Stopped, provider.Status);
        Assert.True(transport.Disposed);
        lock (statuses)
        {
            Assert.DoesNotContain(EngineStatus.Running, statuses);
        }
    }

    [Fact]
    public async Task ConcurrentStopAndDispose_ShareInFlightStopTaskAndAwaitCompletion()
    {
        var flushEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int disposeCount = 0;

        var transport = new FakeCohereRemoteTransport
        {
            OnTextSentAsync = async (t, json, ct) =>
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.GetProperty("type").GetString() == "flush")
                {
                    flushEntered.TrySetResult();
                    await releaseFlush.Task.WaitAsync(ct);
                    t.EnqueueServerJson("{\"type\":\"flushed\"}");
                }
            },
            OnDisposed = () => Interlocked.Increment(ref disposeCount),
        };

        var provider = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(), () => transport);
        await provider.StartAsync(CancellationToken.None);

        var stop1 = provider.StopAsync(CancellationToken.None);
        await flushEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stop2 = provider.StopAsync(CancellationToken.None);
        var disposeTask = provider.DisposeAsync().AsTask();

        Assert.False(stop2.IsCompleted);
        Assert.False(disposeTask.IsCompleted);

        releaseFlush.TrySetResult();
        await Task.WhenAll(stop1, stop2, disposeTask).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, disposeCount);
        Assert.Equal(EngineStatus.Stopped, provider.Status);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => provider.StartAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SendAudio_RacingWithStopAsync_NeverSendsBinaryAfterFlush()
    {
        var firstSendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;
        var orderedEvents = new List<string>();

        var transport = new FakeCohereRemoteTransport
        {
            OnSendBinaryAsync = async (payload, ct) =>
            {
                int idx = Interlocked.Increment(ref sendCount);
                if (idx == 1)
                {
                    firstSendEntered.TrySetResult();
                    await releaseFirstSend.Task.WaitAsync(ct);
                }

                lock (orderedEvents) orderedEvents.Add($"bin:{payload.Length}");
            },
            OnTextSentJson = (t, json) =>
            {
                using var doc = JsonDocument.Parse(json);
                string type = doc.RootElement.GetProperty("type").GetString()!;
                lock (orderedEvents) orderedEvents.Add($"text:{type}");
                if (type == "flush")
                {
                    t.EnqueueServerJson("{\"type\":\"flushed\"}");
                }
            },
        };

        await using var provider = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(), () => transport);
        await provider.StartAsync(CancellationToken.None);

        var send1 = provider.SendAudioAsync(new AudioChunk(1, TimeSpan.Zero, new byte[10]), CancellationToken.None).AsTask();
        await firstSendEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopTask = provider.StopAsync(CancellationToken.None);
        var send2 = provider.SendAudioAsync(new AudioChunk(2, TimeSpan.Zero, new byte[20]), CancellationToken.None).AsTask();

        // StopAsync가 flush를 보내기 전에 먼저 선진입한 send1만 완료된다.
        releaseFirstSend.TrySetResult();
        await Task.WhenAll(send1, stopTask, send2).WaitAsync(TimeSpan.FromSeconds(5));

        int flushIndex = orderedEvents.IndexOf("text:flush");
        Assert.True(flushIndex >= 0);
        Assert.DoesNotContain(orderedEvents.Skip(flushIndex + 1), e => e.StartsWith("bin:", StringComparison.Ordinal));
        Assert.Single(transport.SentBinaries);
    }

    [Fact]
    public async Task StopAsync_WhenFlushSendFails_SkipsFlushTimeoutDrainAndCompletesImmediately()
    {
        var delayCalled = false;
        var transport = new FakeCohereRemoteTransport
        {
            ThrowOnFlushSend = new WebSocketException("flush failed"),
        };

        await using var provider = new CohereRemoteSpeechProvider(
            new CohereRemoteOptions { FlushTimeout = TimeSpan.FromSeconds(30) },
            CreateSecrets(),
            () => transport,
            delayAsync: (_, _) =>
            {
                delayCalled = true;
                return Task.Delay(TimeSpan.FromSeconds(30));
            });

        await provider.StartAsync(CancellationToken.None);
        await provider.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(delayCalled);
        Assert.Equal(EngineStatus.Stopped, provider.Status);
        Assert.True(transport.Disposed);
    }

    [Fact]
    public async Task UnexpectedFlushedWhileRunning_TransitionsToFaultedAndInterruptsOpenRows()
    {
        var transport = new FakeCohereRemoteTransport();
        await using var provider = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(), () => transport);

        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = new List<CaptionUpdate>();
        string? faultMessage = null;

        provider.CaptionUpdated += (_, u) =>
        {
            lock (updates) updates.Add(u);
            pendingArrived.TrySetResult();
        };
        provider.StatusChanged += (_, e) =>
        {
            if (e.Status == EngineStatus.Faulted)
            {
                faultMessage = e.Message;
                faulted.TrySetResult();
            }
        };

        await provider.StartAsync(CancellationToken.None);
        transport.EnqueueServerJson(
            "{\"type\":\"caption\",\"sentence_id\":\"R-0001\",\"source_text\":\"Open\",\"source_state\":\"partial\",\"target_text\":null,\"translation_state\":\"pending\"}");
        await pendingArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        transport.EnqueueServerJson("{\"type\":\"flushed\"}");
        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(EngineStatus.Faulted, provider.Status);
        Assert.Equal(CohereRemoteSpeechProvider.MsgConnectionLost, faultMessage);

        var store = new CaptionStore();
        lock (updates)
        {
            foreach (var u in updates) store.Apply(u);
        }

        var row = Assert.Single(store.Rows);
        Assert.Equal(CaptionState.Interrupted, row.SourceState);
        Assert.Equal(TranslationState.Interrupted, row.TranslationState);
    }

    [Fact]
    public async Task LateCaptionAfterFaulted_IsIgnoredWithoutZombiePartialOrPending()
    {
        var receivePaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondReceive = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int receiveCalls = 0;

        var transport = new FakeCohereRemoteTransport
        {
            ThrowOnSendBinary = new WebSocketException("send failed"),
            OnReceiveOverrideAsync = async ct =>
            {
                int call = Interlocked.Increment(ref receiveCalls);
                if (call == 1)
                {
                    return "{\"type\":\"caption\",\"sentence_id\":\"R-0001\",\"source_text\":\"Initial\",\"source_state\":\"partial\",\"target_text\":null,\"translation_state\":\"pending\"}";
                }

                receivePaused.TrySetResult();
                return await releaseSecondReceive.Task; // Faulted 이후 뒤늦게 도착하는 caption 시뮬레이션
            },
        };

        await using var provider = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(), () => transport);

        var updates = new List<CaptionUpdate>();
        var firstCaption = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        provider.CaptionUpdated += (_, u) =>
        {
            lock (updates) updates.Add(u);
            firstCaption.TrySetResult();
        };
        provider.StatusChanged += (_, e) =>
        {
            if (e.Status == EngineStatus.Faulted) faulted.TrySetResult();
        };

        await provider.StartAsync(CancellationToken.None);
        await firstCaption.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await receivePaused.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await provider.SendAudioAsync(new AudioChunk(1, TimeSpan.Zero, new byte[64]), CancellationToken.None);
        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Faulted로 이미 Interrupted 정리가 끝난 뒤 뒤늦은 Partial/Pending caption이 들어와도 무시된다.
        releaseSecondReceive.TrySetResult(
            "{\"type\":\"caption\",\"sentence_id\":\"R-0002\",\"source_text\":\"Zombie\",\"source_state\":\"partial\",\"target_text\":null,\"translation_state\":\"pending\"}");

        await Task.Delay(50);

        var store = new CaptionStore();
        lock (updates)
        {
            foreach (var u in updates) store.Apply(u);
        }

        var row = Assert.Single(store.Rows);
        Assert.EndsWith("R-0001", row.SentenceId, StringComparison.Ordinal);
        Assert.Equal(CaptionState.Interrupted, row.SourceState);
        Assert.Equal(TranslationState.Interrupted, row.TranslationState);
    }

    [Fact]
    public async Task Constructor_DoesNotQuerySecretStore_UntilStartAsync()
    {
        var secrets = CreateSecrets(DefaultTestToken);
        var transport = new FakeCohereRemoteTransport();
        await using var provider = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), secrets, () => transport);

        Assert.Equal(0, secrets.GetCount);

        await provider.StartAsync(CancellationToken.None);

        Assert.Equal(1, secrets.GetCount);
        Assert.Equal(DefaultTestToken, transport.ConnectedBearerToken);
        Assert.DoesNotContain(DefaultTestToken, transport.SentTexts[0]);
        Assert.Equal(nameof(CohereRemoteSpeechProvider), provider.ToString());
        Assert.DoesNotContain(DefaultTestToken, provider.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task StartAsync_WhenTokenMissingOrBlank_FaultsWithMsgMissingToken_AndAllowsRestart(string? missingToken)
    {
        var secrets = CreateSecrets(missingToken);
        int transportCreated = 0;
        var transport = new FakeCohereRemoteTransport();

        await using var provider = new CohereRemoteSpeechProvider(
            new CohereRemoteOptions(),
            secrets,
            () =>
            {
                Interlocked.Increment(ref transportCreated);
                return transport;
            });

        var statusEvents = new List<EngineStatusChangedEventArgs>();
        provider.StatusChanged += (_, e) => statusEvents.Add(e);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.StartAsync(CancellationToken.None));

        Assert.Equal(CohereRemoteSpeechProvider.MsgMissingToken, ex.Message);
        Assert.Equal(EngineStatus.Faulted, provider.Status);
        Assert.Equal(0, transportCreated);
        Assert.Contains(statusEvents, e => e.Status == EngineStatus.Faulted && e.Message == CohereRemoteSpeechProvider.MsgMissingToken);

        // _connectCts가 누수·잠김되지 않았으므로 토큰 입력 후 즉시 재시작 가능해야 한다.
        secrets.Seed(SecretKeys.RemoteServerToken, DefaultTestToken);
        await provider.StartAsync(CancellationToken.None);

        Assert.Equal(EngineStatus.Running, provider.Status);
        Assert.Equal(1, transportCreated);
        Assert.Equal(DefaultTestToken, transport.ConnectedBearerToken);
    }

    [Fact]
    public async Task StartAsync_WhenSecretStoreThrows_FaultsWithMsgMissingToken_WithoutLeaking_AndAllowsRestart()
    {
        var secrets = CreateSecrets(DefaultTestToken);
        secrets.ThrowOnGet = true;
        int transportCreated = 0;
        var transport = new FakeCohereRemoteTransport();

        await using var provider = new CohereRemoteSpeechProvider(
            new CohereRemoteOptions(),
            secrets,
            () =>
            {
                Interlocked.Increment(ref transportCreated);
                return transport;
            });

        var statusEvents = new List<EngineStatusChangedEventArgs>();
        provider.StatusChanged += (_, e) => statusEvents.Add(e);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.StartAsync(CancellationToken.None));

        Assert.Equal(CohereRemoteSpeechProvider.MsgMissingToken, ex.Message);
        Assert.DoesNotContain("RAW_CREDENTIAL_READ_FAILURE_SECRET", ex.Message);
        Assert.Equal(EngineStatus.Faulted, provider.Status);
        Assert.Equal(0, transportCreated);
        Assert.All(statusEvents, e =>
        {
            if (e.Message is not null) Assert.DoesNotContain("RAW_CREDENTIAL_READ_FAILURE_SECRET", e.Message);
        });

        secrets.ThrowOnGet = false;
        await provider.StartAsync(CancellationToken.None);

        Assert.Equal(EngineStatus.Running, provider.Status);
        Assert.Equal(1, transportCreated);
    }

    [Theory]
    [InlineData("Bearer ali_live_123")]
    [InlineData("ali_live_123\n")]
    [InlineData("ali_live_123\r\n")]
    [InlineData("ali live 123")]
    public async Task StartAsync_WhenTokenFormatInvalid_FaultsWithMsgAuthFailure_WithoutConnecting(string invalidToken)
    {
        var secrets = CreateSecrets(invalidToken);
        int transportCreated = 0;

        await using var provider = new CohereRemoteSpeechProvider(
            new CohereRemoteOptions(),
            secrets,
            () =>
            {
                Interlocked.Increment(ref transportCreated);
                return new FakeCohereRemoteTransport();
            });

        var statusEvents = new List<EngineStatusChangedEventArgs>();
        provider.StatusChanged += (_, e) => statusEvents.Add(e);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.StartAsync(CancellationToken.None));

        Assert.Equal(CohereRemoteSpeechProvider.MsgAuthFailure, ex.Message);
        Assert.DoesNotContain(invalidToken, ex.Message);
        Assert.Equal(EngineStatus.Faulted, provider.Status);
        Assert.Equal(0, transportCreated);
        Assert.Contains(statusEvents, e => e.Status == EngineStatus.Faulted && e.Message == CohereRemoteSpeechProvider.MsgAuthFailure);
        Assert.All(statusEvents, e =>
        {
            if (e.Message is not null) Assert.DoesNotContain(invalidToken, e.Message);
        });
    }

    [Theory]
    [InlineData("ws://ali.oddlink.kr/ws/transcribe")]
    [InlineData("wss://ali.oddlink.kr/ws/transcribe?token=secret")]
    [InlineData("ws://192.168.1.10:8790/ws/transcribe")]
    public async Task StartAsync_BlocksDisallowedEndpointWithoutConnecting(string endpointUrl)
    {
        var secrets = CreateSecrets(DefaultTestToken);
        int transportCreated = 0;

        await using var provider = new CohereRemoteSpeechProvider(
            new CohereRemoteOptions { Endpoint = new Uri(endpointUrl, UriKind.Absolute) },
            secrets,
            () =>
            {
                Interlocked.Increment(ref transportCreated);
                return new FakeCohereRemoteTransport();
            });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.StartAsync(CancellationToken.None));

        Assert.Equal(CohereRemoteSpeechProvider.MsgInvalidEndpoint, ex.Message);
        Assert.Equal(EngineStatus.Faulted, provider.Status);
        Assert.Equal(0, transportCreated);
    }

    [Fact]
    public async Task StartAsync_WhenHandshakeUnauthorized_FaultsWithMsgAuthFailure_AndNeverLeaksToken()
    {
        const string secretToken = "ali_live_super_secret_token_401";
        var transport = new FakeCohereRemoteTransport
        {
            ThrowOnConnect = new UnauthorizedAccessException($"Header Authorization: Bearer {secretToken}"),
        };
        await using var provider = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(secretToken), () => transport);

        var statusEvents = new List<EngineStatusChangedEventArgs>();
        provider.StatusChanged += (_, e) => statusEvents.Add(e);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.StartAsync(CancellationToken.None));

        Assert.Equal(CohereRemoteSpeechProvider.MsgAuthFailure, ex.Message);
        Assert.DoesNotContain(secretToken, ex.Message);
        Assert.Equal(EngineStatus.Faulted, provider.Status);
        Assert.Contains(statusEvents, e => e.Status == EngineStatus.Faulted && e.Message == CohereRemoteSpeechProvider.MsgAuthFailure);
        Assert.All(statusEvents, e =>
        {
            if (e.Message is not null) Assert.DoesNotContain(secretToken, e.Message);
        });
        Assert.True(transport.Disposed);
    }

    [Fact]
    public async Task StartAsync_WhenRateLimited_FaultsWithMsgRateLimited_NotMsgAuthFailure()
    {
        var transport = new FakeCohereRemoteTransport
        {
            ThrowOnConnect = new CohereRateLimitException(CohereRemoteSpeechProvider.MsgRateLimited),
        };
        await using var provider = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(), () => transport);

        var statusEvents = new List<EngineStatusChangedEventArgs>();
        provider.StatusChanged += (_, e) => statusEvents.Add(e);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.StartAsync(CancellationToken.None));

        Assert.Equal(CohereRemoteSpeechProvider.MsgRateLimited, ex.Message);
        Assert.NotEqual(CohereRemoteSpeechProvider.MsgAuthFailure, ex.Message);
        Assert.Equal(EngineStatus.Faulted, provider.Status);
        Assert.Contains(statusEvents, e => e.Status == EngineStatus.Faulted && e.Message == CohereRemoteSpeechProvider.MsgRateLimited);
        Assert.True(transport.Disposed);
    }

    [Fact]
    public async Task ReceiveLoop_WhenRuntimeTokenRevoked4001_FaultsWithMsgAuthFailure()
    {
        var transport = new FakeCohereRemoteTransport
        {
            OnReceiveOverrideAsync = _ => Task.FromException<string?>(
                new UnauthorizedAccessException(CohereRemoteSpeechProvider.MsgAuthFailure)),
        };
        await using var provider = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(), () => transport);

        var faulted = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.StatusChanged += (_, e) =>
        {
            if (e.Status == EngineStatus.Faulted) faulted.TrySetResult(e.Message);
        };

        await provider.StartAsync(CancellationToken.None);
        string? message = await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(EngineStatus.Faulted, provider.Status);
        Assert.Equal(CohereRemoteSpeechProvider.MsgAuthFailure, message);
    }

    [Fact]
    public async Task ReceiveLoop_WhenUnauthorizedDuringStop_TransitionsToStoppedWithoutFault()
    {
        var receiveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReceive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var transport = new FakeCohereRemoteTransport
        {
            OnReceiveOverrideAsync = async _ =>
            {
                receiveEntered.TrySetResult();
                await releaseReceive.Task;
                throw new UnauthorizedAccessException(CohereRemoteSpeechProvider.MsgAuthFailure);
            },
        };
        await using var provider = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(), () => transport);

        var statuses = new List<EngineStatus>();
        provider.StatusChanged += (_, e) =>
        {
            lock (statuses) statuses.Add(e.Status);
        };

        await provider.StartAsync(CancellationToken.None);
        await receiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopTask = provider.StopAsync(CancellationToken.None);
        releaseReceive.TrySetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(EngineStatus.Stopped, provider.Status);
        lock (statuses)
        {
            Assert.DoesNotContain(EngineStatus.Faulted, statuses);
        }
    }

    [Fact]
    public async Task ReceiveLoop_IgnoresPongMessage_AndFaultsWithConnectionLostOnNormalClose()
    {
        var transport = new FakeCohereRemoteTransport();
        await using var provider = new CohereRemoteSpeechProvider(new CohereRemoteOptions(), CreateSecrets(), () => transport);

        var faulted = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var captionArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.StatusChanged += (_, e) =>
        {
            if (e.Status == EngineStatus.Faulted) faulted.TrySetResult(e.Message);
        };
        provider.CaptionUpdated += (_, _) => captionArrived.TrySetResult();

        await provider.StartAsync(CancellationToken.None);
        transport.EnqueueServerJson("{\"type\":\"pong\"}");
        transport.EnqueueServerJson(
            "{\"type\":\"caption\",\"sentence_id\":\"R-0001\",\"source_text\":\"Still alive\",\"source_state\":\"final\",\"target_text\":null,\"translation_state\":\"not_provided\"}");
        await captionArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(EngineStatus.Running, provider.Status);

        // 일반 WebSocket Close (ReceiveTextAsync -> null)는 MsgAuthFailure가 아닌 MsgConnectionLost로 처리된다.
        transport.EnqueueServerClose();
        string? faultMessage = await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(CohereRemoteSpeechProvider.MsgConnectionLost, faultMessage);
        Assert.NotEqual(CohereRemoteSpeechProvider.MsgAuthFailure, faultMessage);
    }

    [Theory]
    [InlineData("ws://ali.oddlink.kr/ws/transcribe")]
    [InlineData("wss://ali.oddlink.kr/ws/transcribe?token=secret")]
    [InlineData("ws://192.168.0.10:8790/ws/transcribe")]
    [InlineData("https://ali.oddlink.kr/ws/transcribe")]
    public async Task ClientWebSocketTransport_BlocksDisallowedEndpointsWithoutConnecting(string endpointUrl)
    {
        await using var transport = new ClientWebSocketCohereTransport();
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            transport.ConnectAsync(new Uri(endpointUrl, UriKind.Absolute), DefaultTestToken, CancellationToken.None));
        Assert.Contains(CohereRemoteSpeechProvider.MsgInvalidEndpoint, ex.Message);
        Assert.False(transport.IsOpen);
    }

    [Theory]
    [InlineData(null, CohereRemoteSpeechProvider.MsgMissingToken)]
    [InlineData("", CohereRemoteSpeechProvider.MsgMissingToken)]
    [InlineData("   ", CohereRemoteSpeechProvider.MsgMissingToken)]
    [InlineData("Bearer ali_live_123", CohereRemoteSpeechProvider.MsgAuthFailure)]
    [InlineData("ali_live_123\n", CohereRemoteSpeechProvider.MsgAuthFailure)]
    public async Task ClientWebSocketTransport_RejectsMissingOrMalformedTokenWithoutConnecting(string? token, string expectedMessage)
    {
        await using var transport = new ClientWebSocketCohereTransport();
        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            transport.ConnectAsync(new Uri("wss://ali.oddlink.kr/ws/transcribe"), token, CancellationToken.None));

        Assert.Equal(expectedMessage, ex.Message);
        if (!string.IsNullOrEmpty(token))
        {
            Assert.DoesNotContain(token, ex.Message);
        }
        Assert.False(transport.IsOpen);
    }

    [Fact]
    public void ClientWebSocketTransport_ToString_DoesNotExposeToken()
    {
        var transport = new ClientWebSocketCohereTransport();
        Assert.Equal(nameof(ClientWebSocketCohereTransport), transport.ToString());
    }

    [Fact]
    public void ClientWebSocketTransport_SocketsHandler_DisablesRedirectsAndPrivateWsProxy()
    {
        using var privateHandler = ClientWebSocketCohereTransport.CreateSocketsHandler(
            new Uri("ws://100.92.119.24:8790/ws/transcribe"));
        Assert.False(privateHandler.AllowAutoRedirect);
        Assert.False(privateHandler.UseProxy);

        using var publicWssHandler = ClientWebSocketCohereTransport.CreateSocketsHandler(
            new Uri("wss://ali.oddlink.kr/ws/transcribe"));
        Assert.False(publicWssHandler.AllowAutoRedirect);
        Assert.True(publicWssHandler.UseProxy);
    }

    [Theory]
    [InlineData(401, "Unauthorized")]
    [InlineData(403, "Forbidden")]
    public async Task ClientWebSocketTransport_Maps401And403Handshake_ToUnauthorizedWithoutLeaking(int statusCode, string reasonPhrase)
    {
        const string secretToken = "ali_live_loopback_secret_401_403";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task<string> serverTask = RunSingleHttpStatusServerAsync(
            listener,
            statusCode,
            reasonPhrase,
            $"X-Debug-Secret: {secretToken}\r\n",
            cts.Token);

        await using var transport = new ClientWebSocketCohereTransport();
        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            transport.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/transcribe"), secretToken, cts.Token));

        string rawRequest = await serverTask;
        Assert.Contains($"Authorization: Bearer {secretToken}", rawRequest, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(CohereRemoteSpeechProvider.MsgAuthFailure, ex.Message);
        Assert.DoesNotContain(secretToken, ex.Message);
        Assert.DoesNotContain(secretToken, transport.ToString());
        Assert.Null(ex.InnerException);
    }

    [Theory]
    [InlineData(429, "Too Many Requests")]
    [InlineData(503, "Service Unavailable")]
    public async Task ClientWebSocketTransport_Maps429And503Handshake_ToRateLimitException(int statusCode, string reasonPhrase)
    {
        const string secretToken = "ali_live_loopback_secret_429_503";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task<string> serverTask = RunSingleHttpStatusServerAsync(
            listener,
            statusCode,
            reasonPhrase,
            "Retry-After: 300\r\n",
            cts.Token);

        await using var transport = new ClientWebSocketCohereTransport();
        var ex = await Assert.ThrowsAsync<CohereRateLimitException>(() =>
            transport.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/transcribe"), secretToken, cts.Token));

        await serverTask;
        Assert.Equal(CohereRemoteSpeechProvider.MsgRateLimited, ex.Message);
        Assert.DoesNotContain("Retry-After", ex.Message);
        Assert.DoesNotContain(secretToken, ex.Message);
        Assert.Null(ex.InnerException);
    }

    [Fact]
    public async Task ClientWebSocketTransport_BlocksHttpRedirect_DoesNotFollowToTarget()
    {
        const string secretToken = "ali_live_redirect_secret_999";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var redirectListener = new TcpListener(IPAddress.Loopback, 0);
        using var targetListener = new TcpListener(IPAddress.Loopback, 0);
        redirectListener.Start();
        targetListener.Start();

        int redirectPort = ((IPEndPoint)redirectListener.LocalEndpoint).Port;
        int targetPort = ((IPEndPoint)targetListener.LocalEndpoint).Port;

        bool targetHit = false;
        Task acceptTargetTask = Task.Run(async () =>
        {
            try
            {
                using var _ = await targetListener.AcceptTcpClientAsync(cts.Token);
                targetHit = true;
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException)
            {
            }
        });

        Task<string> serverTask = RunSingleHttpStatusServerAsync(
            redirectListener,
            302,
            "Found",
            $"Location: ws://127.0.0.1:{targetPort}/ws/transcribe\r\n",
            cts.Token);

        await using var transport = new ClientWebSocketCohereTransport();
        await Assert.ThrowsAsync<WebSocketException>(() =>
            transport.ConnectAsync(new Uri($"ws://127.0.0.1:{redirectPort}/ws/transcribe"), secretToken, cts.Token));

        await serverTask;
        targetListener.Stop();
        await acceptTargetTask;
        Assert.False(targetHit);
    }

    [Fact]
    public async Task ClientWebSocketTransport_RuntimeClose4001_ThrowsUnauthorizedAccessException()
    {
        const string secretToken = "ali_live_runtime_4001_token";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var clientFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task serverTask = RunWebSocketCloseServerAsync(listener, 4001, "token_revoked", clientFinished.Task, cts.Token);

        await using var transport = new ClientWebSocketCohereTransport();
        await transport.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/transcribe"), secretToken, cts.Token);

        var ex = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => transport.ReceiveTextAsync(cts.Token));
        clientFinished.TrySetResult();
        await serverTask;

        Assert.Equal(CohereRemoteSpeechProvider.MsgAuthFailure, ex.Message);
        Assert.DoesNotContain(secretToken, ex.Message);
    }

    [Theory]
    [InlineData(1008, "rate_or_buffer_limit")]
    [InlineData(1000, "idle_timeout")]
    public async Task ClientWebSocketTransport_NormalOr1008Close_ReturnsNullWithoutThrowingAuthFailure(int closeCode, string reason)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var clientFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task serverTask = RunWebSocketCloseServerAsync(listener, closeCode, reason, clientFinished.Task, cts.Token);

        await using var transport = new ClientWebSocketCohereTransport();
        await transport.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/transcribe"), DefaultTestToken, cts.Token);

        string? received = await transport.ReceiveTextAsync(cts.Token);
        clientFinished.TrySetResult();
        await serverTask;

        Assert.Null(received);
    }

    [Theory]
    [InlineData("ws://ali.oddlink.kr/ws/transcribe")]
    [InlineData("wss://ali.oddlink.kr/ws/transcribe?token=leaked")]
    public async Task EngineRegistration_BlocksTamperedDisallowedSettingsUrl(string tamperedUrl)
    {
        var catalog = EngineCatalog.CreateDefault();
        var secrets = CreateSecrets(DefaultTestToken);
        EngineRegistration.RegisterAll(
            catalog,
            () => new AppSettings { RemoteServerUrl = tamperedUrl },
            secrets);

        await using var provider = Assert.IsType<CohereRemoteSpeechProvider>(catalog.Create(EngineIds.Cohere));
        Assert.Equal(0, secrets.GetCount);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.StartAsync(CancellationToken.None));
        Assert.Equal(CohereRemoteSpeechProvider.MsgInvalidEndpoint, ex.Message);
        Assert.Equal(EngineStatus.Faulted, provider.Status);
        Assert.Equal(0, secrets.GetCount);
    }

    private static async Task<string> RunSingleHttpStatusServerAsync(
        TcpListener listener,
        int statusCode,
        string reasonPhrase,
        string extraHeaders,
        CancellationToken ct)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(ct);
        await using NetworkStream stream = client.GetStream();
        string request = await ReadHttpHeadersAsync(stream, ct);
        string response =
            $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n{extraHeaders}Connection: close\r\nContent-Length: 0\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct);
        await stream.FlushAsync(ct);
        return request;
    }

    private static async Task RunWebSocketCloseServerAsync(
        TcpListener listener,
        int closeCode,
        string closeReason,
        Task clientFinished,
        CancellationToken ct)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(ct);
        await using NetworkStream stream = client.GetStream();
        string headers = await ReadHttpHeadersAsync(stream, ct);
        string key = ExtractWebSocketKey(headers);
        string accept = Convert.ToBase64String(
            SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));

        string upgradeResponse =
            $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(upgradeResponse), ct);
        await stream.FlushAsync(ct);

        using var serverWs = WebSocket.CreateFromStream(
            stream,
            isServer: true,
            subProtocol: null,
            keepAliveInterval: Timeout.InfiniteTimeSpan);
        await serverWs.CloseOutputAsync((WebSocketCloseStatus)closeCode, closeReason, ct);
        await clientFinished.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    private static async Task<string> ReadHttpHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        while (ms.Length < 16384)
        {
            int read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                break;
            }

            ms.Write(buffer, 0, read);
            string text = Encoding.ASCII.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                return text;
            }
        }

        return Encoding.ASCII.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static string ExtractWebSocketKey(string requestHeaders)
    {
        foreach (string line in requestHeaders.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            const string prefix = "Sec-WebSocket-Key:";
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return line[prefix.Length..].Trim();
            }
        }

        throw new InvalidOperationException("Missing Sec-WebSocket-Key");
    }

    private static InMemorySecretStore CreateSecrets(string? token = DefaultTestToken)
    {
        var store = new InMemorySecretStore();
        if (token is not null)
        {
            store.Seed(SecretKeys.RemoteServerToken, token);
        }

        return store;
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);
        public bool ThrowOnGet { get; set; }
        public int GetCount { get; private set; }

        public void Seed(string key, string value) => _items[key] = value;

        public string? Get(string key)
        {
            GetCount++;
            if (ThrowOnGet)
            {
                throw new InvalidOperationException("RAW_CREDENTIAL_READ_FAILURE_SECRET");
            }

            return _items.GetValueOrDefault(key);
        }

        public void Set(string key, string value) => _items[key] = value;
        public bool Delete(string key) => _items.Remove(key);
        public bool Exists(string key) => _items.ContainsKey(key);
    }

    private sealed class FakeCohereRemoteTransport : ICohereRemoteTransport
    {
        private readonly Channel<string?> _incoming = Channel.CreateUnbounded<string?>();

        public bool IsOpen { get; private set; }
        public Uri? ConnectedEndpoint { get; private set; }
        public string? ConnectedBearerToken { get; private set; }
        public List<string> SentTexts { get; } = [];
        public List<byte[]> SentBinaries { get; } = [];
        public bool Disposed { get; private set; }
        public Exception? ThrowOnConnect { get; init; }
        public Exception? ThrowOnSendBinary { get; init; }
        public Exception? ThrowOnFlushSend { get; init; }
        public Func<CancellationToken, Task>? OnConnectAsync { get; init; }
        public Func<ReadOnlyMemory<byte>, CancellationToken, Task>? OnSendBinaryAsync { get; init; }
        public Func<FakeCohereRemoteTransport, string, CancellationToken, Task>? OnTextSentAsync { get; init; }
        public Func<CancellationToken, Task>? OnCloseAsync { get; init; }
        public Func<CancellationToken, Task<string?>>? OnReceiveOverrideAsync { get; init; }
        public Action<string>? OnTextSent { get; set; }
        public Action<FakeCohereRemoteTransport, string>? OnTextSentJson { get; init; }
        public Action? OnDisposed { get; init; }

        public async Task ConnectAsync(Uri endpoint, string? bearerToken, CancellationToken ct)
        {
            if (OnConnectAsync is not null)
            {
                await OnConnectAsync(ct);
            }
            else
            {
                ct.ThrowIfCancellationRequested();
            }

            if (ThrowOnConnect is not null)
            {
                throw ThrowOnConnect;
            }

            ConnectedEndpoint = endpoint;
            ConnectedBearerToken = bearerToken;
            IsOpen = true;
        }

        public async Task SendTextAsync(string json, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (ThrowOnFlushSend is not null && json.Contains("\"flush\"", StringComparison.Ordinal))
            {
                throw ThrowOnFlushSend;
            }

            SentTexts.Add(json);
            OnTextSent?.Invoke(json);
            OnTextSentJson?.Invoke(this, json);
            if (OnTextSentAsync is not null)
            {
                await OnTextSentAsync(this, json, ct);
            }
        }

        public async ValueTask SendBinaryAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (ThrowOnSendBinary is not null)
            {
                throw ThrowOnSendBinary;
            }

            if (OnSendBinaryAsync is not null)
            {
                await OnSendBinaryAsync(payload, ct);
            }

            SentBinaries.Add(payload.ToArray());
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken ct)
        {
            if (OnReceiveOverrideAsync is not null)
            {
                return await OnReceiveOverrideAsync(ct).ConfigureAwait(false);
            }

            if (await _incoming.Reader.WaitToReadAsync(ct).ConfigureAwait(false)
                && _incoming.Reader.TryRead(out var msg))
            {
                return msg;
            }

            return null;
        }

        public async Task CloseAsync(CancellationToken ct)
        {
            IsOpen = false;
            _incoming.Writer.TryComplete();
            if (OnCloseAsync is not null)
            {
                await OnCloseAsync(ct);
            }
        }

        public ValueTask DisposeAsync()
        {
            IsOpen = false;
            Disposed = true;
            _incoming.Writer.TryComplete();
            OnDisposed?.Invoke();
            return ValueTask.CompletedTask;
        }

        public void EnqueueServerJson(string json) => _incoming.Writer.TryWrite(json);
        public void EnqueueServerClose() => _incoming.Writer.TryComplete();
    }
}
