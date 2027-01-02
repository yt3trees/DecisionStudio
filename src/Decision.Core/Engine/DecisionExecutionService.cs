using System.Diagnostics;
using System.Globalization;
using System.Text;
using Decision.Core.Chat;
using Decision.Core.Copilot;
using Decision.Core.Models;
using Decision.Core.Storage;

namespace Decision.Core.Engine;

public sealed class DecisionExecutionService
{
    private const double BoundaryWarnMargin = 0.05;

    private readonly DecisionProfileStore _store;
    private readonly IDecisionBackend _liveBackend;
    private readonly IDecisionBackend _mockBackend;

    public DecisionExecutionService(
        DecisionProfileStore store,
        IDecisionBackend liveBackend,
        IDecisionBackend? mockBackend = null)
    {
        _store = store;
        _liveBackend = liveBackend;
        _mockBackend = mockBackend ?? new MockDecisionBackend();
    }

    public Task<IReadOnlyList<DecisionModelSummary>> ListModelsAsync(string mode = "live", CancellationToken cancellationToken = default)
    {
        var backend = string.Equals(mode, "mock", StringComparison.OrdinalIgnoreCase)
            ? _mockBackend
            : _liveBackend;
        return backend.ListModelsAsync(cancellationToken);
    }

    public async Task<DecisionExecutionResult> ExecuteProfileAsync(
        string idOrKey,
        DecisionExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        var doc = _store.GetProfile(idOrKey)
            ?? throw new FileNotFoundException($"Decision profile not found: {idOrKey}");

        return await ExecuteLoadedProfileAsync(doc.ProfileKey, doc.Profile, request, cancellationToken);
    }

