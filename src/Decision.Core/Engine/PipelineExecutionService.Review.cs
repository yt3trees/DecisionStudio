using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Decision.Core.Models;
using Decision.Core.Storage;

namespace Decision.Core.Engine;

/// <summary>The item is being handled, or was already handled, by someone else.</summary>
public sealed class ReviewConflictException(string message) : Exception(message);

/// <summary>The inbox: what a run leaves for a person, and how the pipeline continues once the person decided.</summary>
public sealed partial class PipelineExecutionService
{
    public ReviewStore Reviews { get; }

    public DefinitionVersionStore Versions { get; }

    /// <summary>False for portable bundles, whose recipients have no inbox to look at.</summary>
    public bool ReviewsEnabled { get; set; } = true;

    /// <summary>Records which definition versions judged the run and puts what needs a person into the inbox.</summary>
    private void FinishRun(
        PipelineRunResult result,
        PipelineDefinition pipeline,
        PipelineRunRequest request,
        IReadOnlyDictionary<string, DecisionProfile> profiles,
        IReadOnlyList<string>? branchIds = null)
    {
        try
        {
            // The definition as authored: an engine picked for this run only is not a new version.
            var stored = string.IsNullOrWhiteSpace(result.PipelineKey) ? null : _pipelineStore.GetPipeline(result.PipelineKey);
            var authored = request.Pipeline ?? stored?.Pipeline ?? pipeline;
            result.PipelineHash = Versions.Capture(stored?.PipelineKey ?? result.PipelineKey, authored,
                stored is not null && DefinitionVersionStore.HashOf(stored.Pipeline) == DefinitionVersionStore.HashOf(authored)
                    ? DefinitionVersionStore.SourceExternal : DefinitionVersionStore.SourceDraft);

            var used = new Dictionary<string, DecisionProfile>(profiles, StringComparer.OrdinalIgnoreCase);
            foreach (var key in result.Records.SelectMany(r => r.ChainedResults).Select(c => c.TargetProfileKey).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!used.ContainsKey(key) && _profileStore.GetProfile(key) is { } doc) used[key] = doc.Profile;
            }
            result.ProfileHashes = [];
            foreach (var (key, profile) in used)
            {
                var saved = _profileStore.GetProfile(key);
                result.ProfileHashes[key] = Versions.Capture(key, profile,
                    saved is not null && DefinitionVersionStore.HashOf(saved.Profile) == DefinitionVersionStore.HashOf(profile)
                        ? DefinitionVersionStore.SourceExternal : DefinitionVersionStore.SourceDraft);
            }

            if (ReviewsEnabled && !result.DryRun && !request.Trial)
            {
                Reviews.Add(BuildReviewBatch(result, pipeline, request.ThresholdOverride, used, branchIds));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            result.Logs.Add(Log("warn", "review", $"The review inbox could not be updated: {ex.Message}"));
        }
    }

    private ReviewBatch BuildReviewBatch(
        PipelineRunResult result,
        PipelineDefinition pipeline,
        double? thresholdOverride,
        IReadOnlyDictionary<string, DecisionProfile> profiles,
        IReadOnlyList<string>? branchIds)
    {
        var snapshot = PipelineStore.CloneDefinition(pipeline);
        snapshot.Env = PipelineEnvHelper.SanitizeForStorage(snapshot.Env);
        for (var i = 0; branchIds is not null && i < branchIds.Count && i < (snapshot.Branches?.Count ?? 0); i++)
        {
            // Branches without an id get one at run time; the records refer to that one.
            if (!string.IsNullOrEmpty(branchIds[i])) snapshot.Branches![i].Id = branchIds[i];
        }

        var batch = new ReviewBatch
        {
            RunId = result.RunId,
            Timestamp = result.Timestamp,
            PipelineKey = result.PipelineKey,
            PipelineName = result.PipelineName,
            PipelineHash = result.PipelineHash,
            Mode = result.Mode,
            ThresholdOverride = thresholdOverride,
            Pipeline = snapshot
        };
        var indexes = new Dictionary<PipelineRecordResult, int>(ReferenceEqualityComparer.Instance);
        int IndexOf(PipelineRecordResult record)
        {
            if (indexes.TryGetValue(record, out var index)) return index;
            batch.Records.Add(record);
            return indexes[record] = batch.Records.Count - 1;
        }

        foreach (var record in result.Records)
        {
            if (NewReviewItem(batch, record, profiles) is { } item)
            {
                item.RecordIndex = IndexOf(record);
                item.Id = $"r{item.RecordIndex + 1}";
                batch.Items.Add(item);
            }
        }

        foreach (var pending in result.PostActionResults.Where(p => p.Status == "pending_approval"))
        {
            var ids = pending.TargetRecordIds.ToHashSet(StringComparer.Ordinal);
            var records = result.Records.Where(r => ids.Contains(r.RecordId)
                && (pending.BranchId is null || string.Equals(pending.BranchId, r.BranchId, StringComparison.OrdinalIgnoreCase)));
            AddApproval(batch, pending, records.Select(IndexOf).ToList(), fromReview: false);
        }
        return batch;
    }

