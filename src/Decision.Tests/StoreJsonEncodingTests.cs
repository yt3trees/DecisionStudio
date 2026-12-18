using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

/// <summary>Saved profile and pipeline files must keep Japanese readable (no \uXXXX escapes) and load back unchanged.</summary>
public sealed class StoreJsonEncodingTests : IDisposable
{
    private const string Japanese = "本番DBの旧テーブル列を削除";
    private const string Tricky = "PR: {{title}} ('{{id}}') <b>&</b> \"引用\"\n改行";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ds-json-enc-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void PipelineStore_SavesJapaneseUnescaped_AndRoundTrips()
    {
        var store = new PipelineStore(_root);
        var pipeline = new PipelineDefinition { Name = Japanese, ProfileKey = "p" };
        pipeline.Preprocess.ContextTemplate = Tricky;

        store.SavePipeline("team/jp", pipeline);

        var text = File.ReadAllText(Path.Combine(_root, "team", "jp.pipeline.json"));
        Assert.Contains(Japanese, text);
        Assert.DoesNotContain("\\u", text);

        var loaded = store.GetPipeline("team/jp")!.Pipeline;
        Assert.Equal(Japanese, loaded.Name);
        Assert.Equal(Tricky, loaded.Preprocess.ContextTemplate);
    }

    [Fact]
    public void ProfileStore_SavesJapaneseUnescaped_AndRoundTrips()
    {
        var store = new DecisionProfileStore(_root);
        var profile = new DecisionProfile { Id = "jp", Name = Japanese, Description = Tricky };

        store.SaveProfile("team/jp", profile);

        var text = File.ReadAllText(Path.Combine(_root, "team", "jp" + DecisionProfileStore.ProfileSuffix));
        Assert.Contains(Japanese, text);
        Assert.DoesNotContain("\\u", text);

        var loaded = store.GetProfile("team/jp")!.Profile;
        Assert.Equal(Japanese, loaded.Name);
        Assert.Equal(Tricky, loaded.Description);
    }
}
