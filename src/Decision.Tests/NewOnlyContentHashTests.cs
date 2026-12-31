using System.Text.Json;
using Decision.Core.Engine;
using Xunit;

namespace Decision.Tests;

public sealed class NewOnlyContentHashTests
{
    [Fact]
    public void ContentHash_MatchesAcrossCrlfLfAndCr()
    {
        var crlf = new Dictionary<string, object?> { ["content"] = "line1\r\nline2\r\n日本語", ["amount"] = 100 };
        var lf = new Dictionary<string, object?> { ["content"] = "line1\nline2\n日本語", ["amount"] = 100 };
        var cr = new Dictionary<string, object?> { ["content"] = "line1\rline2\r日本語", ["amount"] = 100 };
        var diff = new Dictionary<string, object?> { ["content"] = "line1\nline3\n日本語", ["amount"] = 100 };

        var hCrlf = PipelineExecutionService.ComputeNewOnlyContentHash(crlf, sourceFromReader: false);
        var hLf = PipelineExecutionService.ComputeNewOnlyContentHash(lf, sourceFromReader: false);
        var hCr = PipelineExecutionService.ComputeNewOnlyContentHash(cr, sourceFromReader: false);
        var hDiff = PipelineExecutionService.ComputeNewOnlyContentHash(diff, sourceFromReader: false);

        Assert.Equal(hLf, hCrlf);
        Assert.Equal(hLf, hCr);
        Assert.NotEqual(hLf, hDiff);
    }

    [Fact]
    public void ContentHash_NormalizesNestedJsonElements()
    {
        using var docCrlf = JsonDocument.Parse("{\"body\":\"a\\r\\nb\",\"items\":[\"x\\r\\ny\"]}");
        using var docLf = JsonDocument.Parse("{\"body\":\"a\\nb\",\"items\":[\"x\\ny\"]}");

        var hCrlf = PipelineExecutionService.ComputeNewOnlyContentHash(
            new Dictionary<string, object?> { ["data"] = docCrlf.RootElement.Clone() }, sourceFromReader: false);
        var hLf = PipelineExecutionService.ComputeNewOnlyContentHash(
            new Dictionary<string, object?> { ["data"] = docLf.RootElement.Clone() }, sourceFromReader: false);

        Assert.Equal(hLf, hCrlf);
    }
}
