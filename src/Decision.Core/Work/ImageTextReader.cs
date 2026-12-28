using Decision.Core.Engine;

namespace Decision.Core.Work;

/// <summary>How images and scanned PDF pages are read into text.</summary>
public enum ImageReadMode
{
    /// <summary>Windows OCR on this PC (offline, free).</summary>
    Local,
    /// <summary>The writing AI the chat uses (Claude Code or GitHub Copilot), shown the image.</summary>
    Ai,
    /// <summary>Images and scanned pages are left unread, as before.</summary>
    Off
}

public static class ImageReadModes
{
    /// <summary>"local" / "ai" / "off"; anything else falls back to Local.</summary>
    public static ImageReadMode Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "ai" => ImageReadMode.Ai,
        "off" => ImageReadMode.Off,
        _ => ImageReadMode.Local
    };
}

/// <summary>Settings for reading documents that may hold images or scanned pages.</summary>
public sealed class DocumentReadOptions
{
    public ImageReadMode ImageMode { get; init; } = ImageReadMode.Local;
    public string? AiEngine { get; init; } = "claude";
    public string? AiModel { get; init; }
    public int MaxImagePages { get; init; } = 50;
    public string? CacheDirectory { get; init; }
    public IPipelineAiRunner? AiRunner { get; init; }
    /// <summary>Replaced in tests and by callers that bring their own reader.</summary>
    public IImageTextReader? ImageReader { get; init; }

    public static ImageReadMode ParseImageMode(string? value) => ImageReadModes.Parse(value);

    public static string NormalizeAiEngine(string? engine) =>
        string.IsNullOrWhiteSpace(engine) ? PipelineAiEngines.Claude : engine.Trim().ToLowerInvariant();

    /// <summary>The part of the cache key that keeps local, AI and off results apart.</summary>
    public static string ModeSignature(DocumentReadOptions options)
    {
        if (options.ImageMode == ImageReadMode.Off) return "off";
        if (options.ImageMode == ImageReadMode.Local) return "local:v1";
        var model = string.IsNullOrWhiteSpace(options.AiModel) ? string.Empty : options.AiModel.Trim();
        return $"ai:{NormalizeAiEngine(options.AiEngine)}:{model}:v1";
    }
}

/// <summary>Whether the local OCR engine can run and which languages it has.</summary>
public sealed record ImageOcrStatus(bool Available, IReadOnlyList<string> Languages, bool HasJapanese, bool HasEnglish, string? Reason = null);

/// <summary>The text read out of one image. Problem is a code the screen translates (ocr_unavailable, unreadable...).</summary>
public sealed record ImageReadResult(string Text, string? Problem = null, string? WarningCode = null, string? EngineUsed = null, bool FromCache = false);

public interface IImageTextReader
{
    Task<ImageOcrStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<ImageReadResult> ReadImageAsync(byte[] imageBytes, string fileName, DocumentReadOptions options, CancellationToken cancellationToken = default);
}

/// <summary>Picks the reader for the chosen mode. Injected readers win, which is how tests stay offline.</summary>
public sealed class CompositeImageTextReader : IImageTextReader, IDisposable
{
    public static CompositeImageTextReader Shared { get; } = new();

    private readonly Lazy<IImageTextReader> _local;
    private readonly IImageTextReader _ai;

    public CompositeImageTextReader(IImageTextReader? local = null, IImageTextReader? ai = null)
    {
        _local = new(() => local ?? new WindowsOcrImageReader());
        _ai = ai ?? new AiVisionImageReader();
    }

    public Task<ImageOcrStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        _local.Value.GetStatusAsync(cancellationToken);

    public Task<ImageReadResult> ReadImageAsync(byte[] imageBytes, string fileName, DocumentReadOptions options, CancellationToken cancellationToken = default)
    {
        if (options.ImageReader is { } injected && !ReferenceEquals(injected, this))
        {
            return injected.ReadImageAsync(imageBytes, fileName, options, cancellationToken);
        }

        return options.ImageMode == ImageReadMode.Ai
            ? _ai.ReadImageAsync(imageBytes, fileName, options, cancellationToken)
            : options.ImageMode == ImageReadMode.Off
                ? Task.FromResult(new ImageReadResult(string.Empty, Problem: "image_disabled"))
                : _local.Value.ReadImageAsync(imageBytes, fileName, options, cancellationToken);
    }

    public void Dispose()
    {
        if (_local.IsValueCreated && _local.Value is IDisposable local) local.Dispose();
        if (!ReferenceEquals(_ai, this) && _ai is IDisposable ai) ai.Dispose();
    }
}