    public async Task<DecisionExecutionResult> ExecuteLoadedProfileAsync(
        string profileKey,
        DecisionProfile profile,
        DecisionExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        var mode = string.Equals(request.Mode, "mock", StringComparison.OrdinalIgnoreCase) ? "mock" : "live";
        var profileHash = DefinitionVersionStore.HashOf(profile);
        var model = string.IsNullOrWhiteSpace(request.ModelOverride) ? profile.Model : request.ModelOverride;
        var resolvedInput = InputSchemaValidator.Resolve(profile, request.ContextKind, request.ContextText);
        var contextKind = resolvedInput.ContextKind;
        var inputWarnings = resolvedInput.Warnings.Count > 0 ? resolvedInput.Warnings : null;
        var inputProblems = resolvedInput.Problems.Count > 0 ? resolvedInput.Problems : null;
        // The mock answers by looking for words in the input, so it gets the input alone.
        var sentText = mode == "mock" ? request.ContextText : InputDescriber.Describe(profile, contextKind, request.ContextText);
        var timeoutMs = Math.Clamp(profile.TimeoutMs <= 0 ? 5000 : profile.TimeoutMs, 250, 30000);

        IReadOnlyList<DecisionAnswerDto> answers;
        long latencyMs;
        string? resolvedModel;
        int? partCount = null;

        async Task<DecisionBackendAskResult> AskAsync(string? askedModel)
        {
            var backend = mode == "mock" ? _mockBackend : _liveBackend;
            if (request.SplitAt is { } size && request.ContextText.Length > size)
            {
                var (result, parts) = await LongInput.AskAsync(backend, profile, contextKind, request.ContextText, mode != "mock", size, askedModel, cancellationToken);
                partCount = parts;
                return result;
            }

            return await backend.AskAsync(
                contextKind: contextKind,
                contextText: sentText,
                questions: profile.Questions,
                model: askedModel,
                timeoutMs: timeoutMs,
                purpose: profile.Purpose,
                cancellationToken: cancellationToken);
        }

        if (mode == "mock" && request.MockAnswers is { Count: > 0 })
        {
            var sw = Stopwatch.StartNew();
            answers = request.MockAnswers;
            sw.Stop();
            latencyMs = Math.Max(sw.ElapsedMilliseconds, 8);
            resolvedModel = string.IsNullOrWhiteSpace(model) ? "mock-fixture" : model;
        }
        else
        {
            try
            {
                var askResult = await AskAsync(model);

                answers = askResult.Answers;
                latencyMs = askResult.LatencyMs;
                resolvedModel = askResult.Model;
            }
            catch (DecisionBackendException ex)
            {
                var threshold = Math.Clamp(request.ThresholdOverride ?? profile.Threshold, 0.0, 1.0);
                var warnThreshold = Math.Max(0.0, Math.Round(threshold - profile.WarnBand, 4));
                return new DecisionExecutionResult
                {
                    ProfileKey = profileKey,
                    ProfileId = profile.Id,
                    ProfileHash = profileHash,
                    Mode = mode,
                    Model = model,
                    LatencyMs = 0,
                    Route = "error",
                    RouteLabel = "ERROR",
                    RouteColor = "danger",
                    AgentAction = AgentActions.Normalize(profile.OnErrorAction) ?? AgentActions.DefaultOnError,
                    PrimaryQuestion = profile.PrimaryQuestion,
                    Threshold = threshold,
                    WarnThreshold = warnThreshold,
                    Answers = [],
                    ErrorKind = ex.ErrorKind,
                    ErrorMessage = ex.Message,
                    RetryAfterMs = ex.RetryAfterMs,
                    ContextKind = contextKind,
                    InputWarnings = inputWarnings,
                    InputProblems = inputProblems
                };
            }
        }

        var inputValues = RouteEvaluator.ExtractInputValues(profile, contextKind, request.ContextText);
        var outcome = RouteEvaluator.Evaluate(profile, answers, request.ThresholdOverride, inputValues);
        DecisionEscalationInfo? escalation = null;

        if (profile.Escalation is { } rule
            && (rule.Condition.IsCompound || rule.Condition.IsLeaf)
            && RouteEvaluator.Matches(profile, rule.Condition, answers, request.ThresholdOverride, inputValues))
        {
            var escalationModel = string.IsNullOrWhiteSpace(rule.Model) ? model : rule.Model;
            escalation = new DecisionEscalationInfo
            {
                InitialModel = resolvedModel,
                InitialRoute = outcome.RouteId,
                InitialAnswers = answers.ToList(),
                InitialDecisionConfidence = outcome.DecisionConfidence,
                InitialLatencyMs = latencyMs,
                EscalationModel = escalationModel
            };

            try
            {
                IReadOnlyList<DecisionAnswerDto> secondAnswers;
                long secondLatency;
                string? secondModel;
                if (mode == "mock" && (request.MockEscalationAnswers is { Count: > 0 } || request.MockAnswers is { Count: > 0 }))
                {
                    // A fixed test case without its own escalation answers keeps its fixture: the mock heuristics
                    // would otherwise replace a deterministic answer with a guess and break the suite.
                    secondAnswers = request.MockEscalationAnswers is { Count: > 0 } ? request.MockEscalationAnswers : request.MockAnswers!;
                    secondLatency = 8;
                    secondModel = string.IsNullOrWhiteSpace(escalationModel) ? "mock-fixture" : escalationModel;
                }
                else
                {
                    var second = await AskAsync(escalationModel);
                    secondAnswers = second.Answers;
                    secondLatency = second.LatencyMs;
                    secondModel = second.Model;
                }

                answers = secondAnswers;
                latencyMs += secondLatency;
                resolvedModel = secondModel;
                escalation.Escalated = true;
                outcome = RouteEvaluator.Evaluate(profile, answers, request.ThresholdOverride, inputValues);
            }
            catch (DecisionBackendException ex)
            {
                // Keep the first answers: a failed second opinion must not turn a decision into an error.
                escalation.ErrorMessage = $"{ex.ErrorKind}: {ex.Message}";
            }
        }

        return new DecisionExecutionResult
        {
            ProfileKey = profileKey,
            ProfileId = profile.Id,
            ProfileHash = profileHash,
            Mode = mode,
            Model = resolvedModel,
            LatencyMs = latencyMs,
            Route = outcome.RouteId,
            RouteLabel = outcome.RouteLabel,
            RouteColor = outcome.RouteColor,
            RouteDescription = outcome.RouteDescription,
            AgentAction = outcome.AgentAction,
            PrimaryQuestion = outcome.PrimaryQuestion,
            PrimaryProbability = outcome.PrimaryProbability,
            Threshold = outcome.Threshold,
            WarnThreshold = outcome.WarnThreshold,
            Answers = answers.ToList(),
            DecisionConfidence = outcome.DecisionConfidence,
            InputValues = inputValues,
            Escalation = escalation,
            PartCount = partCount > 1 ? partCount : null,
            ContextKind = contextKind,
            InputWarnings = inputWarnings,
            InputProblems = inputProblems
        };
    }

