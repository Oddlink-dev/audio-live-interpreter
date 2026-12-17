using Ali.Core.Audio;
using Ali.Core.Captions;
using Ali.Core.Engines;
using Ali.Engines.Translation;
using Ali.Engines.Vad;

namespace Ali.Engines.Whisper;

/// <summary>로컬 Whisper 어댑터(ISpeechProvider). VAD 구간 분할 + Final 우선 보존 작업 큐 + 선택적 번역기를 조합한다.</summary>
public sealed class WhisperSpeechProvider : ISpeechProvider
{
    public const string MsgMissingModel = "Whisper 모델 파일을 찾을 수 없습니다 — [설정]에서 로컬 모델 경로를 지정하세요.";
    public const string MsgInitFailed = "Whisper 모델 초기화에 실패했습니다 — 모델 파일을 확인하세요.";
    public const string MsgInferenceFailed = "Whisper 음성 인식 처리 중 오류가 발생했습니다.";
    public const string MsgFinalDropped = "Whisper 처리 지연으로 일부 발화 구간을 건너뛰었습니다.";

    private static readonly TimeSpan StopDrainTimeout = TimeSpan.FromSeconds(5);
    private const int MaxFinalQueueCapacity = 32;

    private static int _instanceCount;

    private readonly WhisperOptions _options;
    private readonly Func<WhisperOptions, IWhisperTranscriber> _transcriberFactory;
    private readonly bool _usesDefaultFactory;
    private readonly VadAudioSegmenter _segmenter;
    private readonly ITranslationProvider _translator;
    private readonly TimeProvider _timeProvider;
    private readonly string _idPrefix;
    private readonly string? _sourceLanguage;

    private readonly object _sync = new();
    private readonly object _segmenterLock = new();

    private EngineStatus _status = EngineStatus.Stopped;
    private IWhisperTranscriber? _transcriber;
    private WhisperWorkQueue? _workQueue;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _activePartialCts;
    private Task? _worker;
    private TimeSpan _lastChunkEnd;
    private bool _workerBusy;
    private long _droppedFinalTotal;
    private long _maxClosedFinalSeq;
    private readonly Dictionary<long, EmittedPartialInfo> _openPartials = new();

    private sealed record EmittedPartialInfo(string SourceText, TimeSpan StartedAt, TimeSpan EndedAt);

    internal TimeSpan? FinalTimeoutOverride { get; set; }
    internal TimeSpan? PartialTimeoutOverride { get; set; }
    internal TimeSpan? StopDrainTimeoutOverride { get; set; }

    public WhisperSpeechProvider(
        WhisperOptions options,
        Func<WhisperOptions, IWhisperTranscriber>? transcriberFactory = null,
        IVoiceActivityDetector? vad = null,
        ITranslationProvider? translator = null,
        TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _usesDefaultFactory = transcriberFactory is null;
        _transcriberFactory = transcriberFactory ?? (opt => new WhisperNetTranscriber(opt));
        _segmenter = new VadAudioSegmenter(vad ?? new EnergyVad(_options.Vad), _options.Segmenter);
        _translator = translator ?? NullTranslationProvider.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _idPrefix = $"W{Interlocked.Increment(ref _instanceCount)}-";
        _sourceLanguage = NormalizeSourceLanguage(_options.Language);
    }

    public string Name => "Whisper";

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

    public long DroppedFinalCount
    {
        get
        {
            lock (_sync)
            {
                return _droppedFinalTotal + (_workQueue?.DroppedFinalCount ?? 0);
            }
        }
    }

    public event EventHandler<CaptionUpdate>? CaptionUpdated;
    public event EventHandler<EngineStatusChangedEventArgs>? StatusChanged;

