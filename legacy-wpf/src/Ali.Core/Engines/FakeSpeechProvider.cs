using Ali.Core.Audio;
using Ali.Core.Captions;

namespace Ali.Core.Engines;

/// <summary>가짜 엔진 스크립트의 한 단계. Delay 뒤에 Update를 내보낸다.</summary>
public sealed record FakeScriptStep(TimeSpan Delay, CaptionUpdate Update);

/// <summary>데모 스크립트. 문장 40개로 병합·분할·번역 지연(R4)을 모두 포함한다.</summary>
public static class FakeScripts
{
    private static readonly TimeSpan StepGap = TimeSpan.FromMilliseconds(250);
    private const string Filler = "Sample caption sentence ";

    public static IReadOnlyList<FakeScriptStep> Demo(string idPrefix, int sentenceCount = 40)
    {
        var steps = new List<FakeScriptStep>();
        var now = DateTimeOffset.UtcNow;
        // 번역 지연(i%4==0)으로 Pending인 문장. 다음 문장의 (a) 직후에 Translation Final을 낸다.
        var deferred = new List<(CaptionSegment Source, string Target)>();

        void Add(CaptionUpdate update) => steps.Add(new FakeScriptStep(StepGap, update));
        string IdOf(int n) => $"{idPrefix}S-{n:0000}";

        for (var i = 0; i < sentenceCount; i++)
        {
            var id = IdOf(i);
            var source = SourceFor(i);
            var target = TargetFor(i);
            var at = now.AddSeconds(i);

            // (a) 원문 절반, 번역 대기
            Add(CaptionUpdate.Upsert(Seg(id, Head(source), CaptionState.Partial, TranslationState.Pending, null, at)));

            foreach (var (pending, pendingTarget) in deferred)
            {
                Add(CaptionUpdate.Upsert(pending with { TranslationState = TranslationState.Final, TargetText = pendingTarget }));
            }

            deferred.Clear();

            // (b) 원문 전체, 번역 절반
            Add(CaptionUpdate.Upsert(Seg(id, source, CaptionState.Partial, TranslationState.Partial, Head(target), at)));

            if (i % 4 == 0)
            {
                // (c1) 원문 확정, 번역 대기(R4)
                var sourceFinal = Seg(id, source, CaptionState.Final, TranslationState.Pending, null, at);
                Add(CaptionUpdate.Upsert(sourceFinal));

                if (i == sentenceCount - 1)
                {
                    Add(CaptionUpdate.Upsert(sourceFinal with { TranslationState = TranslationState.Final, TargetText = target }));
                }
                else
                {
                    deferred.Add((sourceFinal, target));
                }
            }
            else
            {
                // (c) 원문·번역 확정
                Add(CaptionUpdate.Upsert(Seg(id, source, CaptionState.Final, TranslationState.Final, target, at)));

                if (i == 10)
                {
                    // 병합: S-0009 + S-0010 → S-0009
                    var merged = Seg(IdOf(9), SourceFor(9) + " " + SourceFor(10), CaptionState.Final, TranslationState.Final,
                        TargetFor(9) + " " + TargetFor(10), at);
                    Add(CaptionUpdate.Replace([IdOf(9), IdOf(10)], merged));
                }

                if (i == 15)
                {
                    // 분할: S-0015 → S-0015-1, S-0015-2
                    var mid = source.Length / 2;
                    Add(CaptionUpdate.Replace([id],
                        Seg(id + "-1", source[..mid], CaptionState.Final, TranslationState.Final, target + " (1)", at),
                        Seg(id + "-2", source[mid..], CaptionState.Final, TranslationState.Final, target + " (2)", at)));
                }
            }
        }

        return steps;
    }

    // i%5==0: 긴 원문 + 짧은 번역. 그 외 i%7==0: 짧은 원문 + 긴 번역. i=35처럼 겹치면 i%5가 우선한다.
    private static string SourceFor(int i) =>
        i % 5 == 0 ? string.Concat(Enumerable.Repeat(Filler, 20)) + i
        : i % 7 == 0 ? $"Short source {i}"
        : $"Medium length source {i}";

    private static string TargetFor(int i) =>
        i % 5 == 0 ? $"짧은 번역 {i}"
        : i % 7 == 0 ? string.Concat(Enumerable.Repeat("긴 번역 문장입니다 ", 20)) + i
        : $"중간 길이 번역 {i}입니다";

