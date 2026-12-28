using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace Decision.Core.Work;

/// <summary>One word the local OCR engine found, with its box in the image (pixels, origin top-left).</summary>
public sealed record OcrWord(string Text, double X, double Y, double Width, double Height);

/// <summary>One line the local OCR engine returned.</summary>
public sealed record OcrLine(string Text, IReadOnlyList<OcrWord> Words);

/// <summary>
/// Reads images with the OCR engine built into Windows (Windows.Media.Ocr). Decision.Core stays on net10.0, so the
/// engine is reached through a small pool of persistent Windows PowerShell 5.1 workers that speak one-line JSON.
/// </summary>
public sealed class WindowsOcrImageReader : IImageTextReader, IDisposable
{
    private const int MaxImageDimension = 2600; // OcrEngine.MaxImageDimension
    private const string NoJapanesePack = "ocr_no_japanese_pack";

    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly Lazy<string> EncodedScript = new(() =>
        Convert.ToBase64String(Encoding.Unicode.GetBytes(Script)));

    private readonly SemaphoreSlim _slots;
    private readonly ConcurrentBag<OcrWorker> _idle = new();
    private readonly object _gate = new();
    private readonly List<OcrWorker> _all = [];
    private bool _disposed;

    public WindowsOcrImageReader()
    {
        var maxWorkers = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        _slots = new SemaphoreSlim(maxWorkers, maxWorkers);
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    public async Task<ImageOcrStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new ImageOcrStatus(false, [], false, false, "not_windows");
        }

