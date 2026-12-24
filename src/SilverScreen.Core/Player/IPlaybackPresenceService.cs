namespace SilverScreen.Core.Player;

public sealed record PlaybackPresenceState(
    int PlaylistIndex,
    TimeSpan Position,
    TimeSpan Duration,
    bool IsPaused,
    double Speed,
    DateTimeOffset ObservedAt)
{
    public static PlaybackPresenceState CreateInitial(DateTimeOffset observedAt) =>
        new(0, TimeSpan.Zero, TimeSpan.Zero, true, 1, observedAt);
}

public interface IPlaybackPresenceService : IDisposable
{
    void SetPlaybackState(PlaybackRequest request, PlaybackPresenceState state);
    void Clear();
}