    /// <summary>
    /// The review item for a record whose last successful judgement asks for a person, or null. The route's agentAction
    /// decides; a profile that sets none falls back to its warn-band route, like the labelling view does.
    /// </summary>
    private static ReviewItem? NewReviewItem(ReviewBatch batch, PipelineRecordResult record, IReadOnlyDictionary<string, DecisionProfile> profiles)
    {
        var chained = record.ChainedResults.LastOrDefault(c => string.IsNullOrEmpty(c.Execution.ErrorKind));
        var execution = chained?.Execution ?? record.Execution;
        if (execution is null || !string.IsNullOrEmpty(execution.ErrorKind)) return null;
        var profileKey = chained?.TargetProfileKey ?? record.ProfileKey ?? execution.ProfileKey;
        if (!profiles.TryGetValue(profileKey, out var profile)) return null;

        var route = profile.Routes.FirstOrDefault(r => string.Equals(r.Id, execution.Route, StringComparison.OrdinalIgnoreCase));
        if (route is null) return null;
        if (!AsksPerson(profile, route)) return null;

        var actions = ActionsAt(batch.Pipeline, record.BranchId, chained?.ActionId);
        return new ReviewItem
        {
            BranchId = record.BranchId,
            ParentActionId = chained?.ActionId,
            ProfileKey = profileKey,
            ProfileName = string.IsNullOrWhiteSpace(profile.Name) ? profileKey : profile.Name,
            ProfileHash = execution.ProfileHash,
            Fingerprint = Fingerprint([record.BranchId, chained?.ActionId, execution.ProfileHash, record.Source, record.ContextText, execution.Route]),
            AiRoute = route.Id,
            AiRouteLabel = string.IsNullOrWhiteSpace(route.Label) ? route.Id : route.Label,
            Routes = profile.Routes.Select(r => new ReviewRouteOption
            {
                Id = r.Id,
                Label = string.IsNullOrWhiteSpace(r.Label) ? r.Id : r.Label,
                Color = r.Color,
                Description = string.IsNullOrWhiteSpace(r.Description) ? null : r.Description,
                Actions = RouteActions(actions, r.Id).Select(a => new ReviewActionInfo
                {
                    Id = a.Id,
                    ActionType = a.ActionType,
                    Description = string.IsNullOrWhiteSpace(a.Description) ? null : a.Description,
                    NeedsApproval = a.RequireConfirmation && IsConfirmable(a)
                }).ToList()
            }).ToList()
        };
    }

    private static bool AsksPerson(DecisionProfile profile, DecisionRouteDef route) =>
        profile.Routes.Any(r => AgentActions.Normalize(r.AgentAction) is not null)
            ? AgentActions.Normalize(route.AgentAction) == AgentActions.AskHuman
            : ReferenceEquals(profile.Routes.FirstOrDefault(r => UsesWarnBand(r.Condition)), route);

    /// <summary>The same rule as the inbox, for counting what a person looks at.</summary>
    private static bool WaitsForPerson(PipelineRecordResult record, IReadOnlyDictionary<string, DecisionProfile> profiles)
    {
        var chained = record.ChainedResults.LastOrDefault(c => string.IsNullOrEmpty(c.Execution.ErrorKind));
        var execution = chained?.Execution ?? record.Execution;
        if (execution is null || !string.IsNullOrEmpty(execution.ErrorKind)) return false;
        return profiles.TryGetValue(chained?.TargetProfileKey ?? record.ProfileKey ?? execution.ProfileKey, out var profile)
            && profile.Routes.FirstOrDefault(r => string.Equals(r.Id, execution.Route, StringComparison.OrdinalIgnoreCase)) is { } route
            && AsksPerson(profile, route);
    }