    private static string Head(string text) => text[..(text.Length / 2)];

    private static CaptionSegment Seg(string id, string source, CaptionState state, TranslationState translation,
        string? target, DateTimeOffset at) => new()
    {
        SentenceId = id,
        SourceText = source,
        SourceState = state,
        TranslationState = translation,
        TargetText = target,
        SourceLanguage = "en",
        UpdatedAt = at,
    };
}

/// <summary>스크립트를 재생하는 가짜 엔진. 외부 전송은 없다.</summary>
public sealed class FakeSpeechProvider : ISpeechProvider
{
    private static readonly TimeSpan AudioLookback = TimeSpan.FromSeconds(1.5);
    private static int _instanceCount;

    private readonly IReadOnlyList<FakeScriptStep> _script;
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _sync = new();
    private EngineStatus _status = EngineStatus.Stopped;
    private TimeSpan? _lastAudioEnd;
    private long _receivedBytes;
    private CancellationTokenSource? _cts;
    private Task? _playback;

    public FakeSpeechProvider(IReadOnlyList<FakeScriptStep> script)
    {
        _script = script;
    }

    /// <summary>static 카운터로 접두사 "F{n}-"를 붙여 재시작 시 ID 충돌을 막는다.</summary>
    public static FakeSpeechProvider CreateDemo() =>
        new(FakeScripts.Demo($"F{Interlocked.Increment(ref _instanceCount)}-"));

    public string Name => "가짜 엔진";

    public EngineStatus Status
    {
        get
        {
            lock (_sync)
            {
                return _status;
            }
        }
    }

    public event EventHandler<CaptionUpdate>? CaptionUpdated;
    public event EventHandler<EngineStatusChangedEventArgs>? StatusChanged;

    public long ReceivedBytes => Interlocked.Read(ref _receivedBytes);

    /// <summary>스크립트가 끝나거나(정상) 취소되면 완료된다.</summary>
    public Task Completion => _completed.Task;

    public Task StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            if (_cts is not null)
            {
                cts.Dispose();
                throw new InvalidOperationException("이미 시작된 엔진입니다. StopAsync 후에 다시 시작하세요.");
            }

            _cts = cts;
            _playback = Task.Run(() => PlayAsync(cts.Token));
        }

        SetStatus(EngineStatus.Running);
        return Task.CompletedTask;
    }

    public ValueTask SendAudioAsync(AudioChunk chunk, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        Interlocked.Add(ref _receivedBytes, chunk.Data.Length);
        var duration = TimeSpan.FromSeconds(chunk.Data.Length / (double)EngineFormatConverter.TargetFormat.AverageBytesPerSecond);
        lock (_sync)
        {
            _lastAudioEnd = chunk.CapturedAt + duration;
        }

        return ValueTask.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        CancellationTokenSource? cts;
        Task? playback;
        lock (_sync)
        {
            cts = _cts;
            playback = _playback;
            _cts = null;
            _playback = null;
        }

        cts?.Cancel();
        try
        {
            if (playback is null)
            {
                _completed.TrySetResult();
            }
            else
            {
                await playback.WaitAsync(ct).ConfigureAwait(false);
                cts?.Dispose();
            }
        }
        finally
        {
            // 대기가 ct 취소로 끝나도 재생은 이미 취소됐으므로 상태는 Stopped가 맞다.
            SetStatus(EngineStatus.Stopped);
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));

    private async Task PlayAsync(CancellationToken ct)
    {
        try
        {
            foreach (var step in _script)
            {
                await Task.Delay(step.Delay, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                CaptionUpdated?.Invoke(this, Stamp(step.Update));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            _completed.TrySetResult();
        }
    }

    private CaptionUpdate Stamp(CaptionUpdate update)
    {
        TimeSpan? end;
        lock (_sync)
        {
            end = _lastAudioEnd;
        }

        TimeSpan? start = null;
        if (end is { } audioEnd)
        {
            var candidate = audioEnd - AudioLookback;
            start = candidate < TimeSpan.Zero ? TimeSpan.Zero : candidate;
        }

        var segments = update.Segments
            .Select(segment => segment with { EngineName = Name, AudioStart = start, AudioEnd = end })
            .ToList();
        return update with { Segments = segments };
    }

    private void SetStatus(EngineStatus status)
    {
        lock (_sync)
        {
            _status = status;
        }

        StatusChanged?.Invoke(this, new EngineStatusChangedEventArgs(status, null));
    }
}
