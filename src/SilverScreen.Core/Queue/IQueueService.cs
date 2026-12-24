using SilverScreen.Core.Domain;

namespace SilverScreen.Core.Queue;

public sealed record QueueItem(Guid Id, VideoSummary Video);

/// <summary>List-owner contract for the mutable, ordered, in-memory playback queue.</summary>
public interface IQueueService
{
    IReadOnlyList<QueueItem> Items { get; }

    TimeSpan TotalDuration { get; }
    event EventHandler? Changed;

    QueueItem Add(VideoSummary video);

    void Move(Guid itemId, int destinationIndex);

    void Remove(Guid itemId);

    void Clear();

    void Replace(IEnumerable<VideoSummary> videos);
}