    public async Task StartAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_sync)
        {
            if (_status is EngineStatus.Connecting or EngineStatus.Running or EngineStatus.Reconnecting)
            {
                throw new InvalidOperationException("Whisper 엔진이 이미 실행 중입니다.");
            }
        }

        if (_usesDefaultFactory && (string.IsNullOrWhiteSpace(_options.ModelPath) || !File.Exists(_options.ModelPath)))
        {
            SetStatus(EngineStatus.Faulted, MsgMissingModel);
            throw new FileNotFoundException(MsgMissingModel);
        }

        SetStatus(EngineStatus.Connecting, null);

        IWhisperTranscriber transcriber;
        try
        {
            // 모델 적재를 백그라운드 스레드에서 수행해 UI 스레드 정지를 방지한다
            transcriber = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return _transcriberFactory(_options);
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetStatus(EngineStatus.Stopped, null);
            throw;
        }
        catch (FileNotFoundException)
        {
            SetStatus(EngineStatus.Faulted, MsgMissingModel);
            throw;
        }
        catch (Exception)
        {
            SetStatus(EngineStatus.Faulted, MsgInitFailed);
            throw new InvalidOperationException(MsgInitFailed);
        }

        if (ct.IsCancellationRequested)
        {
            await transcriber.DisposeAsync().ConfigureAwait(false);
            SetStatus(EngineStatus.Stopped, null);
            ct.ThrowIfCancellationRequested();
        }

        var workQueue = new WhisperWorkQueue(MaxFinalQueueCapacity);
        var cts = new CancellationTokenSource();

        lock (_segmenterLock)
        {
            _segmenter.Reset();
            _lastChunkEnd = TimeSpan.Zero;
        }

        lock (_sync)
        {
            _openPartials.Clear();
            _maxClosedFinalSeq = 0;
            _transcriber = transcriber;
            _workQueue = workQueue;
            _cts = cts;
            _worker = Task.Run(() => RunWorkerAsync(transcriber, workQueue, cts.Token));
        }

        SetStatus(EngineStatus.Running, null);
    }

    public ValueTask SendAudioAsync(AudioChunk chunk, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(chunk);

        WhisperWorkQueue? workQueue;
        lock (_sync)
        {
            workQueue = _workQueue;
            if (_status != EngineStatus.Running || workQueue is null)
            {
                return ValueTask.CompletedTask;
            }
        }

        bool busy = Volatile.Read(ref _workerBusy);
        var chunkEnd = chunk.CapturedAt
            + TimeSpan.FromSeconds(chunk.Data.Length / (double)EngineFormatConverter.TargetFormat.AverageBytesPerSecond);

        IReadOnlyList<AudioSegment> segments;
        lock (_segmenterLock)
        {
            _lastChunkEnd = chunkEnd;
            segments = _segmenter.Push(chunk, partialBusy: busy);
        }

        for (int i = 0; i < segments.Count; i++)
        {
            AudioSegment? droppedFinal = workQueue.Enqueue(segments[i]);
            if (droppedFinal is not null)
            {
                CloseDroppedFinal(droppedFinal, notifyUser: true);
            }

            if (segments[i].Kind == AudioSegmentKind.Final)
            {
                // Final이 도착하면 진행 중인 느린 Partial 추론을 즉시 중단해 Final이 밀리지 않게 한다
                CancelActivePartial();
            }
        }

        return ValueTask.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        CancellationTokenSource? cts;
        WhisperWorkQueue? workQueue;
        Task? worker;
        IWhisperTranscriber? transcriber;

        lock (_sync)
        {
            cts = _cts;
            workQueue = _workQueue;
            worker = _worker;
            transcriber = _transcriber;
            _cts = null;
            _workQueue = null;
            _worker = null;
            _transcriber = null;
        }

        try
        {
            // 1) 진행 중인 발화를 Final로 Flush하고 남은 Final 큐를 제한 시간 내 처리한다
            if (workQueue is not null)
            {
                AudioSegment? flushed;
                lock (_segmenterLock)
                {
                    flushed = _segmenter.Flush(_lastChunkEnd);
                }

                if (flushed is not null)
                {
                    AudioSegment? droppedFinal = workQueue.Enqueue(flushed);
                    if (droppedFinal is not null)
                    {
                        CloseDroppedFinal(droppedFinal, notifyUser: false);
                    }
                }

                workQueue.Complete();
                // 정지 시 진행 중인 Partial을 즉시 중단해 대기 중 Final이 드레인 시간 안에 처리되게 한다
                CancelActivePartial();
            }

            if (worker is not null && !worker.IsCompleted)
            {
                using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var timeoutTask = Task.Delay(StopDrainTimeoutOverride ?? StopDrainTimeout, drainCts.Token);
                var finished = await Task.WhenAny(worker, timeoutTask).ConfigureAwait(false);
                drainCts.Cancel();
                if (finished != worker && ct.IsCancellationRequested)
                {
                    ct.ThrowIfCancellationRequested();
                }
            }
        }
        finally
        {
            // 2) ct 취소 여부와 무관하게 워커 중지·네이티브 모델 해제를 끝까지 완료한다
            workQueue?.Complete();
            cts?.Cancel();

            if (worker is not null)
            {
                try
                {
                    await worker.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            cts?.Dispose();
            if (workQueue is not null)
            {
                var discarded = workQueue.DiscardRemainingFinals();
                long dropped = workQueue.DroppedFinalCount;
                lock (_sync)
                {
                    _droppedFinalTotal += dropped;
                }

                foreach (var seg in discarded)
                {
                    CloseDroppedFinal(seg, notifyUser: false);
                }

                workQueue.Dispose();
            }

            CloseAllRemainingOpenPartials();

            if (transcriber is not null)
            {
                try
                {
                    await transcriber.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }

            if (Status != EngineStatus.Faulted)
            {
                SetStatus(EngineStatus.Stopped, null);
            }
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));

    private async Task RunWorkerAsync(
        IWhisperTranscriber transcriber,
        WhisperWorkQueue workQueue,
        CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var segment = await workQueue.DequeueAsync(ct).ConfigureAwait(false);
                if (segment is null)
                {
                    return;
                }

                Volatile.Write(ref _workerBusy, true);
                CancellationTokenSource? inferCts = null;
                try
                {
                    bool isFinal = segment.Kind == AudioSegmentKind.Final;
                    if (!isFinal && workQueue.HasPendingFinals)
                    {
                        continue;
                    }

                    inferCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    inferCts.CancelAfter(ComputeInferenceTimeout(segment.Pcm16Data.Length, isFinal));

                    if (!isFinal)
                    {
                        lock (_sync)
                        {
                            _activePartialCts = inferCts;
                        }

                        // 등록 직전 Final이 들어온 경합을 한 번 더 확인한다
                        if (workQueue.HasPendingFinals)
                        {
                            continue;
                        }
                    }

                    string rawText;
                    try
                    {
                        rawText = await transcriber
                            .TranscribeAsync(segment.Pcm16Data, isFinal, inferCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Final 선점 또는 추론 시간 상한으로 중단된 경우
                        if (isFinal)
                        {
                            lock (_sync)
                            {
                                _droppedFinalTotal++;
                            }

                            CloseDroppedFinal(segment, notifyUser: true);
                        }

                        continue;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        if (isFinal)
                        {
                            lock (_sync)
                            {
                                _droppedFinalTotal++;
                            }

                            CloseDroppedFinal(segment, notifyUser: false);
                        }

                        return;
                    }

                    string text = rawText.Trim();
                    if (!isFinal)
                    {
                        text = CollapseRepeatedWords(text);
                    }

                    if (text.Length == 0)
                    {
                        if (isFinal)
                        {
                            CloseDroppedFinal(segment, notifyUser: false);
                        }

                        continue;
                    }

                    string sentenceId = $"{_idPrefix}S-{segment.UtteranceSeq:0000}";
                    var initialTranslationState = _translator.IsEnabled
                        ? TranslationState.Pending
                        : TranslationState.NotProvided;

                    var caption = new CaptionSegment
                    {
                        SentenceId = sentenceId,
                        SourceText = text,
                        SourceState = isFinal ? CaptionState.Final : CaptionState.Partial,
                        UpdatedAt = _timeProvider.GetUtcNow(),
                        TargetText = null,
                        TranslationState = initialTranslationState,
                        SourceLanguage = _sourceLanguage,
                        EngineName = Name,
                        AudioStart = segment.StartedAt,
                        AudioEnd = segment.EndedAt
                    };

                    bool skipStalePartial = false;
                    lock (_sync)
                    {
                        if (isFinal)
                        {
                            _openPartials.Remove(segment.UtteranceSeq);
                            if (segment.UtteranceSeq > _maxClosedFinalSeq)
                            {
                                _maxClosedFinalSeq = segment.UtteranceSeq;
                            }
                        }
                        else if (segment.UtteranceSeq <= _maxClosedFinalSeq)
                        {
                            skipStalePartial = true;
                        }
                        else
                        {
                            _openPartials[segment.UtteranceSeq] = new EmittedPartialInfo(text, segment.StartedAt, segment.EndedAt);
                        }
                    }

                    if (skipStalePartial)
                    {
                        continue;
                    }

                    SafeInvokeCaption(CaptionUpdate.Upsert(caption));

                    if (isFinal && _translator.IsEnabled)
                    {
                        string? translated = await _translator
                            .TranslateAsync(text, _options.Language, _options.TargetLanguage, ct)
                            .ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(translated))
                        {
                            var withTranslation = caption with
                            {
                                TargetText = translated.Trim(),
                                TranslationState = TranslationState.Final,
                                UpdatedAt = _timeProvider.GetUtcNow()
                            };
                            SafeInvokeCaption(CaptionUpdate.Upsert(withTranslation));
                        }
                    }
                }
                finally
                {
                    if (inferCts is not null)
                    {
                        lock (_sync)
                        {
                            if (ReferenceEquals(_activePartialCts, inferCts))
                            {
                                _activePartialCts = null;
                            }
                        }

                        inferCts.Dispose();
                    }

                    Volatile.Write(ref _workerBusy, false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            SetStatus(EngineStatus.Faulted, MsgInferenceFailed);
        }
    }

    private void CancelActivePartial()
    {
        CancellationTokenSource? partialCts;
        lock (_sync)
        {
            partialCts = _activePartialCts;
        }

        try
        {
            partialCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>짧은 Partial 경계에서 동일 단어가 4회 이상 연속 반복되는 디코딩 루프 꼬리만 1회로 접는다(3회 이하는 유지).</summary>
    private static string CollapseRepeatedWords(string text)
    {
        if (text.Length == 0)
        {
            return text;
        }

        string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 4)
        {
            return text;
        }

        var result = new List<string>(words.Length);
        int run = 1;
        result.Add(words[0]);
        for (int i = 1; i < words.Length; i++)
        {
            if (string.Equals(words[i], words[i - 1], StringComparison.OrdinalIgnoreCase))
            {
                run++;
                if (run <= 3)
                {
                    result.Add(words[i]);
                }
                else if (run == 4 && result.Count >= 3)
                {
                    // 4회 이상 반복이 확인되면 앞서 추가한 2·3번째 중복 2개를 제거해 1회만 남긴다
                    result.RemoveRange(result.Count - 2, 2);
                }
            }
            else
            {
                run = 1;
                result.Add(words[i]);
            }
        }

        return string.Join(' ', result);
    }

    private TimeSpan ComputeInferenceTimeout(int pcmBytes, bool isFinal)
    {
        if (isFinal && FinalTimeoutOverride is { } fOverride)
        {
            return fOverride;
        }

        if (!isFinal && PartialTimeoutOverride is { } pOverride)
        {
            return pOverride;
        }

        double audioSec = pcmBytes / (double)EngineFormatConverter.TargetFormat.AverageBytesPerSecond;
        // Partial은 Final 선점 취소가 주 방어선이므로 auto/small에서도 여유 있게 8~15초 상한을 둔다.
        // Final은 정지 감지용 안전 상한(30~90초)만 두어 정상 추론이 잘리지 않게 한다.
        double seconds = isFinal
            ? Math.Clamp(audioSec * 6.0, 30.0, 90.0)
            : Math.Clamp(audioSec * 4.0, 8.0, 15.0);
        return TimeSpan.FromSeconds(seconds);
    }

    private void CloseDroppedFinal(AudioSegment segment, bool notifyUser)
    {
        EmittedPartialInfo? partial;
        lock (_sync)
        {
            _openPartials.Remove(segment.UtteranceSeq, out partial);
            if (segment.UtteranceSeq > _maxClosedFinalSeq)
            {
                _maxClosedFinalSeq = segment.UtteranceSeq;
            }
        }

        if (partial is not null)
        {
            EmitInterruptedSegment(segment.UtteranceSeq, partial.SourceText, partial.StartedAt, segment.EndedAt);
        }

        if (notifyUser && Status == EngineStatus.Running)
        {
            try
            {
                StatusChanged?.Invoke(this, new EngineStatusChangedEventArgs(EngineStatus.Running, MsgFinalDropped));
            }
            catch
            {
            }
        }
    }

    private void CloseAllRemainingOpenPartials()
    {
        List<KeyValuePair<long, EmittedPartialInfo>> remaining;
        lock (_sync)
        {
            if (_openPartials.Count == 0)
            {
                return;
            }

            remaining = [.. _openPartials];
            _openPartials.Clear();
        }

        foreach (var (seq, info) in remaining)
        {
            EmitInterruptedSegment(seq, info.SourceText, info.StartedAt, info.EndedAt);
        }
    }

    private void EmitInterruptedSegment(long utteranceSeq, string sourceText, TimeSpan startedAt, TimeSpan endedAt)
    {
        var caption = new CaptionSegment
        {
            SentenceId = $"{_idPrefix}S-{utteranceSeq:0000}",
            SourceText = sourceText,
            SourceState = CaptionState.Interrupted,
            UpdatedAt = _timeProvider.GetUtcNow(),
            TargetText = null,
            TranslationState = _translator.IsEnabled ? TranslationState.Interrupted : TranslationState.NotProvided,
            SourceLanguage = _sourceLanguage,
            EngineName = Name,
            AudioStart = startedAt,
            AudioEnd = endedAt
        };
        SafeInvokeCaption(CaptionUpdate.Upsert(caption));
    }

    private static string? NormalizeSourceLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        string normalized = language.Trim().ToLowerInvariant();
        return normalized == "auto" ? null : normalized;
    }

    private void SafeInvokeCaption(CaptionUpdate update)
    {
        try
        {
            CaptionUpdated?.Invoke(this, update);
        }
        catch
        {
            // 자막 구독자 예외를 추론 오류와 격리
        }
    }

    private void SetStatus(EngineStatus status, string? message)
    {
        lock (_sync)
        {
            _status = status;
        }

        try
        {
            StatusChanged?.Invoke(this, new EngineStatusChangedEventArgs(status, message));
        }
        catch
        {
        }
    }

    /// <summary>Final 구간은 별도 큐에 우선 보존하고 Partial은 최신 1건만 덮어쓰는 전용 작업 큐.</summary>
    private sealed class WhisperWorkQueue : IDisposable
    {
        private readonly object _lock = new();
        private readonly Queue<AudioSegment> _finals = new();
        private readonly SemaphoreSlim _signal = new(0);
        private readonly int _maxFinals;
        private AudioSegment? _latestPartial;
        private bool _completed;
        private long _droppedFinalCount;

        public WhisperWorkQueue(int maxFinals)
        {
            _maxFinals = Math.Max(1, maxFinals);
        }

        public long DroppedFinalCount => Interlocked.Read(ref _droppedFinalCount);

        public bool HasPendingFinals
        {
            get
            {
                lock (_lock)
                {
                    return _finals.Count > 0;
                }
            }
        }

        public AudioSegment? Enqueue(AudioSegment segment)
        {
            bool shouldSignal = false;
            AudioSegment? droppedFinal = null;
            lock (_lock)
            {
                if (_completed)
                {
                    return null;
                }

                if (segment.Kind == AudioSegmentKind.Final)
                {
                    if (_finals.Count >= _maxFinals)
                    {
                        droppedFinal = _finals.Dequeue();
                        Interlocked.Increment(ref _droppedFinalCount);
                    }

                    _finals.Enqueue(segment);
                    shouldSignal = true;
                }
                else
                {
                    bool hadPartial = _latestPartial is not null;
                    _latestPartial = segment;
                    shouldSignal = !hadPartial;
                }
            }

            if (shouldSignal)
            {
                try
                {
                    _signal.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            return droppedFinal;
        }

        public void Complete()
        {
            bool release = false;
            lock (_lock)
            {
                if (!_completed)
                {
                    _completed = true;
                    // 정지 시 미처리 Partial은 버리고 Final만 마저 처리한다
                    _latestPartial = null;
                    release = true;
                }
            }

            if (release)
            {
                try
                {
                    _signal.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public async Task<AudioSegment?> DequeueAsync(CancellationToken ct)
        {
            while (true)
            {
                lock (_lock)
                {
                    if (_finals.Count > 0)
                    {
                        return _finals.Dequeue();
                    }

                    if (!_completed && _latestPartial is not null)
                    {
                        var partial = _latestPartial;
                        _latestPartial = null;
                        return partial;
                    }

                    if (_completed)
                    {
                        return null;
                    }
                }

                await _signal.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        public IReadOnlyList<AudioSegment> DiscardRemainingFinals()
        {
            lock (_lock)
            {
                _latestPartial = null;
                if (_finals.Count == 0)
                {
                    return Array.Empty<AudioSegment>();
                }

                var discarded = _finals.ToArray();
                Interlocked.Add(ref _droppedFinalCount, discarded.Length);
                _finals.Clear();
                return discarded;
            }
        }

        public void Dispose() => _signal.Dispose();
    }
}
