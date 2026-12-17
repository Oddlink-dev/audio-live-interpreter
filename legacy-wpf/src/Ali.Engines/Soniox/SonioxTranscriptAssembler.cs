using System.Text;
using Ali.Core.Captions;

namespace Ali.Engines.Soniox;

/// <summary>Soniox 토큰 스트림을 문장 ID 단위의 CaptionUpdate로 조립하는 상태기.</summary>
public sealed class SonioxTranscriptAssembler
{
    private readonly string _idPrefix;
    private readonly string _engineName;
    private readonly int _softSplitCharLimit;

    private readonly StringBuilder _finalOriginal = new();
    private readonly StringBuilder _nonFinalOriginal = new();
    private readonly StringBuilder _finalTranslation = new();
    private readonly StringBuilder _nonFinalTranslation = new();

    private readonly Dictionary<string, int> _finalSourceLangCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _nonFinalSourceLangCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _finalFallbackLangCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _nonFinalFallbackLangCounts = new(StringComparer.Ordinal);

    private long _sentenceSeq = 1;
    private int? _activeStartMs;
    private int? _activeEndMs;

    private string? _lastClosedId;
    private string _lastClosedSource = string.Empty;
    private readonly StringBuilder _lastClosedTranslation = new();
    private string? _lastClosedSourceLanguage;
    private TimeSpan? _lastClosedAudioStart;
    private TimeSpan? _lastClosedAudioEnd;

    public SonioxTranscriptAssembler(string idPrefix, string engineName = "Soniox", int softSplitCharLimit = 200)
    {
        _idPrefix = idPrefix ?? string.Empty;
        _engineName = string.IsNullOrWhiteSpace(engineName) ? "Soniox" : engineName;
        _softSplitCharLimit = Math.Max(40, softSplitCharLimit);
    }

    public IReadOnlyList<CaptionUpdate> Process(
        SonioxServerMessage message,
        DateTimeOffset now,
        TimeSpan? audioOrigin = null)
    {
        ArgumentNullException.ThrowIfNull(message);

        List<CaptionUpdate>? updates = null;
        bool hadNonFinal = _nonFinalOriginal.Length > 0 || _nonFinalTranslation.Length > 0;
        _nonFinalOriginal.Clear();
        _nonFinalTranslation.Clear();
        _nonFinalSourceLangCounts.Clear();
        _nonFinalFallbackLangCounts.Clear();

        bool dirtyActive = hadNonFinal;
        bool dirtyLastClosed = false;

        foreach (var token in message.Tokens)
        {
            if (token.Text == "<end>")
            {
                if (HasActiveContent())
                {
                    updates ??= [];
                    updates.Add(FinalizeActiveSentence(now, audioOrigin, recordAsLastClosed: true));
                    dirtyActive = false;
                }

                continue;
            }

            if (token.Text == "<fin>")
            {
                continue;
            }

            bool isTranslation = string.Equals(token.TranslationStatus, "translation", StringComparison.OrdinalIgnoreCase);

            if (isTranslation)
            {
                if (!HasActiveContent() && _lastClosedId is not null)
                {
                    if (token.IsFinal)
                    {
                        _lastClosedTranslation.Append(token.Text);
                        _lastClosedSourceLanguage ??= NormalizeLanguage(token.SourceLanguage);
                        dirtyLastClosed = true;
                    }

                    continue;
                }

                if (token.IsFinal)
                {
                    _finalTranslation.Append(token.Text);
                    IncrementLangCount(_finalFallbackLangCounts, token.SourceLanguage);
                }
                else
                {
                    _nonFinalTranslation.Append(token.Text);
                    IncrementLangCount(_nonFinalFallbackLangCounts, token.SourceLanguage);
                }

                dirtyActive = true;
            }
            else
            {
                _lastClosedId = null;
                _lastClosedSourceLanguage = null;

                if (token.StartMs is { } startMs && (_activeStartMs is null || startMs < _activeStartMs))
                {
                    _activeStartMs = startMs;
                }

                if (token.EndMs is { } endMs && (_activeEndMs is null || endMs > _activeEndMs))
                {
                    _activeEndMs = endMs;
                }

                if (token.IsFinal)
                {
                    _finalOriginal.Append(token.Text);
                    IncrementLangCount(_finalSourceLangCounts, token.Language);
                }
                else
                {
                    _nonFinalOriginal.Append(token.Text);
                    IncrementLangCount(_nonFinalSourceLangCounts, token.Language);
                }

                dirtyActive = true;
            }

            if (ShouldSoftSplit())
            {
                updates ??= [];
                updates.Add(FinalizeActiveSentence(now, audioOrigin, recordAsLastClosed: false));
                dirtyActive = false;
            }
        }

        if (dirtyLastClosed && _lastClosedId is not null)
        {
            string closedTarget = _lastClosedTranslation.ToString().Trim();
            if (closedTarget.Length > 0)
            {
                updates ??= [];
                updates.Add(CaptionUpdate.Upsert(new CaptionSegment
                {
                    SentenceId = _lastClosedId,
                    SourceText = _lastClosedSource,
                    SourceState = CaptionState.Final,
                    TargetText = closedTarget,
                    TranslationState = TranslationState.Final,
                    SourceLanguage = _lastClosedSourceLanguage,
                    EngineName = _engineName,
                    AudioStart = _lastClosedAudioStart,
                    AudioEnd = _lastClosedAudioEnd,
                    UpdatedAt = now
                }));
            }
        }

        if (dirtyActive && HasActiveContent())
        {
            updates ??= [];
            updates.Add(BuildActivePartialUpdate(now, audioOrigin));
        }

        if (message.Finished)
        {
            var finishedUpdate = FinalizeOnStreamFinished(now, audioOrigin);
            if (finishedUpdate is not null)
            {
                updates ??= [];
                updates.Add(finishedUpdate);
            }
        }

        return updates is null ? Array.Empty<CaptionUpdate>() : updates;
    }

