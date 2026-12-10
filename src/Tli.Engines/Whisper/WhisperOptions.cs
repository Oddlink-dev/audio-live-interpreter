using System.Buffers.Binary;
using System.Text;
using Tli.Engines.Vad;
using Whisper.net;

namespace Tli.Engines.Whisper;

public sealed record WhisperOptions
{
    public string ModelPath { get; init; } = string.Empty; // 필수 로컬 GGML 모델 파일 경로 (자동 다운로드 금지)
    public string Language { get; init; } = "auto";
    public string TargetLanguage { get; init; } = "ko";
    public int Threads { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
    public SegmenterOptions Segmenter { get; init; } = new();
    public EnergyVadOptions Vad { get; init; } = new();
}

/// <summary>16kHz mono PCM16 LE 오디오 구간을 텍스트로 전사하는 추상화(모델 파일 없이 단위 테스트 가능).</summary>
public interface IWhisperTranscriber : IAsyncDisposable
{
    Task<string> TranscribeAsync(ReadOnlyMemory<byte> pcm16Mono16k, bool isFinal, CancellationToken ct);
}

/// <summary>Whisper.net(whisper.cpp CPU) 기반 로컬 전사기. 모델을 자동 다운로드하지 않는다.</summary>
public sealed class WhisperNetTranscriber : IWhisperTranscriber
{
    private const int PartialMaxTokensPerSegment = 48;
    private const int FinalMaxTokensPerSegment = 128;

    private readonly WhisperFactory _factory;
    private readonly WhisperProcessor _partialProcessor;
    private readonly WhisperProcessor _finalProcessor;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WhisperNetTranscriber(WhisperOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ModelPath) || !File.Exists(options.ModelPath))
        {
            throw new FileNotFoundException("로컬 Whisper 모델 파일을 찾을 수 없습니다.", options.ModelPath);
        }

        _factory = WhisperFactory.FromPath(options.ModelPath);
        try
        {
            _partialProcessor = BuildProcessor(_factory, options, PartialMaxTokensPerSegment);
            _finalProcessor = BuildProcessor(_factory, options, FinalMaxTokensPerSegment);
        }
        catch
        {
            _partialProcessor?.Dispose();
            _factory.Dispose();
            throw;
        }
    }

    public async Task<string> TranscribeAsync(ReadOnlyMemory<byte> pcm16Mono16k, bool isFinal, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (pcm16Mono16k.Length < 2)
        {
            return string.Empty;
        }

        float[] samples = ConvertPcm16ToFloat(pcm16Mono16k.Span);
        WhisperProcessor processor = isFinal ? _finalProcessor : _partialProcessor;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var sb = new StringBuilder();
            await foreach (var segment in processor.ProcessAsync(samples, ct).ConfigureAwait(false))
            {
                if (!string.IsNullOrWhiteSpace(segment.Text))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append(' ');
                    }

                    sb.Append(segment.Text.Trim());
                }
            }

            return sb.ToString();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _partialProcessor.DisposeAsync().ConfigureAwait(false);
        await _finalProcessor.DisposeAsync().ConfigureAwait(false);
        _factory.Dispose();
        _gate.Dispose();
    }

    private static WhisperProcessor BuildProcessor(WhisperFactory factory, WhisperOptions options, int maxTokens)
    {
        // 온도 폴백(temperature_inc)과 다중 샘플링(best_of)을 꺼 짧은 Partial에서 디코딩 루프 정지를 막는다
        var builder = factory.CreateBuilder()
            .WithThreads(Math.Max(1, options.Threads))
            .WithNoContext()
            .WithSingleSegment()
            .WithTemperature(0f)
            .WithTemperatureInc(0f)
            .WithGreedySamplingStrategy(g => g.WithBestOf(1))
            .WithMaxTokensPerSegment(maxTokens);

        if (string.IsNullOrWhiteSpace(options.Language)
            || options.Language.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            builder.WithLanguageDetection();
        }
        else
        {
            builder.WithLanguage(options.Language);
        }

        return builder.Build();
    }

    private static float[] ConvertPcm16ToFloat(ReadOnlySpan<byte> pcm16)
    {
        int sampleCount = pcm16.Length / 2;
        float[] result = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            short sample = BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(i * 2, 2));
            result[i] = sample / 32768f;
        }

        return result;
    }
}
