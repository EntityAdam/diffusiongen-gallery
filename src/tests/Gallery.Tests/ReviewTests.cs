using Bunit;
using Microsoft.AspNetCore.Components.Sections;
using static Gallery.Tests.GalleryInteractions;
using Gallery.Core.Models;
using Gallery.Core.Services;
using Gallery.Web.Components.Features.Collections;
using Gallery.Web.Components.Features.Curation;
using Gallery.Web.Components.Features.Media;
using Gallery.Web.Components.Shared;
using Gallery.Web.Components.Features.Vision;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gallery.Tests;

// Direct transition tests pin review-state changes; service tests cover their persistence and file effects.
[Trait("Category", "acceptance")]
public sealed class ReviewTests
{
    [Fact]
    public async Task Organize_ColumnActionsPreserveOtherMetadata()
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var image = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "organize.png", "folder");
        image = await fixture.Scope.Records.UpdateAsync(image.Id, edit => edit with
        {
            Description = "preserve", Tags = "existing", Rating = 3, IsFavorite = true
        });
        using var analysis = new LibraryAnalysis(fixture.Scope.Catalog, fixture.Scope.Vision, NullLogger.Instance);
        await using var context = GalleryCapabilityTestSetup.CreateContext(fixture);
        var outlet = context.Render<SectionOutlet>(p => p.Add(c => c.SectionName, "gallery-workbench"));
        var workbench = context.Render<LibraryWorkbench>(p => p.Add(c => c.Analysis, analysis)
            .Add(c => c.Images, [image]).Add(c => c.SelectedIds, [image.Id]));
        var collection = await fixture.Scope.Collections.CreateCollectionAsync("new collection");
        var set = await fixture.Scope.Collections.CreateSetAsync(collection.Id, "New set");
        await outlet.FindAll("button").Single(button => button.TextContent.Trim() == "Move to set").ClickAsync();
        await SelectDestinationAsync(workbench, collection.Name, set.Name);
        await workbench.Find("dialog form").SubmitAsync();
        Assert.Empty(workbench.FindAll("dialog"));
        var collected = Assert.Single(await fixture.Scope.Catalog.ListAsync());
        Assert.Contains("new collection", collected.Collections);
        Assert.Equal("existing", collected.Tags);
        using var session = await BrowsingWorkspaceFixture.OpenSessionAsync(fixture, [collected]);
        await session.Curation.EditTagsAsync(new([image.Id], ["new tag"], []));
        Assert.Empty(session.Activity.Error);
        var tagged = Assert.Single(await fixture.Scope.Catalog.ListAsync());
        Assert.Contains("existing", tagged.Tags);
        Assert.Contains("new tag", tagged.Tags);
        Assert.Equal(collected.Collections.ToArray(), tagged.Collections.ToArray());
        Assert.Equal(set.Id, tagged.SetId);
        Assert.Equal(image.Description, tagged.Description);
        Assert.Equal(image.Rating, tagged.Rating);
        Assert.Equal(image.IsReviewed, tagged.IsReviewed);
        Assert.Equal(image.IsFavorite, tagged.IsFavorite);
    }

    [Fact]
    public async Task Organize_ApprovingSuggestionWithoutCollection_SavesDescriptionAndTagsWithoutAddingCollection()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var imageRecord = await fixture.Scope.Ingestion.ImportAsync(
            new MemoryStream(GalleryTests.MakePng()), "approval.png", "folder");
        imageRecord = await fixture.Scope.Records.UpdateAsync(imageRecord.Id, existingImageRecord => existingImageRecord with
        {
            Tags = "existing",
            Collections = ["Originals"]
        });
        var checkpoint = await fixture.Scope.Vision.OpenVisionCheckpointAsync();
        await checkpoint.StageAsync(new(imageRecord.Id, imageRecord.Name, "A green hillside.", "landscape", "vision"));
        using var analysis = new LibraryAnalysis(fixture.Scope.Catalog, fixture.Scope.Vision, NullLogger.Instance);
        await analysis.InitializeAsync();

        // Act
        var approvedImageRecord = await analysis.ApproveAsync(Assert.Single(analysis.Suggestions));
        var storedImageRecord = Assert.Single(await fixture.Scope.Catalog.ListAsync());

        // Assert
        Assert.Equal("A green hillside.", Assert.IsType<ImageRecord>(approvedImageRecord).Description);
        Assert.Equal("A green hillside.", storedImageRecord.Description);
        Assert.Equal("existing, landscape", storedImageRecord.Tags);
        Assert.Equal("Originals", Assert.Single(storedImageRecord.Collections));
        Assert.Equal("vision", storedImageRecord.AnalysisModel);
    }

    [Fact]
    public async Task Bulk_tag_edits_preserve_existing_assignments_and_unselected_records()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        async Task<ImageRecord> Seed(string name, int width, string tags)
        {
            var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(width, 4)), name, "folder");
            return await vault.Scope.Records.UpdateAsync(image.Id, edit => edit with { Tags = tags, Rating = 4 });
        }
        var first = await Seed("first.png", 4, "cat, Bird, shared");
        var second = await Seed("second.png", 8, "dog, shared");
        var other = await Seed("other.png", 12, "shared");
        using var session = await BrowsingWorkspaceFixture.OpenSessionAsync(vault, [first, second, other]);

        await session.Curation.EditTagsAsync(new([first.Id, second.Id], ["bird", "landscape"], ["SHARED"]));

        var saved = (await vault.Scope.Catalog.ListAsync()).ToDictionary(image => image.Id);
        Assert.Equal("cat, Bird, landscape", saved[first.Id].Tags);
        Assert.Equal("dog, bird, landscape", saved[second.Id].Tags);
        Assert.Equal(other.Tags, saved[other.Id].Tags);
        Assert.All(saved.Values, image => Assert.Equal(4, image.Rating));
    }

    [Theory]
    [InlineData(false, 2, 1)]
    [InlineData(true, 2, 0)]
    [InlineData(false, 1, 0)]
    public async Task Viewer_CelebratesOnceOnlyForAnEntirelyReviewedSession(bool hasSkipped, int reviewed, int expectedBursts)
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var first = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "first.png", "folder");
        var last = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(4, 4)), "last.png", "folder");
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var viewer = RenderViewer(ui, [first, last], true, _ => { });
        Task Key(string key) => viewer.InvokeAsync(() => viewer.Instance.HandleKey(key));
        if (hasSkipped)
        {
            await Key("s");
            await Key("arrowleft");
        }
        for (var index = 0; index < reviewed; index++) await Key("k");
        Assert.Contains($"{reviewed} Reviewed + 0 Skipped / 2", viewer.Markup);
        viewer.Render();
        viewer.Render();
        Assert.Equal(expectedBursts, ui.JSInterop.Invocations.Count(call => call.Identifier == "galleryViewer.celebrate"));
    }

    [Fact]
    public async Task Viewer_ProgressCountsSkippedImagesAndOnlyCompletesWhenTheGoalIsReached()
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var first = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "first.png", "folder");
        var last = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(4, 4)), "last.png", "folder");
        await using var ui = GalleryCapabilityTestSetup.CreateContext(fixture);
        var viewer = RenderViewer(ui, [first, last], true, _ => { }, last.Id);
        Task Skip() => viewer.FindAll("button").Single(button => button.TextContent.Trim() == "Skip").ClickAsync();
        Assert.Contains("2 / 2", viewer.Find("header").TextContent);

        await Skip();

        Assert.DoesNotContain("Session Complete", viewer.Markup);
        Assert.Contains("1 / 2", viewer.Find("header").TextContent);
        Assert.Contains("0 Reviewed + 1 Skipped / 2", viewer.Markup);

        await Skip();

        Assert.Contains("Session Complete", viewer.Markup);
        Assert.Contains("0 Reviewed + 2 Skipped / 2", viewer.Markup);
    }

    [Fact]
    public void ReviewProgress_WhenUndoingADecisionOnASkippedImage_RestoresTheSkipAndReopens()
    {
        ImageRecord[] images = [new() { Id = "first" }, new() { Id = "last" }];
        var progress = new ViewerReviewProgress();
        var previous = new ReviewState(false, false, false, 0);
        progress.RecordSkip(images[0].Id);
        progress.RecordDecision(images[1].Id, 1, previous);
        Assert.Null(progress.Advance(images, 1));

        progress.Reopen();
        progress.RecordDecision(images[0].Id, 0, previous);
        Assert.Null(progress.Advance(images, 0));
        Assert.Equal(2, progress.ReviewedCount);
        Assert.Equal(0, progress.SkippedCount);

        progress.RecordUndo(images[0].Id);

        Assert.False(progress.IsComplete);
        Assert.Equal(1, progress.ReviewedCount);
        Assert.Equal(1, progress.SkippedCount);
        Assert.Equal(1, progress.PendingUndo?.Index);
    }

    [Fact]
    public async Task Viewer_UsesSavedToggleResultsAndCapturesUndoFromTheLatestPersistedRecord()
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var stale = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "stale-review.png", "folder");
        await fixture.Scope.Records.UpdateAsync(stale.Id, edit => edit with { IsFavorite = true, Rating = 3 });
        await fixture.Scope.Records.UpdateAsync(stale.Id, edit => edit with { IsReviewed = false, Description = "latest" });
        await using var ui = GalleryCapabilityTestSetup.CreateContext(fixture);
        var current = stale;
        var viewer = RenderViewer(ui, [stale], false, record => current = record);
        await viewer.InvokeAsync(() => viewer.Instance.HandleKey("f"));

        Assert.False(current.IsFavorite);
        Assert.Equal("latest", current.Description);
        await fixture.Scope.Records.UpdateAsync(stale.Id, edit => edit with { Rating = 2, IsFavorite = true });
        var beforeReview = fixture.Scope.Records.CaptureReviewState(await fixture.Scope.Records.UpdateAsync(stale.Id,
            edit => edit with { IsReviewed = false, Description = "latest review note" }));
        Assert.Equal(3, current.Rating);
        Assert.Equal(2, beforeReview.Rating);
        Assert.False(beforeReview.IsReviewed);
        viewer.Render(p => p.Add(c => c.ReviewMode, true));
        await viewer.InvokeAsync(() => viewer.Instance.HandleKey("4"));
        Assert.Equal(4, current.Rating);
        Assert.True(current.IsReviewed);
        await viewer.FindAll("button").Single(button => button.TextContent.Trim() == "Undo").ClickAsync();

        Assert.Empty(viewer.FindAll("[role=alert]"));
        Assert.Equal(beforeReview, fixture.Scope.Records.CaptureReviewState(current));
        Assert.Equal(beforeReview, fixture.Scope.Records.CaptureReviewState(Assert.Single(await fixture.Scope.Catalog.ListAsync())));
        Assert.Equal("latest review note", current.Description);
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(3, false, false)]
    [InlineData(5, true, false)]
    [InlineData(3, true, true)]
    public async Task Undo_RestoresTheExactSnapshotWithoutInferringAReviewDecision(
        int rating, bool markedForDeletion, bool favorite)
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var image = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "undo-rating.png", "folder");
        await fixture.Scope.Records.UpdateAsync(image.Id, edit => edit with
        {
            Rating = rating, IsMarkedForDeletion = markedForDeletion, IsFavorite = favorite
        });
        var unreviewed = await fixture.Scope.Records.UpdateAsync(image.Id, edit => edit with { IsReviewed = false });
        var snapshot = fixture.Scope.Records.CaptureReviewState(unreviewed);
        await fixture.Scope.Records.UpdateAsync(image.Id, edit => fixture.Scope.Records.ApplyReviewDecision(edit, ReviewAction.Rate, 4));
        await fixture.Scope.Records.UpdateAsync(image.Id, edit => edit with { Description = "new note", Tags = "new tag" });

        var restored = await fixture.Scope.Records.RestoreReviewStateAsync(image.Id, snapshot);
        var stored = Assert.Single(await fixture.Scope.Catalog.ListAsync());

        Assert.Equal(snapshot, fixture.Scope.Records.CaptureReviewState(restored));
        Assert.Equal(snapshot, fixture.Scope.Records.CaptureReviewState(stored));
        Assert.False(restored.IsReviewed);
        Assert.Equal("new note", restored.Description);
        Assert.Equal("new tag", restored.Tags);
        Assert.Equal(image.StoredPath, restored.StoredPath);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(6)]
    public async Task Undo_ValidatesTheSnapshotBeforeAccessingTheVault(int rating)
    {
        using var fixture = new TestVault();

        var invalidRating = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Scope.Records.RestoreReviewStateAsync("image", new(false, false, false, rating)));
        AsserterExceptionContract.AssertMessageContains(
            [rating.ToString(System.Globalization.CultureInfo.InvariantCulture), "rating", "0", "5"], invalidRating.Message);

        Assert.False(Directory.Exists(fixture.Root));
    }

    [Fact]
    public async Task EditProjection_UsesTheSameDomainRulesAsPersistedUpdates()
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var image = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "projection.png", "folder");
        ImageRecordEdit Edit(ImageRecordEdit edit) => edit with { Rating = 4, IsFavorite = true, Collections = ["collection"] };

        var projected = fixture.Scope.Records.ApplyEdit(image, Edit);
        await fixture.Scope.Records.UpdateAsync(image.Id, Edit);
        var stored = Assert.Single(await fixture.Scope.Catalog.ListAsync());

        Assert.Equal(4, projected.Rating);
        Assert.True(projected.IsFavorite);
        Assert.True(projected.IsReviewed);
        Assert.Equal(["collection"], projected.Collections.ToArray());
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(stored, FixtureJson.Default.ImageRecord),
            System.Text.Json.JsonSerializer.Serialize(projected, FixtureJson.Default.ImageRecord));
        Assert.False(image.IsReviewed);
        Assert.Empty(image.Collections);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void CollectionChanges_RejectInvalidBoundaryValuesWithoutAccessingTheVault(string collection)
    {
        using var fixture = new TestVault();
        var image = new ImageRecord();

        var expectedPhrases = new[] { $"'{collection}'", "collection", "1", "80" };
        var error = Assert.Throws<InvalidOperationException>(() =>
            fixture.Scope.Records.ApplyEdit(image, edit => edit with { Collections = [collection] }));
        AsserterExceptionContract.AssertMessageContains(expectedPhrases, error.Message);
        Assert.Empty(image.Collections);
        Assert.False(Directory.Exists(fixture.Root));
    }

    [Fact]
    public async Task Curation_WhenRatingOrDeletionMarkIsApplied_PersistsAsReviewed()
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var rated = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(30, 20)), "rated.png", "folder");
        var marked = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(20, 10)), "marked.png", "folder");

        await fixture.Scope.Records.UpdateAsync(rated.Id, image => image with { Rating = 3 });
        await fixture.Scope.Records.UpdateAsync(marked.Id, image => image with { IsMarkedForDeletion = true });

        var stored = (await fixture.Scope.Catalog.ListAsync()).ToDictionary(image => image.Id);
        Assert.True(stored[rated.Id].IsReviewed);
        Assert.True(stored[marked.Id].IsReviewed);
    }

    [Fact]
    public async Task Review_WhenUndoIsApplied_RestoresCurationWithoutChangingNotesOrFiles()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var record = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "undo.png", "folder");
        await fixture.Scope.Records.UpdateAsync(record.Id, image => image with { Rating = 3, IsFavorite = true, Tags = "original" });
        var before = fixture.Scope.Records.CaptureReviewState(Assert.Single(await fixture.Scope.Catalog.ListAsync()));
        // Act
        await fixture.Scope.Records.UpdateAsync(record.Id, image => fixture.Scope.Records.ApplyReviewDecision(image, ReviewAction.MarkDeletion));
        await fixture.Scope.Records.UpdateAsync(record.Id, image => image with { Description = "New note" });
        await fixture.Scope.Records.RestoreReviewStateAsync(record.Id, before);
        // Assert
        var restored = Assert.Single(await fixture.Scope.Catalog.ListAsync());
        Assert.Equal(before, fixture.Scope.Records.CaptureReviewState(restored));
        Assert.Equal("original", restored.Tags);
        Assert.Equal("New note", restored.Description);
        Assert.True(File.Exists(restored.StoredPath));
    }

    [Theory]
    [InlineData(ReviewAction.Keep)]
    [InlineData(ReviewAction.Favorite)]
    [InlineData(ReviewAction.MarkDeletion)]
    [InlineData(ReviewAction.Rate)]
    // Every action should mark the item reviewed while preserving the original file.
    public async Task ReviewDecision_WhenActionIsApplied_PersistsWithoutRemovingFiles(ReviewAction action)
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var record = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "review.png", "folder");
        // Act
        await fixture.Scope.Records.UpdateAsync(record.Id, image => fixture.Scope.Records.ApplyReviewDecision(image, action, 4));

        // Assert
        var stored = Assert.Single(await fixture.Scope.Catalog.ListAsync());
        Assert.True(stored.IsReviewed);
        Assert.Equal(action == ReviewAction.MarkDeletion, stored.IsMarkedForDeletion);
        Assert.Equal(action == ReviewAction.Favorite, stored.IsFavorite);
        Assert.Equal(action == ReviewAction.Rate ? 4 : 0, stored.Rating);
        Assert.True(File.Exists(stored.StoredPath));
    }

    [Fact]
    public void ReviewDecision_WhenDeletionIsRevisedToKeep_UnmarksWithoutErasingOtherCuration()
    {
        // Arrange
        using var fixture = new TestVault();
        var record = new ImageRecordEdit(new ImageRecord { Rating = 5, IsFavorite = true, IsMarkedForDeletion = true });

        // Act
        record = fixture.Scope.Records.ApplyReviewDecision(record, ReviewAction.Keep);

        // Assert
        Assert.True(record.IsReviewed);
        Assert.False(record.IsMarkedForDeletion);
        Assert.True(record.IsFavorite);
        Assert.Equal(5, record.Rating);
    }

    [Fact]
    public void ReviewDecision_WhenRatingOrActionIsInvalid_ExplainsValidationAndPreservesState()
    {
        // Arrange
        using var fixture = new TestVault();
        var record = new ImageRecordEdit(new ImageRecord());

        // Act
        var ratingError = Record.Exception(() => fixture.Scope.Records.ApplyReviewDecision(record, ReviewAction.Rate, 0));
        var reviewedAfterInvalidRating = record.IsReviewed;
        var actionError = Record.Exception(() => fixture.Scope.Records.ApplyReviewDecision(record, (ReviewAction)99));

        // Assert
        Assert.IsType<InvalidOperationException>(ratingError);
        Assert.Contains("Rating 0", ratingError!.Message, StringComparison.Ordinal);
        Assert.Contains("between 1 and 5", ratingError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(reviewedAfterInvalidRating);
        Assert.False(record.IsReviewed);
        Assert.IsType<InvalidOperationException>(actionError);
        Assert.Contains("99", actionError!.Message, StringComparison.Ordinal);
        Assert.Contains("Keep", actionError.Message, StringComparison.Ordinal);
        Assert.Contains("Favorite", actionError.Message, StringComparison.Ordinal);
        Assert.Contains("MarkDeletion", actionError.Message, StringComparison.Ordinal);
        Assert.Contains("Rate", actionError.Message, StringComparison.Ordinal);
    }
}