    /// <summary>연결 끊김·강제 정지로 종결할 때 미확정 원문과 대기 중 번역을 Interrupted로 닫는다(Core R10).</summary>
    public CaptionUpdate? FlushActive(DateTimeOffset now, TimeSpan? audioOrigin = null)
    {
        var segments = new List<CaptionSegment>(2);

        if (_lastClosedId is not null && _lastClosedTranslation.Length == 0)
        {
            segments.Add(new CaptionSegment
            {
                SentenceId = _lastClosedId,
                SourceText = _lastClosedSource,
                SourceState = CaptionState.Final,
                TargetText = null,
                TranslationState = TranslationState.Interrupted,
                SourceLanguage = _lastClosedSourceLanguage,
                EngineName = _engineName,
                AudioStart = _lastClosedAudioStart,
                AudioEnd = _lastClosedAudioEnd,
                UpdatedAt = now
            });
        }

        _lastClosedId = null;
        _lastClosedSourceLanguage = null;

        if (HasActiveContent())
        {
            string id = CurrentSentenceId();
            string source = Combine(_finalOriginal, _nonFinalOriginal);
            string finalTrans = _finalTranslation.ToString().Trim();
            bool hasNonFinalTrans = _nonFinalTranslation.Length > 0;
            TimeSpan? audioStart = ToSessionTime(_activeStartMs, audioOrigin);
            TimeSpan? audioEnd = ToSessionTime(_activeEndMs, audioOrigin);
            string? sourceLanguage = ResolveActiveSourceLanguage();

            // 이미 확정된 번역이 있고 비확정 꼬리가 없으면 Final, 아니면 Interrupted(TargetText=null)
            var (targetText, translationState) = (finalTrans.Length > 0 && !hasNonFinalTrans)
                ? (finalTrans, TranslationState.Final)
                : ((string?)null, TranslationState.Interrupted);

            _sentenceSeq++;
            ClearActiveBuffers();

            segments.Add(new CaptionSegment
            {
                SentenceId = id,
                SourceText = source,
                SourceState = CaptionState.Interrupted,
                TargetText = targetText,
                TranslationState = translationState,
                SourceLanguage = sourceLanguage,
                EngineName = _engineName,
                AudioStart = audioStart,
                AudioEnd = audioEnd,
                UpdatedAt = now
            });
        }
        else
        {
            ClearActiveBuffers();
        }

        return segments.Count > 0 ? CaptionUpdate.Upsert(segments.ToArray()) : null;
    }

