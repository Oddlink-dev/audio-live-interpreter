using Ali.Core.Audio;
using Ali.Core.Captions;
using Ali.Core.Engines;
using Ali.Engines.Vad;
using Ali.Engines.Whisper;

namespace Ali.Engines.Tests;

public sealed class WhisperSpeechProviderTests
{
    private const int BytesPerSecond = 16000 * 2;

    [Fact]
    public async Task Start_MissingModelPath_SetsFaultedAndThrows()
    {
        await using var provider = new WhisperSpeechProvider(new WhisperOptions { ModelPath = "" });
        EngineStatusChangedEventArgs? lastStatus = null;
        provider.StatusChanged += (_, e) => lastStatus = e;

        await Assert.ThrowsAsync<FileNotFoundException>(() => provider.StartAsync(CancellationToken.None));
        Assert.Equal(EngineStatus.Faulted, provider.Status);
        Assert.NotNull(lastStatus);
        Assert.Equal(EngineStatus.Faulted, lastStatus.Status);
        Assert.Equal(WhisperSpeechProvider.MsgMissingModel, lastStatus.Message);
        Assert.False(string.IsNullOrWhiteSpace(WhisperSpeechProvider.MsgInitFailed));
        Assert.False(string.IsNullOrWhiteSpace(WhisperSpeechProvider.MsgInferenceFailed));
    }

    [Fact]
    public async Task Start_NonExistentModelFile_DoesNotDownload_SetsFaulted()
    {
        string missingPath = Path.Combine(Path.GetTempPath(), $"ali-missing-{Guid.NewGuid():N}.bin");
        await using var provider = new WhisperSpeechProvider(new WhisperOptions { ModelPath = missingPath });

        await Assert.ThrowsAsync<FileNotFoundException>(() => provider.StartAsync(CancellationToken.None));
        Assert.Equal(EngineStatus.Faulted, provider.Status);
        Assert.False(File.Exists(missingPath));
    }

    [Fact]
    public async Task SendAudio_SpeechAndSilence_EmitsPartialThenFinalWithNullTarget()
    {
        var transcriber = new FakeWhisperTranscriber((_, isFinal) =>
            isFinal ? Task.FromResult("Hello world.") : Task.FromResult("Hello"));
        var options = new WhisperOptions
        {
            ModelPath = "unused-in-fake",
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(320),
                PartialInterval = TimeSpan.FromMilliseconds(640)
            }
        };

        await using var provider = new WhisperSpeechProvider(options, _ => transcriber);
        var updates = new List<CaptionUpdate>();
        var finalReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.CaptionUpdated += (_, u) =>
        {
            lock (updates)
            {
                updates.Add(u);
                if (u.Segments.Any(s => s.SourceState == CaptionState.Final))
                {
                    finalReceived.TrySetResult();
                }
            }
        };

        await provider.StartAsync(CancellationToken.None);

        var cursor = new AudioCursor();
        await SendAsync(provider, cursor, ms: 640, amplitude: 0.1f);
        await WaitUntilAsync(() => { lock (updates) return updates.Count >= 1; });
        await SendAsync(provider, cursor, ms: 320, amplitude: 0f);

        await finalReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await provider.StopAsync(CancellationToken.None);

        Assert.Equal(2, updates.Count);
        var partial = updates[0].Segments[0];
        var final = updates[1].Segments[0];