    private static bool UsesWarnBand(DecisionRouteCondition? condition) => condition is not null
        && (condition.UseProfileWarnThreshold || (condition.All ?? []).Concat(condition.Any ?? []).Any(UsesWarnBand));

    private static bool IsConfirmable(PipelinePostActionDef action) =>
        (action.ActionType ?? string.Empty).Trim().ToLowerInvariant() is "script" or "agent" or "connector";

    private static string Fingerprint(IEnumerable<string?> parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(parts))))[..24];

    private static void AddApproval(ReviewBatch batch, PipelinePostActionRunResult pending, List<int> recordIndexes, bool fromReview) =>
        batch.Approvals.Add(new ReviewApproval
        {
            Id = $"a{batch.Approvals.Count + 1}",
            ActionId = pending.ActionId,
            BranchId = pending.BranchId,
            ActionType = pending.ActionType,
            Description = pending.Description,
            RouteId = string.Equals(pending.Trigger, "complete", StringComparison.OrdinalIgnoreCase) ? null : pending.RouteId,
            RecordIndexes = recordIndexes,
            ScriptPreview = pending.ScriptPreview,
            FromReview = fromReview,
            Fingerprint = Fingerprint(new[] { pending.ActionId, pending.BranchId, pending.ScriptPreview }
                .Concat(recordIndexes.SelectMany(i => new[] { batch.Records[i].Source, batch.Records[i].ContextText })))
        });

    /// <summary>The post-actions that hang below the main judgement (or a branch), or below one chained profile step.</summary>
    private static IReadOnlyList<PipelinePostActionDef> ActionsAt(PipelineDefinition pipeline, string? branchId, string? parentActionId)
    {
        var roots = RootActions(pipeline, branchId);
        return string.IsNullOrWhiteSpace(parentActionId) ? roots : FindAction(roots, parentActionId).Action?.PostActions ?? [];
    }

    private static IReadOnlyList<PipelinePostActionDef> RootActions(PipelineDefinition pipeline, string? branchId) =>
        string.IsNullOrWhiteSpace(branchId)
            ? pipeline.PostActions ?? []
            : pipeline.Branches?.FirstOrDefault(b => string.Equals(b.Id, branchId, StringComparison.OrdinalIgnoreCase))?.PostActions ?? [];

    private static (PipelinePostActionDef? Action, string? ParentId) FindAction(
        IEnumerable<PipelinePostActionDef> actions, string actionId, string? parentId = null)
    {
        foreach (var action in actions)
        {
            if (string.Equals(action.Id, actionId, StringComparison.OrdinalIgnoreCase)) return (action, parentId);
            var nested = FindAction(action.PostActions ?? [], actionId, action.Id);
            if (nested.Action is not null) return nested;
        }
        return (null, null);
    }

    private static IEnumerable<PipelinePostActionDef> RouteActions(IEnumerable<PipelinePostActionDef> actions, string route) =>
        actions.Where(a => a.Enabled
            && !string.Equals(a.ActionType, "none", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(a.Trigger, "complete", StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.RouteId, route, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Settles one record. Keeping the AI's route runs nothing, because its steps ran with the pipeline. A changed route
    /// starts that route's steps for this record only; a step that needs confirmation becomes an approval in the inbox.
    /// </summary>
    public async Task<ReviewBatch> ResolveReviewAsync(ReviewResolveRequest request, CancellationToken cancellationToken = default)
    {
        var comment = string.IsNullOrWhiteSpace(request.Comment) ? null : request.Comment.Trim();
        var batch = Reviews.Update(request.RunId, current =>
        {
            var item = current.Items.FirstOrDefault(i => i.Id == request.ItemId)
                ?? throw new FileNotFoundException($"Review item not found: {request.ItemId}");
            if (!ReviewStatus.CanClaim(item.Status)) throw new ReviewConflictException($"This item is already {item.Status}.");
            var chosen = string.IsNullOrWhiteSpace(request.Route) ? item.AiRoute : request.Route.Trim();
            var option = item.Routes.FirstOrDefault(r => string.Equals(r.Id, chosen, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Unknown route: {chosen}");
            // A retry continues the decision that already started; steps of another route may have run.
            if (item.Status == ReviewStatus.Failed && item.FinalRoute is { } earlier
                && !string.Equals(earlier, item.AiRoute, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(earlier, option.Id, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Steps of route '{earlier}' may already have run for this record. Retry with the same route.");
            }

            item.Status = ReviewStatus.Processing;
            item.FinalRoute = option.Id;
            item.Comment = comment;
            item.ErrorMessage = null;
            current.Records[item.RecordIndex].Review = new PipelineRecordReview
            {
                ParentActionId = item.ParentActionId,
                Route = option.Id,
                RouteLabel = option.Label,
                Comment = comment,
                ReviewedAt = DateTimeOffset.Now
            };
            return current;
        }) ?? throw new FileNotFoundException($"Review batch not found: {request.RunId}");

        var claimed = batch.Items.First(i => i.Id == request.ItemId);
        var record = batch.Records[claimed.RecordIndex];
        var before = new Dictionary<int, RecordSnapshot> { [claimed.RecordIndex] = SnapshotRecord(record) };
        var results = new List<PipelinePostActionRunResult>();
        string? error = null;
        if (!string.Equals(claimed.FinalRoute, claimed.AiRoute, StringComparison.OrdinalIgnoreCase))
        {
            var done = claimed.ActionResults.Where(r => r.Status is "ok" or "pending_approval").Select(r => r.ActionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var actions = RouteActions(ActionsAt(batch.Pipeline, claimed.BranchId, claimed.ParentActionId), claimed.FinalRoute!)
                .Where(a => !done.Contains(a.Id)).ToList();
            error = await RunForReviewAsync(batch, async logs => await RunPostActionTreeAsync(
                actions, [record], claimed.ParentActionId, batch.Mode, batch.ThresholdOverride,
                allowAutoScripts: false, approvedSet: [], VisitedProfiles(batch, record), chainDepth: record.ChainedResults.Count + 1,
                logs, results, cancellationToken, PipelineConcurrency.Resolve(batch.Pipeline.Concurrency), claimed.BranchId));
        }

        return CompleteReview(batch, [claimed.RecordIndex], results, error, fromReview: true, current =>
        {
            var item = current.Items.First(i => i.Id == request.ItemId);
            item.ActionResults.RemoveAll(old => results.Any(r => r.ActionId == old.ActionId));
            item.ActionResults.AddRange(results);
            item.ErrorMessage = error ?? results.FirstOrDefault(r => r.Status == "error")?.ErrorMessage;
            item.Status = error is not null || results.Any(r => r.Status == "error") ? ReviewStatus.Failed : ReviewStatus.Resolved;
            item.ResolvedAt = DateTimeOffset.Now;
        }, before: before);
    }

    /// <summary>Runs or rejects one waiting step, using the pipeline as it was when the run queued it.</summary>
    public async Task<ReviewBatch> ApproveReviewActionAsync(ReviewApproveRequest request, CancellationToken cancellationToken = default)
    {
        string? conflict = null;
        PipelinePostActionDef? action = null;
        List<int> targets = [];
        var batch = Reviews.Update(request.RunId, current =>
        {
            var approval = current.Approvals.FirstOrDefault(a => a.Id == request.ApprovalId)
                ?? throw new FileNotFoundException($"Approval not found: {request.ApprovalId}");
            if (!ReviewStatus.CanClaim(approval.Status)) throw new ReviewConflictException($"This step is already {approval.Status}.");
            var comment = string.IsNullOrWhiteSpace(request.Comment) ? null : request.Comment.Trim();
            if (!request.Approve)
            {
                approval.Status = ReviewStatus.Rejected;
                approval.Comment = comment;
                approval.ResolvedAt = DateTimeOffset.Now;
                return current;
            }

            // The copy that runs is separate from the stored snapshot, which must keep its scriptFile reference.
            var found = FindAction(RootActions(PipelineStore.CloneDefinition(current.Pipeline), approval.BranchId), approval.ActionId);
            action = found.Action ?? throw new FileNotFoundException($"Post-action not found in the saved pipeline: {approval.ActionId}");
            if (string.Equals(action.ActionType, "script", StringComparison.OrdinalIgnoreCase))
            {
                // A script kept in its own file may have changed since the run. Run exactly the text the person saw.
                // After a conflict refreshes ScriptPreview, omitting ScriptPreview must not bypass confirmation.
                var text = ResolveScriptText(action.Script, action.ScriptFile);
                var seen = approval.ScriptPreviewChanged
                    ? request.ScriptPreview
                    : (request.ScriptPreview ?? approval.ScriptPreview);
                if (seen is null || !string.Equals(text, seen, StringComparison.Ordinal))
                {
                    approval.ScriptPreview = text;
                    approval.ScriptPreviewChanged = true;
                    conflict = "The script changed after this run. Check the new content and approve again.";
                    return current;
                }
                approval.ScriptPreviewChanged = false;
                action.Script = text;
                action.ScriptFile = null;
            }
            else if (string.Equals(action.ActionType, "connector", StringComparison.OrdinalIgnoreCase))
            {
                var seen = approval.ScriptPreviewChanged
                    ? request.ScriptPreview
                    : (request.ScriptPreview ?? approval.ScriptPreview);
                if (ChangedConnectorPreview(action, seen, approval.RecordIndexes.Select(i => current.Records[i]).ToList()) is { } changed)
                {
                    approval.ScriptPreview = changed;
                    approval.ScriptPreviewChanged = true;
                    conflict = "The connector's script changed after this run. Check the new content and approve again.";
                    return current;
                }
                approval.ScriptPreviewChanged = false;
            }

            targets = approval.RecordIndexes.Where(i => !WasRerouted(current, i, found.ParentId, approval.RouteId)).ToList();
            approval.Comment = comment;
            approval.ErrorMessage = null;
            if (targets.Count == 0)
            {
                approval.Status = ReviewStatus.Rejected;
                approval.ErrorMessage = "Every record was moved to another route.";
                approval.ResolvedAt = DateTimeOffset.Now;
                return current;
            }
            approval.Status = ReviewStatus.Processing;
            return current;
        }) ?? throw new FileNotFoundException($"Review batch not found: {request.RunId}");

        if (conflict is not null) throw new ReviewConflictException(conflict);
        var claimed = batch.Approvals.First(a => a.Id == request.ApprovalId);
        if (claimed.Status != ReviewStatus.Processing)
        {
            UpdateSavedRun(batch, [], [RejectedResult(claimed)]);
            return batch;
        }

        var records = targets.Select(i => batch.Records[i]).ToList();
        var before = targets.ToDictionary(i => i, i => SnapshotRecord(batch.Records[i]));
        var results = new List<PipelinePostActionRunResult>();
        var error = await RunForReviewAsync(batch, async logs => results.Add(await RunSinglePostActionInternalAsync(
            action!, records, batch.Mode, batch.ThresholdOverride, allowUnconfirmedScript: true, VisitedProfiles(batch, records[0]),
            chainDepth: records[0].ChainedResults.Count + 1, logs, cancellationToken,
            PipelineConcurrency.Resolve(batch.Pipeline.Concurrency), claimed.BranchId)));

        return CompleteReview(batch, targets, results, error, claimed.FromReview, current =>
        {
            var approval = current.Approvals.First(a => a.Id == request.ApprovalId);
            approval.ActionResults = [.. results];
            approval.ErrorMessage = error ?? results.FirstOrDefault(r => r.Status == "error")?.ErrorMessage;
            approval.Status = error is not null || results.Any(r => r.Status == "error") ? ReviewStatus.Failed : ReviewStatus.Resolved;
            approval.ResolvedAt = DateTimeOffset.Now;
        }, before: before);
    }

    /// <summary>Marks an item left in "processing" by a crash as failed, so a person can decide whether to run it again.</summary>
    /// <summary>
    /// Takes entries out of the inbox without a decision, or puts withdrawn ones back. No step runs either way, and
    /// nothing that is running or already decided is touched.
    /// </summary>
    public ReviewWithdrawResult WithdrawReviews(ReviewWithdrawRequest request, bool restore = false)
    {
        var result = new ReviewWithdrawResult();
        foreach (var run in request.Entries.DistinctBy(e => (e.RunId, e.Id)).GroupBy(e => e.RunId))
        {
            var ids = run.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            var changed = Reviews.Update(run.Key, current =>
            {
                var count = 0;
                foreach (var item in current.Items.Where(i => ids.Contains(i.Id)))
                {
                    if (restore ? item.Status != ReviewStatus.Withdrawn : !ReviewStatus.CanClaim(item.Status)) continue;
                    (item.Status, item.WithdrawnFrom) = restore ? (item.WithdrawnFrom ?? ReviewStatus.Pending, null) : (ReviewStatus.Withdrawn, item.Status);
                    item.ResolvedAt = restore ? null : DateTimeOffset.Now;
                    count++;
                }
                foreach (var approval in current.Approvals.Where(a => ids.Contains(a.Id)))
                {
                    if (restore ? approval.Status != ReviewStatus.Withdrawn : !ReviewStatus.CanClaim(approval.Status)) continue;
                    (approval.Status, approval.WithdrawnFrom) = restore ? (approval.WithdrawnFrom ?? ReviewStatus.Pending, null) : (ReviewStatus.Withdrawn, approval.Status);
                    approval.ResolvedAt = restore ? null : DateTimeOffset.Now;
                    count++;
                }
                return count;
            });
            result.Done += changed;
            result.Skipped += ids.Count - changed;
        }
        return result;
    }

    public ReviewBatch ResetReview(ReviewResetRequest request) =>
        Reviews.Update(request.RunId, current =>
        {
            const string note = "Interrupted. Some steps may already have run.";
            if (current.Items.FirstOrDefault(i => i.Id == request.Id) is { Status: ReviewStatus.Processing } item)
            {
                item.Status = ReviewStatus.Failed;
                item.ErrorMessage = note;
            }
            else if (current.Approvals.FirstOrDefault(a => a.Id == request.Id) is { Status: ReviewStatus.Processing } approval)
            {
                approval.Status = ReviewStatus.Failed;
                approval.ErrorMessage = note;
            }
            else
            {
                throw new ReviewConflictException("This item is not being processed.");
            }
            return current;
        }) ?? throw new FileNotFoundException($"Review batch not found: {request.RunId}");

    /// <summary>
    /// The results drawer runs a waiting step itself. Claims the matching approval first so the inbox cannot run it too.
    /// Returns the approval's id, or null when the inbox has nothing waiting for this step.
    /// </summary>
    private string? ClaimApprovalFromRun(PipelinePostActionExecuteRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RunId)) return null;
        return Reviews.Update(request.RunId, current =>
        {
            var approval = current.Approvals.LastOrDefault(a => !a.FromReview
                && string.Equals(a.ActionId, request.Action.Id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.BranchId ?? string.Empty, request.BranchId ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            if (approval is null) return null;
            if (request.ApprovesPending && approval.Status is (ReviewStatus.Resolved or ReviewStatus.Rejected or ReviewStatus.Withdrawn))
            {
                throw new ReviewConflictException($"This step is already {approval.Status}. Reload the run to see what happened.");
            }
            if (!ReviewStatus.IsOpen(approval.Status)) return null;
            if (approval.Status == ReviewStatus.Processing) throw new ReviewConflictException("This step is already running from the review inbox.");
            approval.Status = ReviewStatus.Processing;
            return approval.Id;
        });
    }

    /// <summary>
    /// The drawer sends the records it shows, which may be older than a decision made in the inbox. The stored decision wins.
    /// </summary>
    private void ApplyStoredReviews(PipelinePostActionExecuteRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RunId) || Reviews.Get(request.RunId) is not { } batch) return;
        var decided = batch.Records.Where(r => r.Review is not null).ToLookup(r => (r.RecordId, r.Index));
        foreach (var record in request.Records)
        {
            if (decided[(record.RecordId, record.Index)].FirstOrDefault()?.Review is { } review) record.Review = review;
        }
    }

    /// <summary>The route that counts for steps at this level: the person's decision, else the AI's route.</summary>
    private static string? RouteAt(PipelineRecordResult record, string? parentActionId, string? aiRoute) =>
        record.Review is { } review && string.Equals(review.ParentActionId ?? string.Empty, parentActionId ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            ? review.Route : aiRoute;

    private void CompleteApprovalFromRun(string runId, string approvalId, IReadOnlyCollection<PipelineRecordResult> ran,
        List<PipelinePostActionRunResult> results, string? error,
        IReadOnlyDictionary<(string RecordId, int Index), RecordSnapshot>? beforeByKey = null)
    {
        if (Reviews.Get(runId) is not { } batch) return;
        var byKey = ran.ToLookup(r => (r.RecordId, r.Index));
        var indexes = batch.Approvals.First(a => a.Id == approvalId).RecordIndexes
            .Where(i => byKey.Contains((batch.Records[i].RecordId, batch.Records[i].Index))).ToList();
        var updatedRecords = new Dictionary<int, PipelineRecordResult>();
        Dictionary<int, RecordSnapshot>? before = beforeByKey is null ? null : new Dictionary<int, RecordSnapshot>();
        foreach (var i in indexes)
        {
            var key = (batch.Records[i].RecordId, batch.Records[i].Index);
            var updated = byKey[key].First();
            updatedRecords[i] = updated;
            if (before is not null && beforeByKey!.TryGetValue(key, out var snap)) before[i] = snap;
        }
        CompleteReview(batch, indexes, results, error, fromReview: false, current =>
        {
            var approval = current.Approvals.First(a => a.Id == approvalId);
            var left = approval.RecordIndexes.Except(indexes).ToList();
            var failed = error is not null || results.Any(r => r.Status == "error");
            approval.ActionResults.AddRange(results);
            approval.ErrorMessage = error ?? results.FirstOrDefault(r => r.Status == "error")?.ErrorMessage;
            approval.ResolvedAt = DateTimeOffset.Now;
            // The person may have run the step for some of the records only.
            if (!failed && left.Count > 0) approval.RecordIndexes = left;
            approval.Status = failed ? ReviewStatus.Failed : left.Count > 0 ? ReviewStatus.Pending : ReviewStatus.Resolved;
        }, updateRun: false, before: before, updatedRecords: updatedRecords);
    }

    /// <summary>A person moved the record to a route other than the one this step belongs to.</summary>
    private static bool WasRerouted(ReviewBatch batch, int recordIndex, string? parentActionId, string? routeId) =>
        routeId is not null && batch.Items.Any(i => i.RecordIndex == recordIndex
            && string.Equals(i.ParentActionId ?? string.Empty, parentActionId ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            && i.FinalRoute is { } final && !string.Equals(final, routeId, StringComparison.OrdinalIgnoreCase));

    private static HashSet<string> VisitedProfiles(ReviewBatch batch, PipelineRecordResult record)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if ((record.ProfileKey ?? record.Execution?.ProfileKey ?? batch.Pipeline.ProfileKey) is { Length: > 0 } main) visited.Add(main);
        foreach (var chained in record.ChainedResults) visited.Add(chained.TargetProfileKey);
        return visited;
    }

    private async Task<string?> RunForReviewAsync(ReviewBatch batch, Func<List<PipelineLogEntry>, Task> run)
    {
        var previous = ActiveScriptEnv.Value;
        Interlocked.Increment(ref _activeRuns);
        try
        {
            ActiveScriptEnv.Value = ResolveScriptEnvironment(batch.Pipeline.Env, batch.PipelineKey);
            await run([]);
            return null;
        }
        catch (Exception ex)
        {
            // Stored on the item: once a step has started, the inbox must show what became of it.
            return ex.Message;
        }
        finally
        {
            ActiveScriptEnv.Value = previous;
            Interlocked.Decrement(ref _activeRuns);
        }
    }

    private sealed record RecordSnapshot(Dictionary<string, string> Fields, int ChainedCount);

    private static RecordSnapshot SnapshotRecord(PipelineRecordResult record)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in record.Fields)
        {
            fields[key] = SerializeFieldValue(value);
        }

        return new RecordSnapshot(fields, record.ChainedResults.Count);
    }

    private static string SerializeFieldValue(object? value) =>
        JsonSerializer.Serialize(value);

    private static void MergeRecordChanges(PipelineRecordResult current, PipelineRecordResult after, RecordSnapshot before)
    {
        foreach (var (key, value) in after.Fields)
        {
            var afterJson = SerializeFieldValue(value);
            if (!before.Fields.TryGetValue(key, out var beforeJson) || !string.Equals(beforeJson, afterJson, StringComparison.Ordinal))
            {
                current.Fields[key] = value;
            }
        }

        for (var idx = before.ChainedCount; idx < after.ChainedResults.Count; idx++)
        {
            current.ChainedResults.Add(after.ChainedResults[idx]);
        }

        if (current.Review is null && after.Review is not null)
        {
            current.Review = after.Review;
        }
    }

    private ReviewBatch CompleteReview(ReviewBatch batch, List<int> recordIndexes, List<PipelinePostActionRunResult> results,
        string? error, bool fromReview, Action<ReviewBatch> settle, bool updateRun = true,
        IReadOnlyDictionary<int, RecordSnapshot>? before = null,
        IReadOnlyDictionary<int, PipelineRecordResult>? updatedRecords = null)
    {
        var completed = Reviews.Update(batch.RunId, current =>
        {
            foreach (var i in recordIndexes)
            {
                var after = updatedRecords is not null && updatedRecords.TryGetValue(i, out var rec) ? rec : batch.Records[i];
                if (before is not null && before.TryGetValue(i, out var snapshot))
                {
                    MergeRecordChanges(current.Records[i], after, snapshot);
                }
                else
                {
                    // A decision made while this step ran stays.
                    var decided = current.Records[i].Review;
                    current.Records[i] = after;
                    if (decided is not null) current.Records[i].Review = decided;
                }
            }
            settle(current);

            foreach (var pending in results.Where(r => r.Status == "pending_approval"))
            {
                AddApproval(current, pending, recordIndexes.Where(i => pending.TargetRecordIds.Contains(current.Records[i].RecordId)).ToList(), fromReview);
            }

            // A profile that ran as a follow-up may ask for a person again.
            var chainedSteps = results.Where(r => r.Status == "ok" && r.TargetProfileKey is not null).Select(r => r.ActionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (chainedSteps.Count > 0)
            {
                var profiles = new Dictionary<string, DecisionProfile>(StringComparer.OrdinalIgnoreCase);
                foreach (var key in results.Select(r => r.TargetProfileKey).OfType<string>())
                {
                    if (_profileStore.GetProfile(key) is { } doc) profiles[key] = doc.Profile;
                }
                foreach (var i in recordIndexes)
                {
                    if (NewReviewItem(current, current.Records[i], profiles) is not { ParentActionId: { } step } item
                        || !chainedSteps.Contains(step)
                        || current.Items.Any(x => x.RecordIndex == i && x.ParentActionId == step)) continue;
                    item.RecordIndex = i;
                    item.Id = $"r{i + 1}-{current.Items.Count + 1}";
                    current.Items.Add(item);
                }
            }
            return current;
        }) ?? batch;

        if (updateRun) UpdateSavedRun(completed, recordIndexes, results);
        return completed;
    }

    private static PipelinePostActionRunResult RejectedResult(ReviewApproval approval) => new()
    {
        ActionId = approval.ActionId,
        BranchId = approval.BranchId,
        Description = approval.Description,
        RouteId = approval.RouteId,
        ActionType = approval.ActionType,
        ScriptPreview = approval.ScriptPreview,
        Status = "skipped",
        OutputPreview = "Rejected in the review inbox."
    };

    /// <summary>Shows the decision in the run history too, while that run still exists there.</summary>
    private void UpdateSavedRun(ReviewBatch batch, List<int> recordIndexes, List<PipelinePostActionRunResult> results)
    {
        try
        {
            if (_runStore.GetRun(batch.RunId) is not { } run) return;
            foreach (var i in recordIndexes)
            {
                var source = batch.Records[i];
                var at = run.Records.FindIndex(r => r.RecordId == source.RecordId && r.Index == source.Index);
                if (at >= 0) run.Records[at] = source;
            }
            foreach (var result in results)
            {
                // Only the entry that was waiting is replaced: a step run for one record must not hide the whole run's result.
                var at = run.PostActionResults.FindIndex(p => p.Status == "pending_approval"
                    && string.Equals(p.ActionId, result.ActionId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.BranchId ?? string.Empty, result.BranchId ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                    && (result.Status == "skipped" || result.TargetRecordIds.All(p.TargetRecordIds.Contains)));
                if (at >= 0) run.PostActionResults[at] = result;
            }
            AppendRecordFieldColumns(run.Columns, run.Records);
            _runStore.SaveRun(run);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The inbox holds the decision; the run history is a copy.
        }
    }
}
