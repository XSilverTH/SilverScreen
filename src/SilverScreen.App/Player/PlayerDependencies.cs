using SilverScreen.Account.Profile;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Player.Comments;
using SilverScreen.Core.Player.Live;
using SilverScreen.Core.Preferences;
using SilverScreen.Core.Queue;

namespace SilverScreen.Player;

/// <summary>
///     Services and dependencies required by <see cref="PlayerViewModel" /> and embedded player views.
///     <para>
///         <see cref="PlaybackCoordinator" /> owns cross-window process/telemetry/presence tracking, while
///         <see cref="PlayerViewModel" /> owns the single embedded player's reactive state and sidecars.
///     </para>
/// </summary>
// ReSharper disable once ClassNeverInstantiated.Global
public sealed record PlayerDependencies(
    IPreferencesService Preferences,
    PlaybackCoordinator PlaybackCoordinator,
    IYouTubePlaybackProgressService PlaybackProgress,
    IVideoEngagementService VideoEngagement,
    IYouTubeRatingService YouTubeRating,
    ISponsorBlockService SponsorBlock,
    ISessionService Session,
    IYouTubeCommentService Comments,
    IYouTubeMediaResolver MediaResolver,
    IQueueService Queue,
    IThumbnailService Thumbnails,
    ILibraryService? Library = null,
    IDownloadService? Downloads = null,
    AccountViewModel? Account = null,
    INotificationService? Notifications = null,
    IOfflineModeService? OfflineMode = null,
    ILiveStreamService? LiveStream = null,
    ILiveChatService? LiveChat = null,
    ILiveRecordingService? LiveRecording = null);