    public async Task<DecisionBackendAskResult> ExecuteAdhocAsync(
        string contextKind,
        string contextText,
        IReadOnlyList<DecisionQuestionDef> questions,
        string mode = "live",
        string? model = null,
        int timeoutMs = 5000,
        CancellationToken cancellationToken = default)
    {
        var backend = string.Equals(mode, "mock", StringComparison.OrdinalIgnoreCase)
            ? _mockBackend
            : _liveBackend;

        return await backend.AskAsync(
            contextKind: string.IsNullOrWhiteSpace(contextKind) ? "text" : contextKind,
            contextText: contextText,
            questions: questions,
            model: model,
            timeoutMs: Math.Clamp(timeoutMs <= 0 ? 5000 : timeoutMs, 250, 30000),
            purpose: "decision-studio.adhoc",
            cancellationToken: cancellationToken);
    }

    public async Task<DecisionTestSuiteResult> RunTestSuiteAsync(
        string idOrKey,
        string mode = "mock",
        double? thresholdOverride = null,
        CancellationToken cancellationToken = default)
    {
        var doc = _store.GetProfile(idOrKey)
            ?? throw new FileNotFoundException($"Decision profile not found: {idOrKey}");

        return await RunTestSuiteForDraftAsync(
            doc.ProfileKey,
            doc.Profile,
            doc.TestSuite,
            mode,
            thresholdOverride,
            cancellationToken);
    }

    public async Task<DecisionTestSuiteResult> RunTestSuiteForDraftAsync(
        string profileKey,
        DecisionProfile profile,
        DecisionTestSuite testSuite,
        string mode = "mock",
        double? thresholdOverride = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveThreshold = Math.Clamp(thresholdOverride ?? profile.Threshold, 0.0, 1.0);
        var suiteResult = new DecisionTestSuiteResult
        {
            ProfileKey = profileKey,
            ProfileId = profile.Id,
            Mode = string.Equals(mode, "mock", StringComparison.OrdinalIgnoreCase) ? "mock" : "live",
            Threshold = effectiveThreshold
        };

        foreach (var tc in testSuite.Cases)
        {
            var exec = await ExecuteLoadedProfileAsync(
                profileKey,
                profile,
                new DecisionExecutionRequest
                {
                    ContextKind = tc.ContextKind,
                    ContextText = tc.ContextText,
                    Mode = suiteResult.Mode,
                    ThresholdOverride = thresholdOverride,
                    MockAnswers = tc.MockAnswers,
                    MockEscalationAnswers = tc.MockEscalationAnswers
                },
                cancellationToken);

            var caseResult = EvaluateTestCase(tc, exec);
            suiteResult.Cases.Add(caseResult);

            switch (caseResult.Status)
            {
                case "pass":
                    suiteResult.Passed++;
                    break;
                case "warn":
                    suiteResult.Warned++;
                    break;
                case "error":
                    suiteResult.Errors++;
                    break;
                default:
                    suiteResult.Failed++;
                    break;
            }
        }

        suiteResult.Calibration = BuildCalibration(profile, suiteResult.Cases);
        return suiteResult;
    }

    private static readonly double[] CalibrationTargets = [1.0, 0.95, 0.9];
    private const int MinCalibrationSample = 10;

