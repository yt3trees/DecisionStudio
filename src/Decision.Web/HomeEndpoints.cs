using Decision.Core.Storage;

namespace Decision.Web;

/// <summary>Home: which of the bundled sample lists are there to try.</summary>
internal static class HomeEndpoints
{
    private const string Contracts = "samples/contracts/inbox";

    /// <summary>The paths Home hands to "Ask in bulk". A user may delete them, so each is looked up.</summary>
    private static readonly string[] Samples =
    [
        "samples/customer-voice/inbox/customer-voices.csv",
        "samples/inquiries/inbox/inquiries.csv",
        Contracts
    ];

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/home/samples", (PipelineStore store) => Results.Ok(new { available = Samples.Where(path => IsThere(store, path)) }));
    }

    private static bool IsThere(PipelineStore store, string path)
    {
        var full = store.ResolveInputPath(path);
        // The contract check needs its list of items beside the documents.
        return path == Contracts
            ? Directory.Exists(full)
                && Directory.EnumerateFiles(full).Any(f => !Decision.Core.Engine.MacMetadataFiles.IsMacMetadataFile(Path.GetFileName(f)))
                && File.Exists(Path.Combine(full, "..", "checklist.txt"))
            : File.Exists(full);
    }
}
