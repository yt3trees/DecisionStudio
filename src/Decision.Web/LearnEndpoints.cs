using System.Text.Json;
using Decision.Core.Engine;
using Decision.Core.Learn;
using Decision.Core.Storage;
using Decision.Core.Work;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace Decision.Web;

/// <summary>The "From past decisions" screen.</summary>
internal static class LearnEndpoints
{
    public static void AddServices(IServiceCollection services)
    {
        services.AddSingleton(sp =>
        {
            var runs = sp.GetRequiredService<PipelineRunStore>();
            return new LearnService(
                new WorkFolder(() => DefinitionVersionStore.SiblingOfRuns(runs.RootDirectory, "learn")),
                sp.GetRequiredService<DecisionExecutionService>(),
                sp.GetRequiredService<IPipelineAiRunner>(),
                sp.GetRequiredService<DecisionProfileStore>(),
                sp.GetRequiredService<PipelineStore>());
        });
    }

    public static void Map(RouteGroupBuilder api)
    {
        var learn = api.MapGroup("/learn");

        learn.MapGet("", (LearnService service) => Run(() => Results.Ok(service.List().Select(w => new
        {
            id = w.Id, name = w.Name, createdAt = w.CreatedAt, saved = w.Saved
        }))));

        learn.MapPost("", (LearnCreateRequest req, LearnService service, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(service.View((await service.CreateAsync(req, ct)).Id))));

        learn.MapGet("/{id}", (string id, LearnService service) => Run(() => Results.Ok(service.View(id))));

        learn.MapDelete("/{id}", (string id, LearnService service) =>
            Run(() => service.Delete(id) ? Results.Ok(new { deleted = true }) : Results.NotFound(new { error = "Not found." })));

        learn.MapPost("/{id}/columns", (string id, LearnColumnsRequest req, LearnService service) =>
            Run(() => Results.Ok(service.View(service.SetColumns(id, req).Id))));

        learn.MapPost("/{id}/sheet", (string id, LearnSheetRequest req, LearnService service, CancellationToken ct) =>
            Run(() => Results.Ok(service.View(service.SetSheet(id, req.Sheet, ct).Id))));

        learn.MapPost("/{id}/draft", (string id, LearnAiRequest req, LearnService service, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(service.View((await service.DraftAsync(id, req, ct)).Id))));

        learn.MapPost("/{id}/revise", (string id, LearnAiRequest req, LearnService service, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(service.View((await service.ReviseAsync(id, req, ct)).Id))));

        learn.MapPut("/{id}/criteria", (string id, LearnCriteria req, LearnService service) =>
            Run(() => Results.Ok(service.View(service.SaveCriteria(id, req).Id))));

        learn.MapPost("/{id}/mark", (string id, LearnMarkRequest req, LearnService service) =>
            Run(() => Results.Ok(service.View(service.Mark(id, req.Row, req.Verdict).Id))));

        // NDJSON: progress per row, then done or error. Stopping is closing the request.
        learn.MapPost("/{id}/run-stream", async (string id, LearnRunRequest req, LearnService service, HttpContext http, CancellationToken ct) =>
        {
            var json = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
            http.Response.ContentType = "application/x-ndjson; charset=utf-8";
            http.Response.Headers.CacheControl = "no-cache";

            async Task Write(object line)
            {
                await http.Response.WriteAsync(JsonSerializer.Serialize(line, json) + "\n", ct);
                await http.Response.Body.FlushAsync(ct);
            }

            try
            {
                await service.RunAsync(id, req.Mode, (done, total) => Write(new { type = "progress", done, total }), ct);
                await Write(new { type = "done" });
            }
            catch (OperationCanceledException)
            {
                // The client stopped reading; nothing more to send.
            }
            catch (LearnException ex)
            {
                await Write(new { type = "error", code = ex.Code, error = ex.Message });
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or JsonException)
            {
                await Write(new { type = "error", code = "failed", error = ex.Message });
            }

            return Results.Empty;
        }).TracksActivity(ActivityKind.Pipeline);

        learn.MapPost("/{id}/save", (string id, LearnSaveRequest req, LearnService service) => Run(() => Results.Ok(service.Save(id, req))));
    }

    private static IResult Run(Func<IResult> work)
    {
        try
        {
            return work();
        }
        catch (Exception ex) when (Explain(ex) is { } result)
        {
            return result;
        }
    }

    private static async Task<IResult> RunAsync(Func<Task<IResult>> work)
    {
        try
        {
            return await work();
        }
        catch (Exception ex) when (Explain(ex) is { } result)
        {
            return result;
        }
    }

    private static IResult? Explain(Exception ex) => ex switch
    {
        LearnException learn => Results.BadRequest(new { error = learn.Message, code = learn.Code }),
        FileNotFoundException => Results.NotFound(new { error = ex.Message, code = "gone" }),
        ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException or JsonException =>
            Results.BadRequest(new { error = ex.Message, code = "failed" }),
        _ => null
    };
}