    private CaptionUpdate? FinalizeOnStreamFinished(DateTimeOffset now, TimeSpan? audioOrigin)
    {
        var segments = new List<CaptionSegment>(2);

        if (_lastClosedId is not null && _lastClosedTranslation.Length == 0)
        {
            segments.Add(new CaptionSegment
            {
                SentenceId = _lastClosedId,
                SourceText = _lastClosedSource,
                SourceState = CaptionState.Final,
                TargetText = null,
                TranslationState = TranslationState.Interrupted,
                SourceLanguage = _lastClosedSourceLanguage,
                EngineName = _engineName,
                AudioStart = _lastClosedAudioStart,
                AudioEnd = _lastClosedAudioEnd,
                UpdatedAt = now
            });
        }

        _lastClosedId = null;
        _lastClosedSourceLanguage = null;

        if (HasActiveContent())
        {
            string id = CurrentSentenceId();
            string source = Combine(_finalOriginal, _nonFinalOriginal);
            string translation = Combine(_finalTranslation, _nonFinalTranslation);
            TimeSpan? audioStart = ToSessionTime(_activeStartMs, audioOrigin);
            TimeSpan? audioEnd = ToSessionTime(_activeEndMs, audioOrigin);
            string? sourceLanguage = ResolveActiveSourceLanguage();

            var (targetText, translationState) = translation.Length > 0
                ? (translation, TranslationState.Final)
                : ((string?)null, TranslationState.Interrupted);

            _sentenceSeq++;
            ClearActiveBuffers();

            segments.Add(new CaptionSegment
            {
                SentenceId = id,
                SourceText = source,
                SourceState = CaptionState.Final,
                TargetText = targetText,
                TranslationState = translationState,
                SourceLanguage = sourceLanguage,
                EngineName = _engineName,
                AudioStart = audioStart,
                AudioEnd = audioEnd,
                UpdatedAt = now
            });
        }
        else
        {
            ClearActiveBuffers();
        }

        return segments.Count > 0 ? CaptionUpdate.Upsert(segments.ToArray()) : null;
    }

    private bool HasActiveContent()
        => _finalOriginal.Length > 0
           || _nonFinalOriginal.Length > 0
           || _finalTranslation.Length > 0
           || _nonFinalTranslation.Length > 0;

    private bool ShouldSoftSplit()
    {
        if (_finalOriginal.Length < _softSplitCharLimit
            || _nonFinalOriginal.Length > 0
            || _nonFinalTranslation.Length > 0
            || _finalTranslation.Length == 0)
        {
            return false;
        }

        string orig = _finalOriginal.ToString().TrimEnd();
        string trans = _finalTranslation.ToString().TrimEnd();
        return EndsWithSentencePunctuation(orig) && EndsWithSentencePunctuation(trans);
    }

    private static bool EndsWithSentencePunctuation(string text)
        => text.Length > 0 && text[^1] is '.' or '?' or '!' or '。' or '？' or '！';

    private CaptionUpdate BuildActivePartialUpdate(DateTimeOffset now, TimeSpan? audioOrigin)
    {
        string source = Combine(_finalOriginal, _nonFinalOriginal);
        string translation = Combine(_finalTranslation, _nonFinalTranslation);

        var (targetText, translationState) = translation.Length > 0
            ? (translation, TranslationState.Partial)
            : ((string?)null, TranslationState.Pending);

        return CaptionUpdate.Upsert(new CaptionSegment
        {
            SentenceId = CurrentSentenceId(),
            SourceText = source,
            SourceState = CaptionState.Partial,
            TargetText = targetText,
            TranslationState = translationState,
            SourceLanguage = ResolveActiveSourceLanguage(),
            EngineName = _engineName,
            AudioStart = ToSessionTime(_activeStartMs, audioOrigin),
            AudioEnd = ToSessionTime(_activeEndMs, audioOrigin),
            UpdatedAt = now
        });
    }

