using System.Net.WebSockets;
using System.Threading.Channels;
using Ali.Core.Audio;
using Ali.Core.Captions;
using Ali.Core.Engines;
using Ali.Engines.Secrets;
using Ali.Engines.Soniox;

namespace Ali.Engines.Tests;

public sealed class SonioxSpeechProviderTests
{
    [Fact]
    public async Task Start_MissingApiKey_BlocksConnectionAndSetsFaulted()
    {
        var secrets = new InMemorySecretStore();
        int transportCreated = 0;

        await using var provider = new SonioxSpeechProvider(
            new SonioxOptions(),
            secrets,
            transportFactory: () =>
            {
                Interlocked.Increment(ref transportCreated);
                return new FakeSonioxTransport();
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.StartAsync(CancellationToken.None));
        Assert.Equal(0, transportCreated);
        Assert.Equal(EngineStatus.Faulted, provider.Status);
    }

    [Fact]
    public async Task Start_ValidKey_ConnectsWithHeaderAndSendsConfig()
    {
        const string fakeKey = "sk-test-never-leak-12345";
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretKeys.SonioxApiKey, fakeKey);

        var transport = new FakeSonioxTransport();
        await using var provider = new SonioxSpeechProvider(
            new SonioxOptions { Model = "stt-rt-v6" },
            secrets,
            transportFactory: () => transport);

        await provider.StartAsync(CancellationToken.None);

        Assert.Equal(EngineStatus.Running, provider.Status);
        Assert.Equal(fakeKey, transport.ConnectedApiKey);
        Assert.Single(transport.SentTexts);
        Assert.Contains("\"stt-rt-v6\"", transport.SentTexts[0]);
        Assert.DoesNotContain(fakeKey, transport.SentTexts[0]);

        await provider.StopAsync(CancellationToken.None);
        Assert.Equal(EngineStatus.Stopped, provider.Status);
    }

    [Fact]
    public async Task AuthError401_FaultsWithoutRetry_AndNeverLeaksKeyInMessages()
    {
        const string fakeKey = "sk-secret-key-xyz-999";
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretKeys.SonioxApiKey, fakeKey);

        int transportCount = 0;
        var transport = new FakeSonioxTransport();
        var faulted = new TaskCompletionSource<EngineStatusChangedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var provider = new SonioxSpeechProvider(
            new SonioxOptions { MaxReconnectAttempts = 3 },
            secrets,
            transportFactory: () =>
            {
                Interlocked.Increment(ref transportCount);
                return transport;
            },
            delayAsync: (_, _) => Task.CompletedTask);

        var statusMessages = new List<string?>();
        provider.StatusChanged += (_, e) =>
        {
            statusMessages.Add(e.Message);
            if (e.Status == EngineStatus.Faulted)
            {
                faulted.TrySetResult(e);
            }
        };

        await provider.StartAsync(CancellationToken.None);
        transport.EnqueueServerJson(
            "{\"error_code\":401,\"error_type\":\"authentication_error\",\"error_message\":\"RAW_SERVER_SECRET_DETAIL\"}");

