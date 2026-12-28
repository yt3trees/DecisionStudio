using System.Text.Json;
using Decision.Core.Ask;
using Decision.Core.Engine;
using Decision.Core.Storage;
using Decision.Core.Work;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace Decision.Web;

/// <summary>The "Ask in bulk" screen.</summary>
internal static class AskEndpoints
{
    // 50 MB of files as base64, plus the JSON around them.
    private const long MaxBody = 72L * 1024 * 1024;

    public static void AddServices(IServiceCollection services) =>
        services.AddSingleton(sp =>
        {
            var runs = sp.GetRequiredService<PipelineRunStore>();
            return new AskService(
                new WorkFolder(() => DefinitionVersionStore.SiblingOfRuns(runs.RootDirectory, "ask")),
                sp.GetRequiredService<DecisionExecutionService>(),
                sp.GetRequiredService<IPipelineAiRunner>(),
                sp.GetRequiredService<PipelineStore>(),
                sp.GetRequiredService<Core.Storage.DecisionProfileStore>());
        });

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/ask", (AskService ask) => Results.Ok(new { items = ask.List() }));

        // The body is read here, after the limit is raised: model binding would refuse files over 30 MB.
        api.MapPost("/ask", (HttpContext http, AskService ask, CancellationToken ct) => RunAsync(async () =>
        {
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = MaxBody;
            var request = await http.Request.ReadFromJsonAsync<AskCreateRequest>(ct) ?? new AskCreateRequest();
            return Results.Ok(await ask.CreateAsync(request, ct));
        }));

        api.MapGet("/ask/{id}", (string id, AskService ask) => Run(() => Results.Ok(ask.Get(id))));
        api.MapGet("/ask/{id}/preview", (string id, string? file, int? page, HttpContext http, AskService ask) => Run(() =>
        {
            var path = ask.GetStagedFilePath(id, file ?? string.Empty);
            var pageNumber = page ?? 1;
            if (pageNumber < 1) return Results.BadRequest(new { error = "page must be 1 or more." });
            return DecisionWebApp.PreviewFile(path, pageNumber, http);
        }));
        api.MapDelete("/ask/{id}", (string id, AskService ask) => Run(() => Results.Ok(new { deleted = ask.Delete(id) })));
        api.MapPut("/ask/{id}", (string id, AskUpdateRequest request, AskService ask) => Run(() => Results.Ok(ask.Update(id, request))));

        api.MapPost("/ask/{id}/sheet", (string id, AskSheetRequest request, AskService ask, CancellationToken ct) =>
            Run(() => Results.Ok(ask.Reread(id, request.Sheet, request.HeaderRow, ct, request.AsDocument))));

        api.MapPost("/ask/checklist-file", (AskChecklistRequest request) => Run(() =>
            Results.Ok(new { items = request.File is { } file ? AskService.ReadItems(file) : AskService.ReadItems(request.Text, request.From) })));

        api.MapPost("/ask/{id}/checklist", (string id, AskChecklistRequest request, AskService ask) =>
            Run(() => Results.Ok(request.Items is { } items ? ask.AddChecklist(id, items) : ask.AddChecklist(id, request.Text))));

        api.MapPost("/ask/{id}/find", (string id, AskFindRequest request, AskService ask, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(await ask.FindAsync(id, request, ct))));

        api.MapPost("/ask/draft", (AskAiRequest request, AskService ask, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(await ask.DraftAsync(request, ct))));

        api.MapPost("/ask/{id}/suggest-options", (string id, AskAiRequest request, AskService ask, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(new { options = await ask.SuggestOptionsAsync(id, request, ct) })));

        api.MapPost("/ask/{id}/export", (string id, AskExportRequest request, AskService ask) => Run(() => Results.File(
            ask.Export(id, request.Rows, request.Columns, request.Lang),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "answers.xlsx")));

        api.MapPost("/ask/{id}/marks", (string id, AskMarkRequest request, AskService ask) => Run(() =>
        {
            ask.Mark(id, request.Row, request.Question, request.Right);
            return Results.Ok(new { saved = true });
        }));

        api.MapPost("/ask/{id}/pipeline", (string id, AskPipelineRequest request, AskService ask) =>
            Run(() => Results.Ok(ask.MakePipeline(id, request))));

        api.MapPost("/ask/{id}/run-stream", async (string id, AskRunRequest request, AskService ask, HttpContext http, CancellationToken ct) =>
        {
            var json = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
            http.Response.ContentType = "application/x-ndjson; charset=utf-8";
            http.Response.Headers.CacheControl = "no-cache";

            async Task Write(string type, object data)
            {
                await http.Response.WriteAsync(JsonSerializer.Serialize(new { type, data }, json) + "\n", ct);
                await http.Response.Body.FlushAsync(ct);
            }

            try
            {
                await ask.RunAsync(id, request, Write, ct);
            }
            catch (OperationCanceledException)
            {
                // The client stopped reading; the finished rows are saved.
            }
            catch (Exception ex)
            {
                await Write("error", new { error = ex.Message, code = (ex as AskException)?.Code });
            }

            return Results.Empty;
        }).TracksActivity(ActivityKind.Batch);
    }

    private static IResult Run(Func<IResult> run)
    {
        try
        {
            return run();
        }
        catch (Exception ex) when (Failure(ex) is { } failure)
        {
            return failure;
        }
    }

    internal static string? ImageContentType(string? extension) => extension?.ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        _ => null
    };

    private static async Task<IResult> RunAsync(Func<Task<IResult>> run)
    {
        try
        {
            return await run();
        }
        catch (Exception ex) when (Failure(ex) is { } failure)
        {
            return failure;
        }
    }

    private static IResult? Failure(Exception ex) => ex switch
    {
        AskException ask => Results.BadRequest(new { error = ask.Message, code = ask.Code }),
        FileNotFoundException => Results.NotFound(new { error = ex.Message, code = "notFound" }),
        BadHttpRequestException bad => Results.Json(new { error = bad.Message, code = bad.StatusCode == 413 ? "tooLarge" : null }, statusCode: bad.StatusCode),
        ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException or JsonException
            => Results.BadRequest(new { error = ex.Message }),
        _ => null
    };
}

internal sealed record AskSheetRequest(string? Sheet, int? HeaderRow, bool AsDocument = false);

internal sealed record AskMarkRequest(int Row, string Question, bool Right);

internal sealed record AskExportRequest(List<int>? Rows, List<string>? Columns, string? Lang);