        try
        {
            var response = await SendAsync("{\"cmd\":\"status\"}", cancellationToken);
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            var ok = root.TryGetProperty("ok", out var okValue) && okValue.ValueKind == JsonValueKind.True;
            var languages = new List<string>();
            if (root.TryGetProperty("languages", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } tag) languages.Add(tag);
                }
            }

            var available = ok && languages.Count > 0;
            if (available && root.TryGetProperty("available", out var availableValue) && availableValue.ValueKind == JsonValueKind.False)
            {
                available = false;
            }

            var hasJapanese = languages.Any(l => l.StartsWith("ja", StringComparison.OrdinalIgnoreCase));
            var hasEnglish = languages.Any(l => l.StartsWith("en", StringComparison.OrdinalIgnoreCase));
            return new ImageOcrStatus(available, languages, hasJapanese, hasEnglish, available ? null : "ocr_unavailable");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new ImageOcrStatus(false, [], false, false, "ocr_unavailable");
        }
    }

    public async Task<ImageReadResult> ReadImageAsync(byte[] imageBytes, string fileName, DocumentReadOptions options, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new ImageReadResult(string.Empty, Problem: "ocr_unavailable", EngineUsed: "local");
        }

        if (imageBytes is not { Length: > 0 })
        {
            return new ImageReadResult(string.Empty, Problem: "unreadable", EngineUsed: "local");
        }

        SKBitmap? source;
        try
        {
            source = SKBitmap.Decode(imageBytes);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            source = null;
        }

        if (source is null)
        {
            return new ImageReadResult(string.Empty, Problem: "unreadable", EngineUsed: "local");
        }

        using var decoded = source;
        SKBitmap? resized = null;
        string? temporary = null;
        try
        {
            var bitmap = source;
            var longest = Math.Max(source.Width, source.Height);
            if (longest > MaxImageDimension)
            {
                var scale = (double)MaxImageDimension / longest;
                var width = Math.Max(1, (int)Math.Round(source.Width * scale));
                var height = Math.Max(1, (int)Math.Round(source.Height * scale));
                resized = source.Resize(new SKImageInfo(width, height), new SKSamplingOptions(SKFilterMode.Linear));
                if (resized is null)
                {
                    return new ImageReadResult(string.Empty, Problem: "unreadable", EngineUsed: "local");
                }

                bitmap = resized;
            }

            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            if (encoded is null)
            {
                return new ImageReadResult(string.Empty, Problem: "unreadable", EngineUsed: "local");
            }

            // Windows OCR reads PNG, JPEG, BMP and TIFF but not WebP; encoding everything as PNG also covers
            // images larger than the OCR engine's limit after the resize above.
            temporary = Path.Combine(Path.GetTempPath(), "decision-ocr-" + Guid.NewGuid().ToString("N") + ".png");
            await File.WriteAllBytesAsync(temporary, encoded.ToArray(), cancellationToken);

            var request = JsonSerializer.Serialize(new { cmd = "ocr", path = temporary });
            var response = await SendAsync(request, cancellationToken);
            return ParseOcrResponse(response);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new ImageReadResult(string.Empty, Problem: "ocr_unavailable", EngineUsed: "local");
        }
        finally
        {
            resized?.Dispose();
            if (temporary is not null)
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            }
        }
    }

    private static ImageReadResult ParseOcrResponse(string response)
    {
        try
        {
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            if (!root.TryGetProperty("ok", out var okValue) || okValue.ValueKind != JsonValueKind.True)
            {
                var error = root.TryGetProperty("error", out var errorValue) && errorValue.ValueKind == JsonValueKind.String
                    ? errorValue.GetString() ?? string.Empty
                    : string.Empty;
                var problem = error.Contains("ocr_unavailable", StringComparison.OrdinalIgnoreCase)
                    ? "ocr_unavailable"
                    : "ocr_failed";
                return new ImageReadResult(string.Empty, Problem: problem, EngineUsed: "local");
            }

            var language = root.TryGetProperty("language", out var languageValue) && languageValue.ValueKind == JsonValueKind.String
                ? languageValue.GetString()
                : null;
            var warning = language is not null && language.StartsWith("ja", StringComparison.OrdinalIgnoreCase)
                ? null
                : NoJapanesePack;

            var words = new List<OcrWord>();
            var fallback = new List<string>();
            if (root.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
            {
                foreach (var line in lines.EnumerateArray())
                {
                    if (line.ValueKind != JsonValueKind.Object) continue;
                    var before = words.Count;
                    if (line.TryGetProperty("words", out var lineWords) && lineWords.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var word in lineWords.EnumerateArray())
                        {
                            if (word.ValueKind != JsonValueKind.Object) continue;
                            var text = word.TryGetProperty("text", out var textValue) && textValue.ValueKind == JsonValueKind.String
                                ? textValue.GetString()
                                : null;
                            if (string.IsNullOrWhiteSpace(text)) continue;
                            words.Add(new OcrWord(text, Number(word, "x"), Number(word, "y"), Number(word, "w"), Number(word, "h")));
                        }
                    }

                    if (words.Count == before && line.TryGetProperty("text", out var lineText) && lineText.ValueKind == JsonValueKind.String
                        && lineText.GetString() is { Length: > 0 } plain && !string.IsNullOrWhiteSpace(plain))
                    {
                        fallback.Add(plain);
                    }
                }
            }

            var textResult = words.Count > 0 ? ReconstructText(words) : string.Join('\n', fallback);
            return new ImageReadResult(textResult, WarningCode: warning, EngineUsed: "local");
        }
        catch (JsonException)
        {
            return new ImageReadResult(string.Empty, Problem: "ocr_failed", EngineUsed: "local");
        }
    }

    private static double Number(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return 0;
    }

    /// <summary>
    /// Turns OCR words back into rows. Words on the same baseline form one row; a wide gap between words becomes a tab
    /// so tables stay readable, and a normal gap becomes a space. Small gaps inside Japanese words stay joined.
    /// </summary>
    public static string ReconstructText(IEnumerable<OcrWord> words)
    {
        var all = new List<OcrWord>();
        foreach (var word in words)
        {
            if (!string.IsNullOrWhiteSpace(word.Text)) all.Add(word);
        }

        if (all.Count == 0) return string.Empty;

        var lines = new List<LineGroup>();
        foreach (var word in all.OrderBy(w => w.Y + w.Height / 2).ThenBy(w => w.X))
        {
            LineGroup? best = null;
            var bestOverlap = 0.0;
            foreach (var line in lines)
            {
                var height = Math.Max(1, Math.Min(word.Height, line.AverageHeight));
                var overlap = Math.Min(word.Y + word.Height, line.Bottom) - Math.Max(word.Y, line.Top);
                if (overlap >= height * 0.5 && overlap > bestOverlap)
                {
                    bestOverlap = overlap;
                    best = line;
                }
            }

            if (best is null) lines.Add(new LineGroup(word));
            else best.Add(word);
        }

        var result = new StringBuilder();
        foreach (var line in lines.OrderBy(l => l.Center))
        {
            var ordered = line.Words.OrderBy(w => w.X).ToList();
            var averageHeight = Math.Max(1, ordered.Average(w => w.Height));
            var totalChars = ordered.Sum(w => Math.Max(1, w.Text.Length));
            var averageCharWidth = ordered.Sum(w => w.Width) / Math.Max(1, totalChars);
            var text = new StringBuilder();
            OcrWord? previous = null;
            foreach (var word in ordered)
            {
                var value = word.Text.Trim();
                if (value.Length == 0) continue;
                if (previous is not null)
                {
                    var gap = word.X - (previous.X + previous.Width);
                    var height = Math.Max(averageHeight, Math.Max(previous.Height, word.Height));
                    if (gap > height * 1.4 || gap > averageCharWidth * 2.2) text.Append('\t');
                    else if (gap > height * 0.2) text.Append(' ');
                }

                text.Append(value);
                previous = word;
            }

            if (text.Length > 0) result.Append(text).Append('\n');
        }

        return result.ToString().TrimEnd('\n');
    }

    private sealed class LineGroup
    {
        public List<OcrWord> Words { get; } = [];
        public double Top { get; private set; }
        public double Bottom { get; private set; }
        public double AverageHeight => Words.Count == 0 ? 1 : Words.Average(w => w.Height);
        public double Center => (Top + Bottom) / 2;

        public LineGroup(OcrWord word)
        {
            Words.Add(word);
            Top = word.Y;
            Bottom = word.Y + Math.Max(1, word.Height);
        }

        public void Add(OcrWord word)
        {
            Words.Add(word);
            Top = Math.Min(Top, word.Y);
            Bottom = Math.Max(Bottom, word.Y + Math.Max(1, word.Height));
        }
    }

    // ---- Worker pool ----

    private async Task<string> SendAsync(string requestJson, CancellationToken cancellationToken)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(WindowsOcrImageReader));
        await _slots.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var worker = AcquireWorker();
                try
                {
                    var response = await worker.SendAsync(requestJson, cancellationToken);
                    if (!_disposed && worker.IsAlive) _idle.Add(worker);
                    else Discard(worker);
                    return response;
                }
                catch (OperationCanceledException)
                {
                    Discard(worker);
                    throw;
                }
                catch (Exception) when (attempt == 0)
                {
                    Discard(worker);
                }
                catch
                {
                    Discard(worker);
                    throw;
                }
            }
        }
        finally
        {
            _slots.Release();
        }
    }

    private OcrWorker AcquireWorker()
    {
        while (_idle.TryTake(out var idle))
        {
            if (idle.IsAlive) return idle;
            Discard(idle);
        }

        var created = new OcrWorker();
        lock (_gate)
        {
            if (_disposed)
            {
                created.Dispose();
                throw new ObjectDisposedException(nameof(WindowsOcrImageReader));
            }

            _all.Add(created);
        }

        return created;
    }

    private void Discard(OcrWorker worker)
    {
        lock (_gate) _all.Remove(worker);
        worker.Dispose();
    }

    private void OnProcessExit(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        List<OcrWorker> workers;
        lock (_gate)
        {
            workers = [.. _all];
            _all.Clear();
        }

        while (_idle.TryTake(out _)) { }
        foreach (var worker in workers) worker.Dispose();
        try { _slots.Dispose(); } catch { }
    }

    private sealed class OcrWorker : IDisposable
    {
        private readonly Process _process;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private volatile bool _broken;
        private volatile bool _disposed;

        public OcrWorker()
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = PowerShellPath(),
                Arguments = "-NoProfile -NonInteractive -NoLogo -ExecutionPolicy Bypass -EncodedCommand " + EncodedScript.Value,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardInputEncoding = Utf8,
                StandardOutputEncoding = Utf8,
                StandardErrorEncoding = Utf8,
                WorkingDirectory = Path.GetTempPath()
            };
            _process = new Process { StartInfo = startInfo };
            // Drain stderr so the child never blocks on a full pipe; the protocol talks only over stdout.
            _process.ErrorDataReceived += (_, _) => { };
            try
            {
                if (!_process.Start()) throw new InvalidOperationException("The OCR worker did not start.");
                _process.BeginErrorReadLine();
            }
            catch
            {
                _broken = true;
                try { _process.Dispose(); } catch { }
                throw;
            }
        }

        public bool IsAlive
        {
            get
            {
                if (_broken || _disposed) return false;
                try { return !_process.HasExited; }
                catch { return false; }
            }
        }

        public async Task<string> SendAsync(string requestLine, CancellationToken cancellationToken)
        {
            await _lock.WaitAsync(cancellationToken);
            try
            {
                if (!IsAlive) throw new IOException("The OCR worker is not running.");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(90));
                try
                {
                    await _process.StandardInput.WriteAsync((requestLine + "\n").AsMemory(), timeout.Token);
                    await _process.StandardInput.FlushAsync(timeout.Token);
                    var line = await _process.StandardOutput.ReadLineAsync(timeout.Token);
                    if (line is null)
                    {
                        _broken = true;
                        throw new IOException("The OCR worker closed its output.");
                    }

                    return line;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    _broken = true;
                    throw new IOException("The OCR worker timed out.");
                }
                catch (IOException)
                {
                    _broken = true;
                    throw;
                }
            }
            finally
            {
                try { _lock.Release(); } catch (ObjectDisposedException) { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _broken = true;
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
            try { _process.Dispose(); } catch { }
            try { _lock.Dispose(); } catch { }
        }

        private static string PowerShellPath()
        {
            var root = Environment.GetEnvironmentVariable("SystemRoot");
            if (!string.IsNullOrEmpty(root))
            {
                var full = Path.Combine(root, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
                if (File.Exists(full)) return full;
            }

            return "powershell.exe";
        }
    }

    private const string Script = """
        $ErrorActionPreference = 'Stop'
        [Console]::InputEncoding = New-Object System.Text.UTF8Encoding($false)
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
        Add-Type -AssemblyName System.Runtime.WindowsRuntime
        $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]
        $null = [Windows.Media.Ocr.OcrResult, Windows.Foundation, ContentType=WindowsRuntime]
        $null = [Windows.Storage.StorageFile, Windows.Storage, ContentType=WindowsRuntime]
        $null = [Windows.Storage.Streams.IRandomAccessStream, Windows.Storage.Streams, ContentType=WindowsRuntime]
        $null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics, ContentType=WindowsRuntime]
        $null = [Windows.Graphics.Imaging.SoftwareBitmap, Windows.Graphics, ContentType=WindowsRuntime]
        $null = [Windows.Globalization.Language, Windows.Globalization, ContentType=WindowsRuntime]
        $asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
        function Await($op, $type) {
          $task = $asTaskGeneric.MakeGenericMethod($type).Invoke($null, @($op))
          $task.Wait(-1) | Out-Null
          $task.Result
        }
        $langs = @()
        try { $langs = @([Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages | ForEach-Object { $_.LanguageTag }) } catch { }
        $engine = $null
        $chosen = $null
        $ja = $langs | Where-Object { $_ -like 'ja*' } | Select-Object -First 1
        if ($ja) { try { $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage((New-Object Windows.Globalization.Language $ja)); if ($engine) { $chosen = $ja } } catch { } }
        if (-not $engine) { try { $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages(); if ($engine) { $chosen = $engine.RecognizerLanguage.LanguageTag } } catch { } }
        if (-not $engine -and $langs.Count -gt 0) { try { $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage((New-Object Windows.Globalization.Language $langs[0])); if ($engine) { $chosen = $langs[0] } } catch { } }
        function Reply($obj) { [Console]::Out.WriteLine(($obj | ConvertTo-Json -Compress -Depth 6)) }
        while ($true) {
          $line = [Console]::In.ReadLine()
          if ($null -eq $line) { break }
          if ([string]::IsNullOrWhiteSpace($line)) { continue }
          try {
            $req = $line | ConvertFrom-Json
            if ($req.cmd -eq 'status') {
              Reply @{ ok = $true; available = ($null -ne $engine -and $langs.Count -gt 0); languages = @($langs); language = $chosen }
            } elseif ($req.cmd -eq 'ocr') {
              if ($null -eq $engine) { Reply @{ ok = $false; error = 'ocr_unavailable' }; continue }
              $file = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync($req.path)) ([Windows.Storage.StorageFile])
              $stream = Await ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
              $decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
              $bitmap = Await ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
              $result = Await ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
              $lines = @()
              foreach ($l in $result.Lines) {
                $words = @()
                foreach ($w in $l.Words) {
                  $r = $w.BoundingRect
                  $words += @{ text = $w.Text; x = $r.X; y = $r.Y; w = $r.Width; h = $r.Height }
                }
                $lines += @{ text = $l.Text; words = $words }
              }
              $bitmap.Dispose(); $stream.Dispose()
              Reply @{ ok = $true; language = $chosen; lines = $lines }
            } else {
              Reply @{ ok = $false; error = 'unknown_command' }
            }
          } catch {
            Reply @{ ok = $false; error = $_.Exception.Message }
          }
        }
        """;
}