    /// <summary>
    /// Sort cases by how sure the first model was and report the accuracy of automating only the top k.
    /// Escalated cases are ranked by their first answers, since that is what an escalation rule would read.
    /// </summary>
    public static DecisionCalibrationReport? BuildCalibration(DecisionProfile profile, IReadOnlyList<DecisionTestCaseResult> cases)
    {
        var samples = new List<(double Confidence, bool Correct)>();
        foreach (var c in cases)
        {
            if (c.Status == "error" || string.IsNullOrWhiteSpace(c.ExpectedRoute))
            {
                continue;
            }

            double? confidence = c.Execution.Escalation is { } esc
                ? esc.InitialDecisionConfidence ?? RouteEvaluator.Evaluate(profile, esc.InitialAnswers).DecisionConfidence
                : c.Execution.DecisionConfidence;
            if (confidence is null)
            {
                continue;
            }

            var correct = string.Equals(c.ActualRoute, c.ExpectedRoute, StringComparison.OrdinalIgnoreCase);
            samples.Add((confidence.Value, correct));
        }

        if (samples.Count == 0)
        {
            return null;
        }

        // Most confident first; among ties put wrong answers first so the curve never flatters the model.
        var ordered = samples.OrderByDescending(s => s.Confidence).ThenBy(s => s.Correct).ToList();
        var report = new DecisionCalibrationReport
        {
            SampleSize = ordered.Count,
            OverallAccuracy = Math.Round(ordered.Count(s => s.Correct) / (double)ordered.Count, 4)
        };

        var correctSoFar = 0;
        for (var k = 1; k <= ordered.Count; k++)
        {
            if (ordered[k - 1].Correct) correctSoFar++;
            // Only cut between distinct confidences: a cutoff cannot split cases with the same confidence.
            if (k < ordered.Count && Math.Abs(ordered[k].Confidence - ordered[k - 1].Confidence) < 1e-9)
            {
                continue;
            }

            report.Points.Add(new DecisionCalibrationPoint
            {
                Count = k,
                Coverage = Math.Round(k / (double)ordered.Count, 4),
                Accuracy = Math.Round(correctSoFar / (double)k, 4),
                Cutoff = Math.Round(ordered[k - 1].Confidence, 4)
            });
        }

        var at80 = report.Points.FirstOrDefault(p => p.Coverage >= 0.8 - 1e-9);
        report.AccuracyAtCoverage80 = at80?.Accuracy;

        foreach (var target in CalibrationTargets)
        {
            var best = report.Points.LastOrDefault(p => p.Accuracy + 1e-9 >= target);
            report.Recommendations.Add(best is null
                ? new DecisionCalibrationRecommendation { TargetAccuracy = target, Cutoff = null, Coverage = 0, Accuracy = 0 }
                : new DecisionCalibrationRecommendation
                {
                    TargetAccuracy = target,
                    Cutoff = best.Cutoff,
                    Coverage = best.Coverage,
                    Accuracy = best.Accuracy
                });
        }

        if (ordered.Count < MinCalibrationSample)
        {
            report.Note = $"Only {ordered.Count} cases: add at least {MinCalibrationSample} labelled cases before trusting a cutoff.";
        }

        return report;
    }

