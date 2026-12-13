using System.Text.Json;
using Gallery.Core.Models;
using Gallery.Core.Services;

namespace Gallery.Tests;

[Trait("Category", "class_test")]
public sealed class DomainMappingTests
{
    [Fact]
    public void CanonicalContracts_PreserveExistingCatalogAndCachedSettingSerialization()
    {
        const string legacyRecord = """
            {"Id":"legacy","Name":"old","Collections":["saved"],"Generation":{"Prompt":"existing"}}
            """;
        const string legacyScan = """
            {"Groups":[{"KeepId":"first","Ids":["first","second"],"MaxDistance":0,"Exact":true,"ReclaimableBytes":42}],
             "ScannedCount":2,"ScannedAt":"2026-01-01T00:00:00+00:00"}
            """;
        var image = JsonSerializer.Deserialize(legacyRecord, FixtureJson.Default.ImageRecord)!;
        var scan = JsonSerializer.Deserialize(legacyScan, FixtureJson.Default.DuplicateScan)!;

        Assert.Equal("legacy", image.Id);
        Assert.Equal("image/png", image.ContentType);
        Assert.Equal("existing", image.Prompt);
        Assert.Equal(["saved"], image.Collections.ToArray());
        Assert.True(scan.DuplicateGroups.Length == 1,
            $"Cached scan group count: Expected: 1; Actual: {scan.DuplicateGroups.Length}.");
        Assert.Equal(["first", "second"], scan.DuplicateGroups[0].ImageIds.ToArray());
        var serializedGroup = JsonSerializer.SerializeToElement(scan.DuplicateGroups[0], FixtureJson.Default.DuplicateGroup);
        Assert.True(serializedGroup.TryGetProperty("Ids", out _));
        Assert.False(serializedGroup.TryGetProperty("ImageIds", out _));
        var serializedImage = JsonSerializer.SerializeToElement(image, FixtureJson.Default.ImageRecord);
        Assert.False(serializedImage.TryGetProperty("Prompt", out _));
        Assert.False(serializedImage.TryGetProperty("IsVideo", out _));
    }

    [Fact]
    public void RecordEditor_UsesCanonicalContractsForEditingAndReview()
    {
        using var vault = new TestVault();
        IGalleryRecordEditor editor = vault.Scope.Records;
        Func<ImageRecord, Func<ImageRecordEdit, ImageRecordEdit>, ImageRecord> applyEdit = editor.ApplyEdit;
        Func<ImageRecord, ReviewState> captureReview = editor.CaptureReviewState;

        var image = new ImageRecord { Id = "original" };
        var edited = applyEdit(image, edit => edit with { IsReviewed = true, Rating = 4 });

        Assert.Equal(image.Id, edited.Id);
        Assert.Equal(new ReviewState(true, false, false, 4), captureReview(edited));
        Assert.False(image.IsReviewed);
    }
}