        Assert.Equal(partial.SentenceId, final.SentenceId);
        Assert.Equal(CaptionState.Partial, partial.SourceState);
        Assert.Equal(CaptionState.Final, final.SourceState);
        Assert.Equal("Hello", partial.SourceText);
        Assert.Equal("Hello world.", final.SourceText);
        Assert.Null(partial.TargetText);
        Assert.Null(final.TargetText);
        Assert.Equal(TranslationState.NotProvided, partial.TranslationState);
        Assert.Equal(TranslationState.NotProvided, final.TranslationState);
        Assert.Equal("Whisper", final.EngineName);
        Assert.NotNull(final.AudioStart);
        Assert.NotNull(final.AudioEnd);
    }

    [Fact]
    public async Task SendAudio_SlowTranscriber_SkipsPartialTicksButDeliversFinal()
    {
        var firstPartialStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPartial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int partialCalls = 0;
        int finalCalls = 0;

        var transcriber = new FakeWhisperTranscriber(async (_, isFinal) =>
        {
            if (!isFinal)
            {
                int count = Interlocked.Increment(ref partialCalls);
                if (count == 1)
                {
                    firstPartialStarted.TrySetResult();
                    await releaseFirstPartial.Task;
                }

                return $"partial-{count}";
            }

            Interlocked.Increment(ref finalCalls);
            return "final-text";
        });

        var options = new WhisperOptions
        {
            ModelPath = "unused-in-fake",
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(320),
                PartialInterval = TimeSpan.FromMilliseconds(320)
            }
        };

        await using var provider = new WhisperSpeechProvider(options, _ => transcriber);
        var finalArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.CaptionUpdated += (_, u) =>
        {
            if (u.Segments.Any(s => s.SourceState == CaptionState.Final))
            {
                finalArrived.TrySetResult();
            }
        };

        await provider.StartAsync(CancellationToken.None);

        var cursor = new AudioCursor();
        // 1차 Partial 트리거
        await SendAsync(provider, cursor, ms: 320, amplitude: 0.1f);
        await firstPartialStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 워커가 바쁜 동안 2개 Partial 틱(640ms) 통과 → 건너뛰어야 함
        await SendAsync(provider, cursor, ms: 640, amplitude: 0.1f);
        // 무음으로 Final 트리거
        await SendAsync(provider, cursor, ms: 320, amplitude: 0f);

        releaseFirstPartial.TrySetResult();
        await finalArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await provider.StopAsync(CancellationToken.None);

        Assert.Equal(1, partialCalls);
        Assert.Equal(1, finalCalls);
    }

    [Fact]
    public async Task TwoInstances_ProduceDisjointSentenceIds()
    {
        var options = new WhisperOptions
        {
            ModelPath = "unused",
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(320),
                PartialInterval = TimeSpan.FromSeconds(10)
            }
        };

        await using var p1 = new WhisperSpeechProvider(options, _ => new FakeWhisperTranscriber((_, _) => Task.FromResult("one")));
        await using var p2 = new WhisperSpeechProvider(options, _ => new FakeWhisperTranscriber((_, _) => Task.FromResult("two")));

        string? id1 = null;
        string? id2 = null;
        var tcs1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tcs2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        p1.CaptionUpdated += (_, u) => { id1 = u.Segments[0].SentenceId; tcs1.TrySetResult(); };
        p2.CaptionUpdated += (_, u) => { id2 = u.Segments[0].SentenceId; tcs2.TrySetResult(); };

        await p1.StartAsync(CancellationToken.None);
        await p2.StartAsync(CancellationToken.None);

        var c1 = new AudioCursor();
        var c2 = new AudioCursor();
        await SendAsync(p1, c1, ms: 320, amplitude: 0.1f);
        await SendAsync(p1, c1, ms: 320, amplitude: 0f);
        await SendAsync(p2, c2, ms: 320, amplitude: 0.1f);
        await SendAsync(p2, c2, ms: 320, amplitude: 0f);

        await Task.WhenAll(tcs1.Task, tcs2.Task).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(id1);
        Assert.NotNull(id2);
        Assert.NotEqual(id1, id2);
    }

    [Fact]
    public async Task Stop_FlushesPendingUtteranceAndEmitsFinal()
    {
        var transcriber = new FakeWhisperTranscriber((_, _) => Task.FromResult("flushed utterance"));
        var options = new WhisperOptions
        {
            ModelPath = "unused",
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(640),
                PartialInterval = TimeSpan.FromSeconds(10)
            }
        };

        await using var provider = new WhisperSpeechProvider(options, _ => transcriber);
        var received = new List<CaptionSegment>();
        provider.CaptionUpdated += (_, u) => { lock (received) { received.AddRange(u.Segments); } };

        await provider.StartAsync(CancellationToken.None);
        var cursor = new AudioCursor();
        // 무음 hangover 없이 발화만 입력한 뒤 바로 StopAsync
        await SendAsync(provider, cursor, ms: 640, amplitude: 0.1f);
        await provider.StopAsync(CancellationToken.None);

        var final = Assert.Single(received);
        Assert.Equal(CaptionState.Final, final.SourceState);
        Assert.Equal("flushed utterance", final.SourceText);
        Assert.Equal(TranslationState.NotProvided, final.TranslationState);
    }

    [Fact]
    public async Task Stop_CanceledMidDrain_StillDisposesTranscriber()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transcriber = new FakeWhisperTranscriber(async (_, _, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return "never";
        });
        var options = new WhisperOptions
        {
            ModelPath = "unused",
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(320),
                PartialInterval = TimeSpan.FromSeconds(10)
            }
        };

        await using var provider = new WhisperSpeechProvider(options, _ => transcriber);
        await provider.StartAsync(CancellationToken.None);

        var cursor = new AudioCursor();
        // 1번째 Final은 워커에서 블로킹, 2번째 Final은 큐에 대기 상태로 남겨 정지 시 버린 수 집계를 확인한다
        await SendAsync(provider, cursor, ms: 320, amplitude: 0.1f);
        await SendAsync(provider, cursor, ms: 320, amplitude: 0f);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await SendAsync(provider, cursor, ms: 320, amplitude: 0.1f);
        await SendAsync(provider, cursor, ms: 320, amplitude: 0f);

        using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.StopAsync(stopCts.Token));

        Assert.True(transcriber.Disposed);
        Assert.Equal(EngineStatus.Stopped, provider.Status);
        Assert.True(provider.DroppedFinalCount >= 1);
    }

    [Fact]
    public async Task CaptionSubscriberThrows_DoesNotFaultWorker()
    {
        var transcriber = new FakeWhisperTranscriber((_, _) => Task.FromResult("ok"));
        var options = new WhisperOptions
        {
            ModelPath = "unused",
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(320),
                PartialInterval = TimeSpan.FromSeconds(10)
            }
        };

        await using var provider = new WhisperSpeechProvider(options, _ => transcriber);
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.CaptionUpdated += (_, _) =>
        {
            called.TrySetResult();
            throw new InvalidOperationException("subscriber crash");
        };

        await provider.StartAsync(CancellationToken.None);
        var cursor = new AudioCursor();
        await SendAsync(provider, cursor, ms: 320, amplitude: 0.1f);
        await SendAsync(provider, cursor, ms: 320, amplitude: 0f);

        await called.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        Assert.Equal(EngineStatus.Running, provider.Status);
    }

    [Fact]
    public async Task SlowPartial_IsPreemptedWhenFinalArrives_DoesNotBlockFinal()
    {
        var partialEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var partialCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalEmitted = new TaskCompletionSource<CaptionSegment>(TaskCreationOptions.RunContinuationsAsynchronously);

        var transcriber = new FakeWhisperTranscriber(async (_, isFinal, ct) =>
        {
            if (!isFinal)
            {
                partialEntered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    partialCanceled.TrySetResult();
                    throw;
                }

                return "never";
            }

            return "final arrived cleanly";
        });

        var options = new WhisperOptions
        {
            ModelPath = "unused",
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(320),
                PartialInterval = TimeSpan.FromMilliseconds(320)
            }
        };

        await using var provider = new WhisperSpeechProvider(options, _ => transcriber);
        provider.CaptionUpdated += (_, u) =>
        {
            var final = u.Segments.FirstOrDefault(s => s.SourceState == CaptionState.Final);
            if (final is not null)
            {
                finalEmitted.TrySetResult(final);
            }
        };

        await provider.StartAsync(CancellationToken.None);
        var cursor = new AudioCursor();
        await SendAsync(provider, cursor, ms: 320, amplitude: 0.1f);
        await partialEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 무음 hangover로 Final 발생 → 진행 중 Partial이 즉시 취소되고 Final이 지체 없이 처리되어야 함
        await SendAsync(provider, cursor, ms: 320, amplitude: 0f);

        await partialCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var seg = await finalEmitted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("final arrived cleanly", seg.SourceText);
        Assert.Equal(EngineStatus.Running, provider.Status);
    }

    [Fact]
    public async Task Stop_PreemptsRunningPartialAndProcessesPendingFinals()
    {
        var partialEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transcriber = new FakeWhisperTranscriber(async (_, isFinal, ct) =>
        {
            if (!isFinal)
            {
                partialEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return "stuck-partial";
            }

            return "drained final on stop";
        });

        var options = new WhisperOptions
        {
            ModelPath = "unused",
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(640),
                PartialInterval = TimeSpan.FromMilliseconds(320)
            }
        };

        await using var provider = new WhisperSpeechProvider(options, _ => transcriber);
        var finals = new List<CaptionSegment>();
        provider.CaptionUpdated += (_, u) =>
        {
            lock (finals)
            {
                finals.AddRange(u.Segments.Where(s => s.SourceState == CaptionState.Final));
            }
        };

        await provider.StartAsync(CancellationToken.None);
        var cursor = new AudioCursor();
        // Partial이 무기한 실행 중인 상태에서 hangover 없이 곧바로 StopAsync 호출 → Flush된 Final이 처리되어야 함
        await SendAsync(provider, cursor, ms: 320, amplitude: 0.1f);
        await partialEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await provider.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

        var final = Assert.Single(finals);
        Assert.Equal("drained final on stop", final.SourceText);
    }

    [Fact]
    public async Task Partial_CollapsesFourOrMoreConsecutiveRepeatedWords()
    {
        var transcriber = new FakeWhisperTranscriber((_, isFinal) =>
            Task.FromResult(isFinal
                ? "We decided to postpone the launch."
                : "We decided to post post post post post post"));

        var options = new WhisperOptions
        {
            ModelPath = "unused",
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(320),
                PartialInterval = TimeSpan.FromMilliseconds(320)
            }
        };

        await using var provider = new WhisperSpeechProvider(options, _ => transcriber);
        var updates = new List<CaptionSegment>();
        var finalSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.CaptionUpdated += (_, u) =>
        {
            lock (updates)
            {
                updates.AddRange(u.Segments);
                if (u.Segments.Any(s => s.SourceState == CaptionState.Final))
                {
                    finalSeen.TrySetResult();
                }
            }
        };

        await provider.StartAsync(CancellationToken.None);
        var cursor = new AudioCursor();
        await SendAsync(provider, cursor, ms: 320, amplitude: 0.1f);
        await WaitUntilAsync(() => { lock (updates) return updates.Count >= 1; });
        await SendAsync(provider, cursor, ms: 320, amplitude: 0f);
        await finalSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("We decided to post", updates[0].SourceText);
        Assert.Equal("We decided to postpone the launch.", updates[1].SourceText);
    }

    [Fact]
    public async Task Partial_PreservesThreeConsecutiveRepeatedWords_CollapsesFour()
    {
        int call = 0;
        var transcriber = new FakeWhisperTranscriber((_, isFinal) =>
        {
            if (isFinal) return Task.FromResult("done.");
            return Task.FromResult(Interlocked.Increment(ref call) == 1
                ? "no no no"
                : "wait wait wait wait");
        });

        var options = new WhisperOptions
        {
            ModelPath = "unused",
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(320),
                PartialInterval = TimeSpan.FromMilliseconds(320)
            }
        };

        await using var provider = new WhisperSpeechProvider(options, _ => transcriber);
        var partials = new List<string>();
        provider.CaptionUpdated += (_, u) =>
        {
            lock (partials)
            {
                partials.AddRange(u.Segments.Where(s => s.SourceState == CaptionState.Partial).Select(s => s.SourceText));
            }
        };

        await provider.StartAsync(CancellationToken.None);
        var cursor = new AudioCursor();
        await SendAsync(provider, cursor, ms: 320, amplitude: 0.1f);
        await WaitUntilAsync(() => { lock (partials) return partials.Count >= 1; });
        await SendAsync(provider, cursor, ms: 320, amplitude: 0.1f);
        await WaitUntilAsync(() => { lock (partials) return partials.Count >= 2; });
        await provider.StopAsync(CancellationToken.None);

        Assert.Equal("no no no", partials[0]);
        Assert.Equal("wait", partials[1]);
    }

    [Fact]
    public async Task FinalTimeout_ClosesOpenPartialRowAsInterrupted_AndNotifiesDroppedFinal()
    {
        var transcriber = new FakeWhisperTranscriber(async (_, isFinal, ct) =>
        {
            if (!isFinal)
            {
                return "partial before timeout";
            }

            await Task.Delay(Timeout.Infinite, ct);
            return "never";
        });

        var options = new WhisperOptions
        {
            ModelPath = "unused",
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(320),
                PartialInterval = TimeSpan.FromMilliseconds(320)
            }
        };

        await using var provider = new WhisperSpeechProvider(options, _ => transcriber)
        {
            FinalTimeoutOverride = TimeSpan.FromMilliseconds(80)
        };

        var updates = new List<CaptionSegment>();
        var interruptedSeen = new TaskCompletionSource<CaptionSegment>(TaskCreationOptions.RunContinuationsAsynchronously);
        var droppedNoticeSeen = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        provider.CaptionUpdated += (_, u) =>
        {
            lock (updates)
            {
                updates.AddRange(u.Segments);
                var inter = u.Segments.FirstOrDefault(s => s.SourceState == CaptionState.Interrupted);
                if (inter is not null)
                {
                    interruptedSeen.TrySetResult(inter);
                }
            }
        };
        provider.StatusChanged += (_, e) =>
        {
            if (e.Message == WhisperSpeechProvider.MsgFinalDropped)
            {
                droppedNoticeSeen.TrySetResult(e.Message);
            }
        };

        await provider.StartAsync(CancellationToken.None);
        var cursor = new AudioCursor();
        await SendAsync(provider, cursor, ms: 320, amplitude: 0.1f);
        await WaitUntilAsync(() => { lock (updates) return updates.Count >= 1; });

        // Final 발생 → 80ms 타임아웃 → 기존 Partial 행이 Interrupted로 닫혀야 함
        await SendAsync(provider, cursor, ms: 320, amplitude: 0f);

        var closed = await interruptedSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        string? notice = await droppedNoticeSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(updates[0].SentenceId, closed.SentenceId);
        Assert.Equal("partial before timeout", closed.SourceText);
        Assert.Equal(CaptionState.Interrupted, closed.SourceState);
        Assert.Equal(TranslationState.NotProvided, closed.TranslationState);
        Assert.Equal(WhisperSpeechProvider.MsgFinalDropped, notice);
        Assert.Equal(1, provider.DroppedFinalCount);
    }

    [Fact]
    public async Task StopDrainTimeout_ClosesOpenPartialRowAsInterrupted_AndCountsDroppedFinal()
    {
        var finalEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transcriber = new FakeWhisperTranscriber(async (_, isFinal, ct) =>
        {
            if (!isFinal)
            {
                return "partial before stop";
            }

            finalEntered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return "never";
        });

        var options = new WhisperOptions
        {
            ModelPath = "unused",
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(320),
                PartialInterval = TimeSpan.FromMilliseconds(320)
            }
        };

        await using var provider = new WhisperSpeechProvider(options, _ => transcriber)
        {
            StopDrainTimeoutOverride = TimeSpan.FromMilliseconds(80)
        };

        var updates = new List<CaptionSegment>();
        provider.CaptionUpdated += (_, u) =>
        {
            lock (updates)
            {
                updates.AddRange(u.Segments);
            }
        };

        await provider.StartAsync(CancellationToken.None);
        var cursor = new AudioCursor();
        await SendAsync(provider, cursor, ms: 320, amplitude: 0.1f);
        await WaitUntilAsync(() => { lock (updates) return updates.Count >= 1; });

        // Final 진입 상태에서 StopAsync 드레인 상한 초과 → 기존 Partial 행이 Interrupted로 닫히고 DroppedFinalCount가 증가해야 함
        await SendAsync(provider, cursor, ms: 320, amplitude: 0f);
        await finalEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await provider.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        var closed = Assert.Single(updates, s => s.SourceState == CaptionState.Interrupted);
        Assert.Equal(updates[0].SentenceId, closed.SentenceId);
        Assert.Equal("partial before stop", closed.SourceText);
        Assert.True(provider.DroppedFinalCount >= 1);
    }

    [Fact]
    public async Task QueueOverflow_ClosesDroppedFinalOpenPartialRowAsInterrupted()
    {
        var releaseSecondPartial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPartialEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int partialCall = 0;

        var transcriber = new FakeWhisperTranscriber(async (_, isFinal, _) =>
        {
            if (!isFinal)
            {
                int n = Interlocked.Increment(ref partialCall);
                if (n == 1)
                {
                    return "overflow partial text";
                }

                secondPartialEntered.TrySetResult();
                await releaseSecondPartial.Task;
                return "stale partial after overflow";
            }

            return "later final";
        });

        var options = new WhisperOptions
        {
            ModelPath = "unused",
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(320),
                PartialInterval = TimeSpan.FromMilliseconds(320)
            }
        };

        await using var provider = new WhisperSpeechProvider(options, _ => transcriber);
        var updates = new List<CaptionSegment>();
        var interruptedSeen = new TaskCompletionSource<CaptionSegment>(TaskCreationOptions.RunContinuationsAsynchronously);
        var droppedNoticeSeen = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.CaptionUpdated += (_, u) =>
        {
            lock (updates)
            {
                updates.AddRange(u.Segments);
                var inter = u.Segments.FirstOrDefault(s => s.SourceState == CaptionState.Interrupted);
                if (inter is not null)
                {
                    interruptedSeen.TrySetResult(inter);
                }
            }
        };
        provider.StatusChanged += (_, e) =>
        {
            if (e.Message == WhisperSpeechProvider.MsgFinalDropped)
            {
                droppedNoticeSeen.TrySetResult(e.Message);
            }
        };

        await provider.StartAsync(CancellationToken.None);
        var cursor = new AudioCursor();

        // 발화 1의 첫 Partial 방출 확인
        await SendAsync(provider, cursor, ms: 320, amplitude: 0.1f);
        await WaitUntilAsync(() => { lock (updates) return updates.Count >= 1; });

        // 발화 1의 두 번째 Partial이 워커를 점유하는 동안 발화 1 Final + 32개 추가 Final을 밀어 넣어 발화 1 Final이 큐 넘침으로 탈락하게 만든다
        await SendAsync(provider, cursor, ms: 320, amplitude: 0.1f);
        await secondPartialEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await SendAsync(provider, cursor, ms: 320, amplitude: 0f);

        for (int i = 0; i < 32; i++)
        {
            await SendAsync(provider, cursor, ms: 320, amplitude: 0.1f);
            await SendAsync(provider, cursor, ms: 320, amplitude: 0f);
        }

        var closed = await interruptedSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        string? notice = await droppedNoticeSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(updates[0].SentenceId, closed.SentenceId);
        Assert.Equal("overflow partial text", closed.SourceText);
        Assert.Equal(CaptionState.Interrupted, closed.SourceState);
        Assert.Equal(WhisperSpeechProvider.MsgFinalDropped, notice);
        Assert.True(provider.DroppedFinalCount >= 1);

        releaseSecondPartial.TrySetResult();
        await provider.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // 탈락한 발화 1의 뒤늦은 Partial이 행을 다시 열지 않아야 한다
        lock (updates)
        {
            Assert.DoesNotContain(updates, s => s.SourceText == "stale partial after overflow");
        }
    }

    [Theory]
    [InlineData("en", "en")]
    [InlineData("ko", "ko")]
    [InlineData(" EN ", "en")]
    [InlineData("auto", null)]
    [InlineData("AUTO", null)]
    [InlineData("   ", null)]
    public async Task LanguageOption_PropagatesNormalizedSourceLanguageToPartialAndFinal(
        string optionLanguage,
        string? expectedSourceLanguage)
    {
        var transcriber = new FakeWhisperTranscriber((_, isFinal) =>
            Task.FromResult(isFinal ? "Hello world." : "Hello"));
        var options = new WhisperOptions
        {
            ModelPath = "unused-in-fake",
            Language = optionLanguage,
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(320),
                PartialInterval = TimeSpan.FromMilliseconds(640)
            }
        };

        await using var provider = new WhisperSpeechProvider(options, _ => transcriber);
        var updates = new List<CaptionSegment>();
        var finalReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.CaptionUpdated += (_, u) =>
        {
            lock (updates)
            {
                updates.AddRange(u.Segments);
                if (u.Segments.Any(s => s.SourceState == CaptionState.Final))
                {
                    finalReceived.TrySetResult();
                }
            }
        };

        await provider.StartAsync(CancellationToken.None);

        var cursor = new AudioCursor();
        await SendAsync(provider, cursor, ms: 640, amplitude: 0.1f);
        await WaitUntilAsync(() => { lock (updates) return updates.Count >= 1; });
        await SendAsync(provider, cursor, ms: 320, amplitude: 0f);

        await finalReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await provider.StopAsync(CancellationToken.None);

        var partial = Assert.Single(updates, s => s.SourceState == CaptionState.Partial);
        var final = Assert.Single(updates, s => s.SourceState == CaptionState.Final);
        Assert.Equal(expectedSourceLanguage, partial.SourceLanguage);
        Assert.Equal(expectedSourceLanguage, final.SourceLanguage);
    }

    [Theory]
    [InlineData("en", "en")]
    [InlineData("ko", "ko")]
    [InlineData("auto", null)]
    public async Task LanguageOption_PropagatesSourceLanguageOnStopFlush(
        string optionLanguage,
        string? expectedSourceLanguage)
    {
        var transcriber = new FakeWhisperTranscriber((_, _) => Task.FromResult("flushed utterance"));
        var options = new WhisperOptions
        {
            ModelPath = "unused-in-fake",
            Language = optionLanguage,
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(640),
                PartialInterval = TimeSpan.FromSeconds(10)
            }
        };

        await using var provider = new WhisperSpeechProvider(options, _ => transcriber);
        var received = new List<CaptionSegment>();
        provider.CaptionUpdated += (_, u) => { lock (received) { received.AddRange(u.Segments); } };

        await provider.StartAsync(CancellationToken.None);
        var cursor = new AudioCursor();
        await SendAsync(provider, cursor, ms: 640, amplitude: 0.1f);
        await provider.StopAsync(CancellationToken.None);

        var final = Assert.Single(received);
        Assert.Equal(CaptionState.Final, final.SourceState);
        Assert.Equal(expectedSourceLanguage, final.SourceLanguage);
    }

    [Theory]
    [InlineData("en", "en")]
    [InlineData("ko", "ko")]
    [InlineData("auto", null)]
    public async Task LanguageOption_PropagatesSourceLanguageOnTimeoutInterrupted(
        string optionLanguage,
        string? expectedSourceLanguage)
    {
        var transcriber = new FakeWhisperTranscriber(async (_, isFinal, ct) =>
        {
            if (!isFinal)
            {
                return "partial before timeout";
            }

            await Task.Delay(Timeout.Infinite, ct);
            return "never";
        });

        var options = new WhisperOptions
        {
            ModelPath = "unused-in-fake",
            Language = optionLanguage,
            Segmenter = new SegmenterOptions
            {
                PreRoll = TimeSpan.Zero,
                MinSpeechDuration = TimeSpan.FromMilliseconds(320),
                Hangover = TimeSpan.FromMilliseconds(320),
                PartialInterval = TimeSpan.FromMilliseconds(320)
            }
        };

        await using var provider = new WhisperSpeechProvider(options, _ => transcriber)
        {
            FinalTimeoutOverride = TimeSpan.FromMilliseconds(80)
        };

        var interruptedSeen = new TaskCompletionSource<CaptionSegment>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hasPartial = false;
        provider.CaptionUpdated += (_, u) =>
        {
            foreach (var seg in u.Segments)
            {
                if (seg.SourceState == CaptionState.Partial)
                {
                    Volatile.Write(ref hasPartial, true);
                }
                else if (seg.SourceState == CaptionState.Interrupted)
                {
                    interruptedSeen.TrySetResult(seg);
                }
            }
        };

        await provider.StartAsync(CancellationToken.None);
        var cursor = new AudioCursor();
        await SendAsync(provider, cursor, ms: 320, amplitude: 0.1f);
        await WaitUntilAsync(() => Volatile.Read(ref hasPartial));
        await SendAsync(provider, cursor, ms: 320, amplitude: 0f);

        var interrupted = await interruptedSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expectedSourceLanguage, interrupted.SourceLanguage);
    }

    private sealed class AudioCursor
    {
        public long Seq;
        public TimeSpan Time;
    }

    private static async Task SendAsync(
        ISpeechProvider provider,
        AudioCursor cursor,
        int ms,
        float amplitude)
    {
        int bytes = ms * BytesPerSecond / 1000;
        byte[] data = amplitude == 0f
            ? new byte[bytes]
            : EnergyVadTests.CreateConstantLevelFrame(bytes, amplitude);

        await provider.SendAudioAsync(new AudioChunk(++cursor.Seq, cursor.Time, data), CancellationToken.None);
        cursor.Time += TimeSpan.FromMilliseconds(ms);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }

    private sealed class FakeWhisperTranscriber : IWhisperTranscriber
    {
        private readonly Func<ReadOnlyMemory<byte>, bool, CancellationToken, Task<string>> _handler;
        public bool Disposed { get; private set; }

        public FakeWhisperTranscriber(Func<ReadOnlyMemory<byte>, bool, Task<string>> handler)
            => _handler = (pcm, isFinal, ct) => { ct.ThrowIfCancellationRequested(); return handler(pcm, isFinal); };

        public FakeWhisperTranscriber(Func<ReadOnlyMemory<byte>, bool, CancellationToken, Task<string>> handler)
            => _handler = handler;

        public Task<string> TranscribeAsync(ReadOnlyMemory<byte> pcm16Mono16k, bool isFinal, CancellationToken ct)
            => _handler(pcm16Mono16k, isFinal, ct);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