        var args = await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, transportCount);
        Assert.Equal(SonioxErrorClassifier.MsgAuthFailure, args.Message);
        Assert.DoesNotContain(fakeKey, provider.ToString());
        Assert.All(statusMessages, m =>
        {
            if (m is not null)
            {
                Assert.DoesNotContain(fakeKey, m);
                Assert.DoesNotContain("RAW_SERVER_SECRET_DETAIL", m);
            }
        });
    }

    [Fact]
    public async Task TransientDisconnect_RetriesWithExponentialBackoff_StopsAtMaxAttempts()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretKeys.SonioxApiKey, "sk-valid");

        int connectCalls = 0;
        var firstTransport = new FakeSonioxTransport();
        var recordedDelays = new List<TimeSpan>();
        var statuses = new List<EngineStatus>();
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var provider = new SonioxSpeechProvider(
            new SonioxOptions
            {
                MaxReconnectAttempts = 3,
                InitialBackoff = TimeSpan.FromSeconds(1),
                MaxBackoff = TimeSpan.FromSeconds(16)
            },
            secrets,
            transportFactory: () =>
            {
                int call = Interlocked.Increment(ref connectCalls);
                if (call == 1)
                {
                    return firstTransport;
                }

                return new FakeSonioxTransport { ThrowOnConnect = new WebSocketException("down") };
            },
            delayAsync: (d, _) =>
            {
                lock (recordedDelays)
                {
                    recordedDelays.Add(d);
                }

                return Task.CompletedTask;
            });

        provider.StatusChanged += (_, e) =>
        {
            lock (statuses)
            {
                statuses.Add(e.Status);
            }

            if (e.Status == EngineStatus.Faulted)
            {
                faulted.TrySetResult();
            }
        };

        await provider.StartAsync(CancellationToken.None);
        firstTransport.EnqueueServerJson("{\"error_code\":503,\"error_type\":\"service_unavailable\"}");

        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(4, connectCalls); // 초기 1회 + 재시도 3회 (무한 재시도 안 함)
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], recordedDelays);
        Assert.Contains(EngineStatus.Reconnecting, statuses);
        Assert.Equal(EngineStatus.Faulted, provider.Status);
    }

    [Fact]
    public async Task MaxDuration413_OpensNewSession_PreservesSentenceIdCounter()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretKeys.SonioxApiKey, "sk-valid");

        var t1 = new FakeSonioxTransport();
        var t2 = new FakeSonioxTransport();
        int idx = 0;
        var secondConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        t2.OnConnected = () => secondConnected.TrySetResult();

        await using var provider = new SonioxSpeechProvider(
            new SonioxOptions(),
            secrets,
            transportFactory: () => Interlocked.Increment(ref idx) == 1 ? t1 : t2,
            delayAsync: (_, _) => Task.CompletedTask);

        var received = new List<CaptionSegment>();
        var secondFinal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.CaptionUpdated += (_, u) =>
        {
            lock (received)
            {
                received.AddRange(u.Segments);
                if (received.Count(s => s.SourceState == CaptionState.Final) >= 2)
                {
                    secondFinal.TrySetResult();
                }
            }
        };

        await provider.StartAsync(CancellationToken.None);

        t1.EnqueueServerJson(
            "{\"tokens\":[{\"text\":\"First.\",\"is_final\":true,\"translation_status\":\"original\",\"start_ms\":0,\"end_ms\":200},{\"text\":\"첫째.\",\"is_final\":true,\"translation_status\":\"translation\"},{\"text\":\"<end>\",\"is_final\":true,\"translation_status\":\"none\"}]}");
        t1.EnqueueServerJson("{\"error_code\":413,\"error_type\":\"max_duration_reached\"}");

        await secondConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        t2.EnqueueServerJson(
            "{\"tokens\":[{\"text\":\"Second.\",\"is_final\":true,\"translation_status\":\"original\",\"start_ms\":0,\"end_ms\":200},{\"text\":\"둘째.\",\"is_final\":true,\"translation_status\":\"translation\"},{\"text\":\"<end>\",\"is_final\":true,\"translation_status\":\"none\"}]}");

        await secondFinal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await provider.StopAsync(CancellationToken.None);

        var finals = received.Where(s => s.SourceState == CaptionState.Final).ToList();
        Assert.Equal(2, finals.Count);
        Assert.EndsWith("S-0001", finals[0].SentenceId);
        Assert.EndsWith("S-0002", finals[1].SentenceId);
    }

    [Fact]
    public async Task Stop_SendsEmptyTextFrame_WaitsForFinishedAndDeliversTrailingFinal()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretKeys.SonioxApiKey, "sk-valid");

        var transport = new FakeSonioxTransport();
        transport.OnEndOfStream = () =>
        {
            // 공식 계약: 빈 Text 프레임 수신 후 마지막 확정 토큰과 finished:true를 내려보냄
            transport.EnqueueServerJson(
                "{\"tokens\":[{\"text\":\" done.\",\"is_final\":true,\"translation_status\":\"original\",\"start_ms\":200,\"end_ms\":400},{\"text\":\"진행 완료.\",\"is_final\":true,\"translation_status\":\"translation\"}],\"finished\":true}");
        };

        await using var provider = new SonioxSpeechProvider(
            new SonioxOptions(),
            secrets,
            transportFactory: () => transport);

        var partialSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = new List<CaptionSegment>();
        provider.CaptionUpdated += (_, u) =>
        {
            lock (updates)
            {
                updates.AddRange(u.Segments);
                partialSeen.TrySetResult();
            }
        };

        await provider.StartAsync(CancellationToken.None);
        transport.EnqueueServerJson(
            "{\"tokens\":[{\"text\":\"In progress\",\"is_final\":true,\"translation_status\":\"original\",\"start_ms\":0,\"end_ms\":200}]}");
        await partialSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await provider.StopAsync(CancellationToken.None);

        Assert.True(transport.EndOfStreamSent);
        Assert.Contains(updates, s =>
            s.SourceState == CaptionState.Final
            && s.TranslationState == TranslationState.Final
            && s.SourceText == "In progress done."
            && s.TargetText == "진행 완료.");
    }

    [Fact]
    public void ClientWebSocketSonioxTransport_CreateEndOfStreamFrame_IsEmptyTextFrame()
    {
        var frame = ClientWebSocketSonioxTransport.CreateEndOfStreamFrame();

        Assert.True(frame.Payload.IsEmpty);
        Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
        Assert.True(frame.EndOfMessage);
    }

    [Fact]
    public async Task Stop_DuringReconnectBackoff_CancelsImmediatelyAndDoesNotOpenNewConnection()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretKeys.SonioxApiKey, "sk-valid");

        int connectCalls = 0;
        var t1 = new FakeSonioxTransport();
        var backoffEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backoffCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var provider = new SonioxSpeechProvider(
            new SonioxOptions { MaxReconnectAttempts = 5 },
            secrets,
            transportFactory: () =>
            {
                int n = Interlocked.Increment(ref connectCalls);
                return n == 1 ? t1 : new FakeSonioxTransport();
            },
            delayAsync: async (_, ct) =>
            {
                backoffEntered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    backoffCanceled.TrySetResult();
                    throw;
                }
            });

        await provider.StartAsync(CancellationToken.None);
        t1.EnqueueServerJson("{\"error_code\":503,\"error_type\":\"service_unavailable\"}");
        await backoffEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 백오프 대기 중 StopAsync 호출 → 즉시 취소되고 새 연결을 시도하지 않아야 함
        await provider.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1));
        await backoffCanceled.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(1, connectCalls);
        Assert.Equal(EngineStatus.Stopped, provider.Status);
    }

    [Fact]
    public async Task Stop_WhileReconnectConnectInFlight_ClosesNewConnectionAndStaysStopped()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretKeys.SonioxApiKey, "sk-valid");

        int connectCalls = 0;
        var t1 = new FakeSonioxTransport();
        var t2ConnectEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseT2Connect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var t2 = new FakeSonioxTransport
        {
            IgnoreCancelOnSendText = true,
            BlockOnConnect = async _ =>
            {
                t2ConnectEntered.TrySetResult();
                // 취소를 무시하고 완료되는 경합 상황을 시뮬레이션 → TryActivateReconnectedTransport 경로까지 도달
                await releaseT2Connect.Task;
            }
        };

        await using var provider = new SonioxSpeechProvider(
            new SonioxOptions { MaxReconnectAttempts = 3 },
            secrets,
            transportFactory: () => Interlocked.Increment(ref connectCalls) == 1 ? t1 : t2,
            delayAsync: (_, _) => Task.CompletedTask);

        await provider.StartAsync(CancellationToken.None);
        t1.EnqueueServerJson("{\"error_code\":503,\"error_type\":\"service_unavailable\"}");
        await t2ConnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopTask = provider.StopAsync(CancellationToken.None);
        releaseT2Connect.TrySetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, connectCalls);
        Assert.Single(t2.SentTexts); // 설정 전송까지 통과해 TryActivateReconnectedTransport에서 거부·정리됨을 검증
        Assert.True(t2.Disposed);
        Assert.Equal(EngineStatus.Stopped, provider.Status);
    }

    [Fact]
    public async Task ReconnectLoop_ServerAcceptsThenErrorsRepeatedly_StopsAtMaxAttemptsAndFaults()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretKeys.SonioxApiKey, "sk-valid");

        int connectCalls = 0;
        var delays = new List<TimeSpan>();
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var provider = new SonioxSpeechProvider(
            new SonioxOptions
            {
                MaxReconnectAttempts = 3,
                InitialBackoff = TimeSpan.FromSeconds(1),
                MaxBackoff = TimeSpan.FromSeconds(16)
            },
            secrets,
            transportFactory: () =>
            {
                Interlocked.Increment(ref connectCalls);
                var t = new FakeSonioxTransport();
                t.OnConnected = () =>
                    t.EnqueueServerJson("{\"error_code\":503,\"error_type\":\"service_unavailable\"}");
                return t;
            },
            delayAsync: (d, _) =>
            {
                lock (delays) { delays.Add(d); }
                return Task.CompletedTask;
            });

        provider.StatusChanged += (_, e) =>
        {
            if (e.Status == EngineStatus.Faulted)
            {
                faulted.TrySetResult();
            }
        };

        await provider.StartAsync(CancellationToken.None);
        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 초기 1회 + 재시도 3회 뒤 반드시 중단(무한 재연결 방지)
        Assert.Equal(4, connectCalls);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], delays);
        Assert.Equal(EngineStatus.Faulted, provider.Status);
    }

    [Fact]
    public async Task Stop_CanceledMidDrain_StillDisposesTransportAndStopsReceiveLoop()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretKeys.SonioxApiKey, "sk-valid");

        var transport = new FakeSonioxTransport { AutoCloseOnEndOfStream = false };
        await using var provider = new SonioxSpeechProvider(
            new SonioxOptions(),
            secrets,
            transportFactory: () => transport);

        await provider.StartAsync(CancellationToken.None);

        using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.StopAsync(stopCts.Token));

        Assert.True(transport.Disposed);
        Assert.Equal(EngineStatus.Stopped, provider.Status);
    }

    [Fact]
    public async Task CaptionSubscriberThrows_DoesNotTriggerReconnectOrFault()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretKeys.SonioxApiKey, "sk-valid");

        int transportCount = 0;
        var transport = new FakeSonioxTransport();
        await using var provider = new SonioxSpeechProvider(
            new SonioxOptions(),
            secrets,
            transportFactory: () =>
            {
                Interlocked.Increment(ref transportCount);
                return transport;
            });

        var secondSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int seen = 0;
        provider.CaptionUpdated += (_, _) =>
        {
            int n = Interlocked.Increment(ref seen);
            if (n == 1)
            {
                throw new InvalidOperationException("UI subscriber error");
            }

            secondSeen.TrySetResult();
        };

        await provider.StartAsync(CancellationToken.None);
        transport.EnqueueServerJson("{\"tokens\":[{\"text\":\"one\",\"is_final\":true,\"translation_status\":\"original\",\"start_ms\":0,\"end_ms\":100}]}");
        transport.EnqueueServerJson("{\"tokens\":[{\"text\":\" two\",\"is_final\":true,\"translation_status\":\"original\",\"start_ms\":100,\"end_ms\":200}]}");

        await secondSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, transportCount);
        Assert.Equal(EngineStatus.Running, provider.Status);
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _map = new(StringComparer.Ordinal);
        public string? Get(string key) => _map.TryGetValue(key, out var v) ? v : null;
        public void Set(string key, string value) => _map[key] = value;
        public bool Delete(string key) => _map.Remove(key);
        public bool Exists(string key) => _map.ContainsKey(key);
    }

    private sealed class FakeSonioxTransport : ISonioxTransport
    {
        private readonly Channel<string?> _incoming = Channel.CreateUnbounded<string?>();
        public bool IsOpen { get; private set; }
        public string? ConnectedApiKey { get; private set; }
        public List<string> SentTexts { get; } = [];
        public bool EndOfStreamSent { get; private set; }
        public bool AutoCloseOnEndOfStream { get; init; } = true;
        public bool IgnoreCancelOnSendText { get; init; }
        public bool Disposed { get; private set; }
        public Exception? ThrowOnConnect { get; init; }
        public Func<CancellationToken, Task>? BlockOnConnect { get; init; }
        public Action? OnConnected { get; set; }
        public Action? OnEndOfStream { get; set; }

        public async Task ConnectAsync(Uri endpoint, string apiKey, CancellationToken ct)
        {
            if (BlockOnConnect is not null)
            {
                await BlockOnConnect(ct);
            }
            else
            {
                ct.ThrowIfCancellationRequested();
            }

            if (ThrowOnConnect is not null)
            {
                throw ThrowOnConnect;
            }

            ConnectedApiKey = apiKey;
            IsOpen = true;
            OnConnected?.Invoke();
        }

        public Task SendTextAsync(string json, CancellationToken ct)
        {
            if (!IgnoreCancelOnSendText)
            {
                ct.ThrowIfCancellationRequested();
            }

            SentTexts.Add(json);
            return Task.CompletedTask;
        }

        public ValueTask SendAudioAsync(ReadOnlyMemory<byte> pcm16, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public Task SendEndOfStreamAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            EndOfStreamSent = true;
            OnEndOfStream?.Invoke();
            if (AutoCloseOnEndOfStream)
            {
                _incoming.Writer.TryWrite(null);
            }

            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken ct)
        {
            if (await _incoming.Reader.WaitToReadAsync(ct).ConfigureAwait(false)
                && _incoming.Reader.TryRead(out var msg))
            {
                return msg;
            }

            return null;
        }

        public Task CloseAsync(CancellationToken ct)
        {
            IsOpen = false;
            _incoming.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsOpen = false;
            Disposed = true;
            _incoming.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        public void EnqueueServerJson(string json) => _incoming.Writer.TryWrite(json);
    }
}
