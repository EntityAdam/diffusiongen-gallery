using Gallery.Core.Models;

namespace Gallery.Core.Services;

// Bound to one unlocked vault generation. Never reacquire a key from a later unlock.
public sealed class VisionCheckpointSession
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim reviewGate = new(1, 1);
    private readonly Func<VisionCheckpoint, Task> save;
    private readonly Func<VisionDraft, VisionCheckpoint, Task<ImageRecord>> approve;
    public CancellationToken RevocationToken { get; }
    public VisionCheckpoint State { get; private set; }

    internal VisionCheckpointSession(VisionCheckpoint visionCheckpoint, CancellationToken revocationToken,
        Func<VisionCheckpoint, Task> save, Func<VisionDraft, VisionCheckpoint, Task<ImageRecord>> approve)
    {
        State = visionCheckpoint;
        RevocationToken = revocationToken;
        this.save = save;
        this.approve = approve;
    }

    public async Task UpdateAsync(Func<VisionCheckpoint, VisionCheckpoint> update)
    {
        await gate.WaitAsync(RevocationToken);
        try
        {
            RevocationToken.ThrowIfCancellationRequested();
            var visionCheckpoint = update(State);
            await save(visionCheckpoint);
            RevocationToken.ThrowIfCancellationRequested();
            State = visionCheckpoint;
        }
        finally { gate.Release(); }
    }

    public Task StageAsync(VisionDraft visionDraft) => UpdateAsync(visionCheckpoint => StageDraftAndDequeue(visionCheckpoint, visionDraft));

    private static VisionCheckpoint StageDraftAndDequeue(VisionCheckpoint visionCheckpoint, VisionDraft visionDraft) => visionCheckpoint with
    {
        Drafts = [.. visionCheckpoint.Drafts.Where(item => item.Id != visionDraft.Id || item.TagsOnly != visionDraft.TagsOnly), visionDraft],
        Queue = [.. visionCheckpoint.Queue.Where(item => item.Id != visionDraft.Id || item.TagsOnly != visionDraft.TagsOnly)]
    };

    public Task DismissAsync(string id, bool tagsOnly = false) => UpdateAsync(visionCheckpoint => visionCheckpoint with
    {
        Drafts = [.. visionCheckpoint.Drafts.Where(visionDraft => visionDraft.Id != id || visionDraft.TagsOnly != tagsOnly)]
    });

    public Task<ImageRecord?> ApproveDraftAsync(VisionDraft expected) => ReviewAsync<ImageRecord?>(async () =>
    {
        await gate.WaitAsync(RevocationToken);
        try
        {
            RevocationToken.ThrowIfCancellationRequested();
            var draft = State.Drafts.FirstOrDefault(item => item.Id == expected.Id && item.TagsOnly == expected.TagsOnly);
            if (draft is null) return null;
            if (draft != expected)
                throw new InvalidOperationException("This suggestion changed. Refresh it before accepting.");

            var visionCheckpoint = State with { Drafts = [.. State.Drafts.Where(item => item != draft)] };
            var imageRecord = await approve(draft, visionCheckpoint);
            RevocationToken.ThrowIfCancellationRequested();
            State = visionCheckpoint;
            return imageRecord;
        }
        finally { gate.Release(); }
    });

    public Task<bool> DismissDraftAsync(VisionDraft visionDraft) => ReviewAsync(async () =>
    {
        if (!State.Drafts.Contains(visionDraft)) return false;
        await RemoveDraftAsync(visionDraft);
        return true;
    });

    public Task<int> DiscardFullDraftsAsync() => ReviewAsync(async () =>
    {
        var discardedFullDraftCount = 0;
        await UpdateAsync(visionCheckpoint =>
        {
            var transition = DiscardFullDrafts(visionCheckpoint);
            discardedFullDraftCount = transition.Count;
            return transition.Checkpoint;
        });
        return discardedFullDraftCount;
    });

    private static (VisionCheckpoint Checkpoint, int Count) DiscardFullDrafts(VisionCheckpoint visionCheckpoint)
    {
        var discardedFullDraftCount = visionCheckpoint.Drafts.Count(visionDraft => !visionDraft.TagsOnly);
        return (visionCheckpoint with { Drafts = [.. visionCheckpoint.Drafts.Where(visionDraft => visionDraft.TagsOnly)] }, discardedFullDraftCount);
    }

    public Task UpdateDraftTagsAsync(string previousName, string? name) =>
        UpdateAsync(visionCheckpoint => RewriteDraftTags(visionCheckpoint, previousName, name));

    private static VisionCheckpoint RewriteDraftTags(VisionCheckpoint visionCheckpoint, string previousName, string? name) =>
        visionCheckpoint with { Drafts = [.. visionCheckpoint.Drafts.Select(visionDraft => RewriteDraftTags(visionDraft, previousName, name))] };

    private static VisionDraft RewriteDraftTags(VisionDraft visionDraft, string previousName, string? name) =>
        visionDraft with { Tags = RewriteTags(visionDraft.Tags, previousName, name) };

    private static string RewriteTags(string tags, string previousName, string? name) =>
        string.Join(", ", tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(tag => tag.Equals(previousName, StringComparison.OrdinalIgnoreCase) ? name : tag)
            .Where(tag => tag is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase));

    private Task RemoveDraftAsync(VisionDraft visionDraft) => UpdateAsync(visionCheckpoint => visionCheckpoint with
    {
        Drafts = [.. visionCheckpoint.Drafts.Where(item => item != visionDraft)]
    });

    private async Task<T> ReviewAsync<T>(Func<Task<T>> review)
    {
        await reviewGate.WaitAsync(RevocationToken);
        try
        {
            RevocationToken.ThrowIfCancellationRequested();
            return await review();
        }
        finally { reviewGate.Release(); }
    }
}
