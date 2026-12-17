using System.Text.Json.Serialization;

namespace Decision.Core.Models;

public sealed class ProfileTreeNode
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "folder";

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("profileId")]
    public string? ProfileId { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("questionCount")]
    public int QuestionCount { get; set; }

    [JsonPropertyName("testCaseCount")]
    public int TestCaseCount { get; set; }

    [JsonPropertyName("children")]
    public List<ProfileTreeNode> Children { get; set; } = [];
}

public sealed class StoredProfileDocument
{
    [JsonPropertyName("profileKey")]
    public string ProfileKey { get; set; } = string.Empty;

    [JsonPropertyName("folderPath")]
    public string FolderPath { get; set; } = string.Empty;

    [JsonPropertyName("profile")]
    public DecisionProfile Profile { get; set; } = new();

    [JsonPropertyName("testSuite")]
    public DecisionTestSuite TestSuite { get; set; } = new();
}
