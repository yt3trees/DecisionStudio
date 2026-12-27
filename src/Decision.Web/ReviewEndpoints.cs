using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;

namespace Decision.Web;

/// <summary>The review inbox and the version history of definitions.</summary>
internal static class ReviewEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/reviews", (string? mode, bool? all, string? pipeline, PipelineExecutionService service) =>
        {
            var open = service.Reviews.ListEntries();
            return Results.Ok(new
            {
                entries = service.Reviews.ListEntries(mode, all == true, pipeline),
                openLive = open.Count(e => e.Mode == "live"),
                openMock = open.Count(e => e.Mode != "live")
            });
        });

        api.MapGet("/reviews/{runId}", (string runId, PipelineExecutionService service) =>
            service.Reviews.Get(runId) is { } batch ? Results.Ok(batch) : Results.NotFound(new { error = $"Review batch not found: {runId}" }));

        // Steps that started must finish and be recorded even when the page that asked for them is closed,
        // so these handlers do not pass the request's cancellation on.
        api.MapPost("/reviews/resolve", (ReviewResolveRequest req, PipelineExecutionService service) =>
            RunAsync(() => service.ResolveReviewAsync(req))).TracksActivity(ActivityKind.PostAction);

        api.MapPost("/reviews/approve", (ReviewApproveRequest req, PipelineExecutionService service) =>
            RunAsync(() => service.ApproveReviewActionAsync(req))).TracksActivity(ActivityKind.PostAction);

        api.MapPost("/reviews/reset", (ReviewResetRequest req, PipelineExecutionService service) =>
            RunAsync(() => Task.FromResult(service.ResetReview(req))));

        // Like deciding and approving, these are for a person on the screen: no chat or MCP tool calls them.
        api.MapPost("/reviews/withdraw", (ReviewWithdrawRequest req, PipelineExecutionService service) => Results.Ok(service.WithdrawReviews(req)));
        api.MapPost("/reviews/restore", (ReviewWithdrawRequest req, PipelineExecutionService service) => Results.Ok(service.WithdrawReviews(req, restore: true)));

        api.MapGet("/versions/{kind}/{*key}", (string kind, string key, string? hash, PipelineExecutionService service) =>
        {
            if (kind is not (DefinitionVersionStore.ProfileKind or DefinitionVersionStore.PipelineKind))
            {
                return Results.BadRequest(new { error = $"Unknown definition kind: {kind}" });
            }
            var decoded = Uri.UnescapeDataString(key);
            if (string.IsNullOrWhiteSpace(hash)) return Results.Ok(new { versions = service.Versions.List(kind, decoded) });
            return service.Versions.Get(kind, decoded, hash) is { } version
                ? Results.Ok(version)
                : Results.NotFound(new { error = $"Version not found: {hash}" });
        });
    }

    private static async Task<IResult> RunAsync(Func<Task<ReviewBatch>> run)
    {
        try
        {
            return Results.Ok(await run());
        }
        catch (ReviewConflictException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
        catch (FileNotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }
}
