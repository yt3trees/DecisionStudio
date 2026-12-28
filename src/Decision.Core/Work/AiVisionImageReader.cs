using Decision.Core.Engine;
using SkiaSharp;

namespace Decision.Core.Work;

/// <summary>
/// Reads an image by showing it to the AI the chat already uses (Claude Code or GitHub Copilot). The image is resized
/// to at most 1600px on its longest side and placed in a throwaway folder that is the AI's working directory, so the
/// Read tool may only see that one file (no write or shell tools are offered).
/// </summary>
public sealed class AiVisionImageReader : IImageTextReader
{
    public const int MaxDimension = 1600;
    private static readonly SemaphoreSlim Gate = new(2, 2);
    private const string ImageName = "image.png";

    public Task<ImageOcrStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ImageOcrStatus(false, [], false, false, "ai"));

    public async Task<ImageReadResult> ReadImageAsync(byte[] imageBytes, string fileName, DocumentReadOptions options, CancellationToken cancellationToken = default)
    {
        const string engineUsed = "ai";
        if (options.AiRunner is null)
        {
            return new ImageReadResult(string.Empty, Problem: "ai_unavailable", EngineUsed: engineUsed);
        }

        if (imageBytes is not { Length: > 0 })
        {
            return new ImageReadResult(string.Empty, Problem: "unreadable", EngineUsed: engineUsed);
        }

        SKBitmap? decoded;
        try
        {
            decoded = SKBitmap.Decode(imageBytes);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            decoded = null;
        }

        if (decoded is null)
        {
            return new ImageReadResult(string.Empty, Problem: "unreadable", EngineUsed: engineUsed);
        }

        using var source = decoded;
        SKBitmap? resized = null;
        string? workDirectory = null;
        try
        {
            var bitmap = source;
            var longest = Math.Max(source.Width, source.Height);
            if (longest > MaxDimension)
            {
                var scale = (double)MaxDimension / longest;
                var width = Math.Max(1, (int)Math.Round(source.Width * scale));
                var height = Math.Max(1, (int)Math.Round(source.Height * scale));
                resized = source.Resize(new SKImageInfo(width, height), new SKSamplingOptions(SKFilterMode.Linear));
                if (resized is null)
                {
                    return new ImageReadResult(string.Empty, Problem: "unreadable", EngineUsed: engineUsed);
                }

                bitmap = resized;
            }

            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            if (encoded is null)
            {
                return new ImageReadResult(string.Empty, Problem: "unreadable", EngineUsed: engineUsed);
            }

            workDirectory = Path.Combine(Path.GetTempPath(), "decision-vision-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workDirectory);
            await File.WriteAllBytesAsync(Path.Combine(workDirectory, ImageName), encoded.ToArray(), cancellationToken);

            var engine = DocumentReadOptions.NormalizeAiEngine(options.AiEngine);
            var request = new PipelineAiRequest
            {
                Prompt = BuildPrompt(),
                WorkDirectory = workDirectory,
                Tools = ["Read"],
                AllowedTools = ["Read"],
                MaxTurns = 3,
                TimeoutSec = 120,
                Model = string.IsNullOrWhiteSpace(options.AiModel) ? null : options.AiModel.Trim()
            };

            await Gate.WaitAsync(cancellationToken);
            PipelineAiResult result;
            try
            {
                result = await options.AiRunner.RunAsync(engine, request, cancellationToken);
            }
            finally
            {
                Gate.Release();
            }

            if (!result.Success)
            {
                return new ImageReadResult(string.Empty, Problem: "ai_failed", EngineUsed: engineUsed);
            }

            return new ImageReadResult((result.Text ?? string.Empty).Trim(), EngineUsed: engineUsed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new ImageReadResult(string.Empty, Problem: "unreadable", EngineUsed: engineUsed);
        }
        finally
        {
            resized?.Dispose();
            if (workDirectory is not null)
            {
                try { if (Directory.Exists(workDirectory)) Directory.Delete(workDirectory, recursive: true); } catch { }
            }
        }
    }

    private static string BuildPrompt() =>
        $"Read the image file \"{ImageName}\" in this folder and transcribe all of the text in it faithfully, in reading order. "
        + "Write tables as Markdown tables. Note checkboxes, stamps, and handwritten marks briefly in square brackets. "
        + "Output only the transcription, with no extra commentary.";
}