    public async Task<List<DecisionTestSuiteResult>> RunAllTestSuitesAsync(
        string mode = "mock",
        CancellationToken cancellationToken = default)
    {
        var results = new List<DecisionTestSuiteResult>();
        foreach (var doc in _store.ListAllProfiles())
        {
            if (doc.TestSuite.Cases.Count == 0)
            {
                continue;
            }

            results.Add(await RunTestSuiteAsync(doc.ProfileKey, mode, null, cancellationToken));
        }

        return results;
    }

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".pdb", ".bin", ".zip", ".7z", ".gz", ".tar",
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".bmp",
        ".pdf", ".docx", ".xlsx", ".pptx", ".mp3", ".mp4", ".wav", ".avi"
    };

    public async Task<FolderBatchResult> ExecuteFolderForDraftAsync(
        string profileKey,
        DecisionProfile profile,
        FolderBatchRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.FolderPath))
        {
            throw new ArgumentException("A folder path is required.");
        }

        var fullFolder = Path.GetFullPath(request.FolderPath.Trim().Trim('"'));
        if (!Directory.Exists(fullFolder))
        {
            throw new DirectoryNotFoundException($"Folder not found: {fullFolder}");
        }

        var patterns = (request.SearchPattern ?? "*")
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (patterns.Length == 0)
        {
            patterns = ["*"];
        }

        var searchOption = request.IncludeSubdirectories
            ? SearchOption.AllDirectories
            : SearchOption.TopDirectoryOnly;
        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = request.IncludeSubdirectories,
            MatchCasing = MatchCasing.CaseInsensitive
        };

        var matchedSet = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var pattern in patterns)
        {
            if (pattern.Any(c => c > 0x7F))
            {
                var normPattern = pattern.Normalize(NormalizationForm.FormC);
                foreach (var file in Directory.EnumerateFiles(fullFolder, "*", enumOptions))
                {
                    if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(normPattern, Path.GetFileName(file).Normalize(NormalizationForm.FormC), ignoreCase: true))
                    {
                        matchedSet.Add(file);
                    }
                }
            }
            else
            {
                foreach (var file in Directory.EnumerateFiles(fullFolder, pattern, enumOptions))
                {
                    matchedSet.Add(file);
                }
            }
        }

        var orderedFiles = matchedSet.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        var excludeTokens = MacMetadataFiles.MergeWithDefaults(request.ExcludePattern);
        var icloudSkipped = new List<string>();
        var minSizeBytes = request.MinSizeBytes is > 0 ? request.MinSizeBytes.Value : 0L;
        var maxSizeBytes = request.MaxSizeBytes is > 0 ? request.MaxSizeBytes.Value : 5L * 1024 * 1024;
        var modifiedCutoffUtc = request.ModifiedWithinHours is > 0
            ? DateTimeOffset.UtcNow.AddHours(-request.ModifiedWithinHours.Value)
            : (DateTimeOffset?)null;
        var contentKeyword = string.IsNullOrWhiteSpace(request.ContentContains) ? null : request.ContentContains.Trim();

        var maxFiles = Math.Clamp(request.MaxFiles <= 0 ? 50 : request.MaxFiles, 1, 200);
        var maxChars = Math.Clamp(request.MaxCharsPerFile <= 0 ? 32000 : request.MaxCharsPerFile, 500, 200000);
        var effectiveThreshold = Math.Clamp(request.ThresholdOverride ?? profile.Threshold, 0.0, 1.0);
        var normalizedMode = string.Equals(request.Mode, "live", StringComparison.OrdinalIgnoreCase) ? "live" : "mock";

        var batchResult = new FolderBatchResult
        {
            ProfileKey = profileKey,
            ProfileId = profile.Id,
            FolderPath = fullFolder,
            Mode = normalizedMode,
            DryRun = request.DryRun,
            Threshold = effectiveThreshold,
            TotalMatchedFiles = orderedFiles.Count
        };

        var eligibleCount = 0;
        foreach (var filePath in orderedFiles)
        {
            if (eligibleCount >= maxFiles)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var relPath = Path.GetRelativePath(fullFolder, filePath).Replace('\\', '/');
            var info = new FileInfo(filePath);
            var ext = info.Extension;
            var lastModUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);

            if (MatchesExclude(relPath, info.Name, excludeTokens))
            {
                if (MacMetadataFiles.IsICloudPlaceholder(info.Name))
                {
                    icloudSkipped.Add(relPath);
                }
                batchResult.FilteredOutCount++;
                continue;
            }

            if (info.Length < minSizeBytes)
            {
                batchResult.FilteredOutCount++;
                continue;
            }

            if (modifiedCutoffUtc.HasValue && lastModUtc < modifiedCutoffUtc.Value)
            {
                batchResult.FilteredOutCount++;
                continue;
            }

            if (BinaryExtensions.Contains(ext))
            {
                batchResult.SkippedCount++;
                batchResult.Items.Add(new FolderBatchItemResult
                {
                    RelativePath = relPath,
                    FullPath = filePath,
                    SizeBytes = info.Length,
                    LastModifiedUtc = lastModUtc,
                    Status = "skipped",
                    SkipReason = $"Skipped: binary file extension ({ext})"
                });
                continue;
            }

            if (info.Length > maxSizeBytes)
            {
                batchResult.SkippedCount++;
                batchResult.Items.Add(new FolderBatchItemResult
                {
                    RelativePath = relPath,
                    FullPath = filePath,
                    SizeBytes = info.Length,
                    LastModifiedUtc = lastModUtc,
                    Status = "skipped",
                    SkipReason = $"Skipped: {info.Length:N0} bytes exceeds the size limit of {maxSizeBytes:N0} bytes"
                });
                continue;
            }

            try
            {
                var probeLen = (int)Math.Min(4096, info.Length);
                if (probeLen > 0)
                {
                    var probe = new byte[probeLen];
                    await using var fs = File.OpenRead(filePath);
                    var read = await fs.ReadAsync(probe.AsMemory(0, probeLen), cancellationToken);
                    if (probe.AsSpan(0, read).IndexOf((byte)0) >= 0)
                    {
                        batchResult.SkippedCount++;
                        batchResult.Items.Add(new FolderBatchItemResult
                        {
                            RelativePath = relPath,
                            FullPath = filePath,
                            SizeBytes = info.Length,
                            LastModifiedUtc = lastModUtc,
                            Status = "skipped",
                            SkipReason = "Skipped: NUL byte detected (treated as binary)"
                        });
                        continue;
                    }
                }

                var rawText = TextFileCodec.Decode(await File.ReadAllBytesAsync(filePath, cancellationToken)).Text;
                if (contentKeyword is not null &&
                    !rawText.Contains(contentKeyword, StringComparison.OrdinalIgnoreCase))
                {
                    batchResult.FilteredOutCount++;
                    continue;
                }

                eligibleCount++;
                var truncated = false;
                if (rawText.Length > maxChars)
                {
                    rawText = rawText[..maxChars];
                    truncated = true;
                }

                var contextKind = string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase) ? "json" : "text";
                var preview = rawText.Length > 400 ? rawText[..400] : rawText;

                if (request.DryRun)
                {
                    batchResult.ProcessedCount++;
                    batchResult.Items.Add(new FolderBatchItemResult
                    {
                        RelativePath = relPath,
                        FullPath = filePath,
                        SizeBytes = info.Length,
                        LastModifiedUtc = lastModUtc,
                        ContextKind = contextKind,
                        ContextPreview = preview,
                        Status = "ready",
                        Truncated = truncated
                    });
                    continue;
                }

                var exec = await ExecuteLoadedProfileAsync(
                    profileKey,
                    profile,
                    new DecisionExecutionRequest
                    {
                        ContextKind = contextKind,
                        ContextText = rawText,
                        Mode = normalizedMode,
                        ThresholdOverride = request.ThresholdOverride
                    },
                    cancellationToken);

                if (!string.IsNullOrEmpty(exec.ErrorKind))
                {
                    batchResult.ErrorCount++;
                    batchResult.Items.Add(new FolderBatchItemResult
                    {
                        RelativePath = relPath,
                        FullPath = filePath,
                        SizeBytes = info.Length,
                        LastModifiedUtc = lastModUtc,
                        ContextKind = contextKind,
                        ContextPreview = preview,
                        Status = "error",
                        Truncated = truncated,
                        SkipReason = $"{exec.ErrorKind}: {exec.ErrorMessage}",
                        Execution = exec
                    });
                }
                else
                {
                    batchResult.ProcessedCount++;
                    batchResult.RouteCounts[exec.Route] = batchResult.RouteCounts.GetValueOrDefault(exec.Route) + 1;
                    batchResult.Items.Add(new FolderBatchItemResult
                    {
                        RelativePath = relPath,
                        FullPath = filePath,
                        SizeBytes = info.Length,
                        LastModifiedUtc = lastModUtc,
                        ContextKind = contextKind,
                        ContextPreview = preview,
                        Status = "ok",
                        Truncated = truncated,
                        Execution = exec
                    });
                }
            }
            catch (Exception ex)
            {
                batchResult.ErrorCount++;
                batchResult.Items.Add(new FolderBatchItemResult
                {
                    RelativePath = relPath,
                    FullPath = filePath,
                    SizeBytes = info.Length,
                    LastModifiedUtc = lastModUtc,
                    Status = "error",
                    SkipReason = ex.Message
                });
            }
        }

        if (icloudSkipped.Count > 0)
        {
            batchResult.Warnings = [MacMetadataFiles.FormatICloudWarning(icloudSkipped)];
        }
        else
        {
            // Also detect undownloaded iCloud placeholders (dot-prefixed hidden files on macOS) when SearchPattern did not match *.icloud.
            var extraPlaceholders = new List<string>();
            var icloudEnumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = request.IncludeSubdirectories,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.System
            };
            foreach (var file in Directory.EnumerateFiles(fullFolder, "*", icloudEnumOptions))
            {
                var name = Path.GetFileName(file);
                if (MacMetadataFiles.IsICloudPlaceholder(name))
                {
                    extraPlaceholders.Add(Path.GetRelativePath(fullFolder, file).Replace('\\', '/'));
                }
            }
            if (extraPlaceholders.Count > 0)
            {
                batchResult.Warnings = [MacMetadataFiles.FormatICloudWarning(extraPlaceholders)];
            }
        }

        return batchResult;
    }

    private static bool MatchesExclude(string relativePath, string fileName, string[] excludeTokens)
    {
        if (excludeTokens.Length == 0)
        {
            return false;
        }

        var normFileName = fileName.Normalize(NormalizationForm.FormC);
        var normRelPath = relativePath.Normalize(NormalizationForm.FormC);
        var segments = normRelPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in excludeTokens)
        {
            var normToken = token.Normalize(NormalizationForm.FormC);
            if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(normToken, normFileName, ignoreCase: true) ||
                System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(normToken, normRelPath, ignoreCase: true))
            {
                return true;
            }

            if (segments.Any(seg => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(normToken, seg, ignoreCase: true)))
            {
                return true;
            }
        }

        return false;
    }

    public static DecisionTestCaseResult EvaluateTestCase(DecisionTestCase tc, DecisionExecutionResult exec)
    {
        if (!string.IsNullOrEmpty(exec.ErrorKind))
        {
            return new DecisionTestCaseResult
            {
                CaseId = tc.Id,
                CaseName = tc.Name,
                ExpectedRoute = tc.ExpectedRoute,
                ActualRoute = exec.Route,
                Status = "error",
                Message = $"{exec.ErrorKind}: {exec.ErrorMessage}",
                Execution = exec
            };
        }

        var routeMatched = string.Equals(exec.Route, tc.ExpectedRoute, StringComparison.OrdinalIgnoreCase);
        if (!routeMatched)
        {
            return new DecisionTestCaseResult
            {
                CaseId = tc.Id,
                CaseName = tc.Name,
                ExpectedRoute = tc.ExpectedRoute,
                ActualRoute = exec.Route,
                Status = "fail",
                Message = $"Expected route '{tc.ExpectedRoute}', got '{exec.Route}' (p={exec.PrimaryProbability?.ToString("0.00", CultureInfo.InvariantCulture) ?? "n/a"}).",
                Execution = exec
            };
        }

        if (tc.MinProbability.HasValue && (!exec.PrimaryProbability.HasValue || exec.PrimaryProbability.Value < tc.MinProbability.Value))
        {
            return new DecisionTestCaseResult
            {
                CaseId = tc.Id,
                CaseName = tc.Name,
                ExpectedRoute = tc.ExpectedRoute,
                ActualRoute = exec.Route,
                Status = "fail",
                Message = FormattableString.Invariant($"Probability {exec.PrimaryProbability?.ToString("0.00", CultureInfo.InvariantCulture) ?? "n/a"} < min {tc.MinProbability.Value:0.00}."),
                Execution = exec
            };
        }

        if (tc.MaxProbability.HasValue && (!exec.PrimaryProbability.HasValue || exec.PrimaryProbability.Value > tc.MaxProbability.Value))
        {
            return new DecisionTestCaseResult
            {
                CaseId = tc.Id,
                CaseName = tc.Name,
                ExpectedRoute = tc.ExpectedRoute,
                ActualRoute = exec.Route,
                Status = "fail",
                Message = FormattableString.Invariant($"Probability {exec.PrimaryProbability?.ToString("0.00", CultureInfo.InvariantCulture) ?? "n/a"} > max {tc.MaxProbability.Value:0.00}."),
                Execution = exec
            };
        }

        if (exec.PrimaryProbability.HasValue &&
            (Math.Abs(exec.PrimaryProbability.Value - exec.Threshold) <= BoundaryWarnMargin ||
             Math.Abs(exec.PrimaryProbability.Value - exec.WarnThreshold) <= BoundaryWarnMargin))
        {
            return new DecisionTestCaseResult
            {
                CaseId = tc.Id,
                CaseName = tc.Name,
                ExpectedRoute = tc.ExpectedRoute,
                ActualRoute = exec.Route,
                Status = "warn",
                Message = FormattableString.Invariant($"Matched '{exec.Route}', but p={exec.PrimaryProbability.Value:0.00} is within ±{BoundaryWarnMargin:0.00} of gate boundary."),
                Execution = exec
            };
        }

        return new DecisionTestCaseResult
        {
            CaseId = tc.Id,
            CaseName = tc.Name,
            ExpectedRoute = tc.ExpectedRoute,
            ActualRoute = exec.Route,
            Status = "pass",
            Message = $"Matched '{exec.Route}' (p={exec.PrimaryProbability?.ToString("0.00", CultureInfo.InvariantCulture) ?? "n/a"}).",
            Execution = exec
        };
    }
}
