using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class DecisionProfileStoreTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(
        Path.GetTempPath(),
        "decision-profile-store-tests-" + Guid.NewGuid().ToString("N"));
    private readonly DecisionProfileStore _store;

    public DecisionProfileStoreTests()
    {
        _store = new DecisionProfileStore(_tempDirectory);
    }

    [Fact]
    public void SaveAndResolveProfile_BuildsNestedTree()
    {
        const string profileKey = "engineering/pr-review/review-gate";
        var saved = SaveProfile(profileKey);

        Assert.Equal(profileKey, saved.ProfileKey);
        Assert.Equal(profileKey, _store.ResolveProfileKey(profileKey));
        Assert.Equal(profileKey, _store.ResolveProfileKey(saved.Profile.Id));

        var loaded = _store.GetProfile(saved.Profile.Id);
        Assert.NotNull(loaded);
        Assert.Equal("engineering/pr-review", loaded.FolderPath);
        Assert.Equal(profileKey, loaded.ProfileKey);
        Assert.Equal("Review Gate", loaded.Profile.Name);
        Assert.Single(loaded.Profile.Questions);
        Assert.Single(loaded.TestSuite.Cases);

        var engineering = Assert.Single(_store.GetTree());
        Assert.Equal("folder", engineering.Kind);
        Assert.Equal("engineering", engineering.Name);
        Assert.Equal("engineering", engineering.Path);

        var prReview = Assert.Single(engineering.Children);
        Assert.Equal("folder", prReview.Kind);
        Assert.Equal("pr-review", prReview.Name);
        Assert.Equal("engineering/pr-review", prReview.Path);

        var profileNode = Assert.Single(prReview.Children);
        Assert.Equal("profile", profileNode.Kind);
        Assert.Equal(profileKey, profileNode.Path);
        Assert.Equal(saved.Profile.Id, profileNode.ProfileId);
        Assert.Equal(1, profileNode.QuestionCount);
        Assert.Equal(1, profileNode.TestCaseCount);
    }

    [Fact]
    public void DuplicateMoveAndDeleteProfile_MaintainRelatedTestFiles()
    {
        const string sourceKey = "engineering/pr-review/review-gate";
        const string duplicateKey = "engineering/pr-review/review-gate-copy";
        const string movedKey = "operations/review-gate-moved";
        var source = SaveProfile(sourceKey);

        var duplicated = _store.DuplicateProfile(source.Profile.Id, duplicateKey);

        Assert.Equal(duplicateKey, duplicated.ProfileKey);
        Assert.Equal("review-gate-copy", duplicated.Profile.Id);
        Assert.Equal("Review Gate (Copy)", duplicated.Profile.Name);
        Assert.Equal("review-gate-copy", duplicated.TestSuite.ProfileId);
        Assert.NotNull(_store.GetProfile(sourceKey));
        AssertProfileFilesExist(duplicateKey);

        var moved = _store.MoveProfile(duplicated.ProfileKey, movedKey);

        Assert.Equal(movedKey, moved.ProfileKey);
        Assert.Equal("operations", moved.FolderPath);
        Assert.Equal("review-gate-moved", moved.Profile.Id);
        Assert.Equal("review-gate-moved", moved.TestSuite.ProfileId);
        AssertProfileFilesDoNotExist(duplicateKey);
        AssertProfileFilesExist(movedKey);
        Assert.Null(_store.GetProfile(duplicateKey));
        Assert.NotNull(_store.GetProfile(movedKey));

        Assert.True(_store.DeleteProfile(moved.Profile.Id));
        Assert.Null(_store.GetProfile(movedKey));
        AssertProfileFilesDoNotExist(movedKey);
    }

    [Fact]
    public void RenameAndDeleteFolder_UpdateProfileKeys()
    {
        const string originalKey = "engineering/pr-review/review-gate";
        const string renamedKey = "platform/pull-requests/review-gate";
        SaveProfile(originalKey);

        var renamed = _store.RenameFolder(
            "engineering/pr-review",
            "platform/pull-requests");

        Assert.Equal("platform/pull-requests", renamed);
        Assert.False(Directory.Exists(Path.Combine(_tempDirectory, "engineering", "pr-review")));
        Assert.True(Directory.Exists(Path.Combine(_tempDirectory, "platform", "pull-requests")));
        Assert.Null(_store.GetProfile(originalKey));
        Assert.NotNull(_store.GetProfile(renamedKey));

        Assert.True(_store.DeleteFolder("platform", recursive: true));
        Assert.False(Directory.Exists(Path.Combine(_tempDirectory, "platform")));
        Assert.Null(_store.GetProfile(renamedKey));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("foo/../bar")]
    public void StoreOperations_RejectPathTraversal(string path)
    {
        Assert.Throws<ArgumentException>(() =>
            _store.SaveProfile(path, new DecisionProfile { Id = "unsafe" }));
        Assert.Throws<ArgumentException>(() => _store.CreateFolder(path));
    }

    [Fact]
    public void CorruptJsonFiles_AreSkippedWithoutBreakingTreeOrListing()
    {
        SaveProfile("engineering/valid-profile");
        SaveProfile("engineering/broken-tests");
        File.WriteAllText(GetProfileFilePath("engineering/broken-profile", DecisionProfileStore.ProfileSuffix), "{ not valid json");
        File.WriteAllText(GetProfileFilePath("engineering/broken-tests", DecisionProfileStore.TestSuffix), "{ not valid json");

        var tree = _store.GetTree();
        var folder = Assert.Single(tree);
        var profileNode = Assert.Single(folder.Children);
        Assert.Equal("engineering/valid-profile", profileNode.Path);

        var all = _store.ListAllProfiles();
        Assert.Equal(["engineering/valid-profile"], all.Select(p => p.ProfileKey));
        Assert.Null(_store.GetProfile("engineering/broken-profile"));
        Assert.Null(_store.GetProfile("engineering/broken-tests"));
        Assert.NotNull(_store.GetProfile("engineering/valid-profile"));
        Assert.Equal("engineering/valid-profile", _store.ResolveProfileKey("review-gate"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    private StoredProfileDocument SaveProfile(string profileKey)
    {
        return _store.SaveProfile(
            profileKey,
            new DecisionProfile
            {
                Id = "review-gate",
                Name = "Review Gate",
                Description = "Validates pull requests.",
                PrimaryQuestion = "needsReview",
                Questions =
                [
                    new DecisionQuestionDef
                    {
                        Kind = "boolean",
                        Name = "needsReview",
                        Instructions = "Does this change need review?"
                    }
                ],
                Routes =
                [
                    new DecisionRouteDef
                    {
                        Id = "review",
                        Label = "REVIEW",
                        Condition = new DecisionRouteCondition
                        {
                            Question = "needsReview",
                            Operator = "gte",
                            UseProfileThreshold = true
                        }
                    },
                    new DecisionRouteDef
                    {
                        Id = "approve",
                        Label = "APPROVE",
                        Condition = new DecisionRouteCondition { IsDefault = true }
                    }
                ]
            },
            new DecisionTestSuite
            {
                Cases =
                [
                    new DecisionTestCase
                    {
                        Id = "TC-01",
                        Name = "Risky change",
                        ExpectedRoute = "review",
                        MockAnswers =
                        [
                            new DecisionAnswerDto
                            {
                                Kind = "boolean",
                                Name = "needsReview",
                                Probability = 0.9
                            }
                        ]
                    }
                ]
            });
    }

    private void AssertProfileFilesExist(string profileKey)
    {
        Assert.True(File.Exists(GetProfileFilePath(profileKey, DecisionProfileStore.ProfileSuffix)));
        Assert.True(File.Exists(GetProfileFilePath(profileKey, DecisionProfileStore.TestSuffix)));
    }

    private void AssertProfileFilesDoNotExist(string profileKey)
    {
        Assert.False(File.Exists(GetProfileFilePath(profileKey, DecisionProfileStore.ProfileSuffix)));
        Assert.False(File.Exists(GetProfileFilePath(profileKey, DecisionProfileStore.TestSuffix)));
    }

    private string GetProfileFilePath(string profileKey, string suffix)
    {
        return Path.Combine(
            _tempDirectory,
            profileKey.Replace('/', Path.DirectorySeparatorChar) + suffix);
    }
}