    private CaptionUpdate FinalizeActiveSentence(DateTimeOffset now, TimeSpan? audioOrigin, bool recordAsLastClosed)
    {
        string id = CurrentSentenceId();
        string source = Combine(_finalOriginal, _nonFinalOriginal);
        string translation = Combine(_finalTranslation, _nonFinalTranslation);
        TimeSpan? audioStart = ToSessionTime(_activeStartMs, audioOrigin);
        TimeSpan? audioEnd = ToSessionTime(_activeEndMs, audioOrigin);
        string? sourceLanguage = ResolveActiveSourceLanguage();

        var (targetText, translationState) = translation.Length > 0
            ? (translation, TranslationState.Final)
            : ((string?)null, TranslationState.Pending);

        if (recordAsLastClosed)
        {
            _lastClosedId = id;
            _lastClosedSource = source;
            _lastClosedTranslation.Clear();
            if (translation.Length > 0)
            {
                _lastClosedTranslation.Append(translation);
            }

            _lastClosedSourceLanguage = sourceLanguage;
            _lastClosedAudioStart = audioStart;
            _lastClosedAudioEnd = audioEnd;
        }
        else
        {
            _lastClosedId = null;
            _lastClosedSourceLanguage = null;
        }

        _sentenceSeq++;
        ClearActiveBuffers();

        return CaptionUpdate.Upsert(new CaptionSegment
        {
            SentenceId = id,
            SourceText = source,
            SourceState = CaptionState.Final,
            TargetText = targetText,
            TranslationState = translationState,
            SourceLanguage = sourceLanguage,
            EngineName = _engineName,
            AudioStart = audioStart,
            AudioEnd = audioEnd,
            UpdatedAt = now
        });
    }

    private string CurrentSentenceId() => $"{_idPrefix}S-{_sentenceSeq:0000}";

    private void ClearActiveBuffers()
    {
        _finalOriginal.Clear();
        _nonFinalOriginal.Clear();
        _finalTranslation.Clear();
        _nonFinalTranslation.Clear();
        _finalSourceLangCounts.Clear();
        _nonFinalSourceLangCounts.Clear();
        _finalFallbackLangCounts.Clear();
        _nonFinalFallbackLangCounts.Clear();
        _activeStartMs = null;
        _activeEndMs = null;
    }

    private string? ResolveActiveSourceLanguage()
        => PickMajorityLanguage(_finalSourceLangCounts)
           ?? PickMajorityLanguage(_nonFinalSourceLangCounts)
           ?? PickMajorityLanguage(_finalFallbackLangCounts)
           ?? PickMajorityLanguage(_nonFinalFallbackLangCounts);

    private static void IncrementLangCount(Dictionary<string, int> counts, string? rawLanguage)
    {
        string? lang = NormalizeLanguage(rawLanguage);
        if (lang is null)
        {
            return;
        }

        counts[lang] = counts.TryGetValue(lang, out int current) ? current + 1 : 1;
    }

    private static string? PickMajorityLanguage(Dictionary<string, int> counts)
    {
        string? best = null;
        int bestCount = 0;
        foreach (var (lang, count) in counts)
        {
            if (count > bestCount)
            {
                best = lang;
                bestCount = count;
            }
        }

        return best;
    }

    private static string? NormalizeLanguage(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        string normalized = code.Trim().ToLowerInvariant();
        return normalized == "und" ? null : normalized;
    }

    private static string Combine(StringBuilder finalPart, StringBuilder nonFinalPart)
    {
        if (nonFinalPart.Length == 0)
        {
            return finalPart.ToString().Trim();
        }

        if (finalPart.Length == 0)
        {
            return nonFinalPart.ToString().Trim();
        }

        return (finalPart.ToString() + nonFinalPart.ToString()).Trim();
    }

    private static TimeSpan? ToSessionTime(int? offsetMs, TimeSpan? origin)
        => offsetMs is { } ms ? (origin ?? TimeSpan.Zero) + TimeSpan.FromMilliseconds(ms) : null;
}
