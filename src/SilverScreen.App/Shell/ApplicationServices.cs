using Giral;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog;
using SilverScreen.Account.Auth;
using SilverScreen.Account.Profile;
using SilverScreen.Browsing.Components;
using SilverScreen.Browsing.Home;
using SilverScreen.Browsing.Search;
using SilverScreen.Common;
using SilverScreen.Core.Account.Profile;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Browsing.History;
using SilverScreen.Core.Browsing.Home;
using SilverScreen.Core.Browsing.Posts;
using SilverScreen.Core.Browsing.Search;
using SilverScreen.Core.Browsing.Subscriptions;
using SilverScreen.Core.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Player;
using SilverScreen.Core.Player.Comments;
using SilverScreen.Core.Player.Live;
using SilverScreen.Core.Preferences;
using SilverScreen.Core.Queue;
using SilverScreen.Infrastructure.Account.Profile;
using SilverScreen.Infrastructure.Account.Session;
using SilverScreen.Infrastructure.Browsing.Channel;
using SilverScreen.Infrastructure.Browsing.History;
using SilverScreen.Infrastructure.Browsing.Home;
using SilverScreen.Infrastructure.Browsing.Posts;
using SilverScreen.Infrastructure.Browsing.Search;
using SilverScreen.Infrastructure.Browsing.Subscriptions;
using SilverScreen.Infrastructure.Common;
using SilverScreen.Infrastructure.Domain;
using SilverScreen.Infrastructure.Downloads;
using SilverScreen.Infrastructure.Player;
using SilverScreen.Infrastructure.Player.Comments;
using SilverScreen.Infrastructure.Player.Live;
using SilverScreen.Infrastructure.Preferences;
using SilverScreen.Infrastructure.Queue;
using SilverScreen.Infrastructure.YouTube;
using SilverScreen.Queue;

namespace SilverScreen.Shell;

/// <summary>Registers SilverScreen's domain, infrastructure, and window-scoped presentation services.</summary>
public static class ApplicationServiceCollectionExtensions
{
    public static IServiceCollection AddSilverScreenServices(
        this IServiceCollection services,
        ApplicationConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // --- Application-wide singletons (domain & infrastructure) ---
        services.AddSingleton(configuration);
        services.AddSilverScreenHttpClients();
        services.TryAddSingleton<IPreferencesService, FilePreferencesService>();
        services.AddSingleton<INetworkAvailabilityMonitor, GioNetworkAvailabilityMonitor>();
        services.AddSingleton<IOfflineModeService, OfflineModeService>();
        services.AddSingleton<IWindowStateStore, PreferencesWindowStateStore>();
        services.AddSingleton<IQueueService, QueueService>();

        services.AddSingleton<SecretServiceSessionService>(_ => new SecretServiceSessionService());
        services.AddSingleton<ISessionService>(static provider =>
            provider.GetRequiredService<SecretServiceSessionService>());
        services.AddSingleton<ISecretServiceAvailability>(static provider =>
            provider.GetRequiredService<SecretServiceSessionService>());
        services.AddSingleton<ICookieFileProvider>(static provider =>
            provider.GetRequiredService<SecretServiceSessionService>());

        services.AddSingleton<YouTubeClientProvider>();
        services.AddSingleton<IYouTubeClientProvider>(static provider =>
            provider.GetRequiredService<YouTubeClientProvider>());
        services.AddSingleton<IAccountProfileService, YoutubeApiAccountProfileService>();
        services.AddSingleton<IPlaybackPresenceService>(static provider =>
            new DiscordPresenceService(
                provider.GetRequiredService<IPreferencesService>(),
                provider.GetRequiredService<ApplicationConfiguration>().DiscordApplicationId));
        services.AddSingleton<IWatchHistoryPauseState, WatchHistoryPauseState>();
        services.AddSingleton<IYouTubePlaybackTelemetryService, YouTubePlaybackTelemetryService>();
        services.AddSingleton<PlaybackCoordinator>();
        services.AddSingleton<IYouTubePlaybackProgressService, YoutubeApiPlaybackProgressService>();
        services.AddSingleton<IPlaybackService, ExternalMpvPlaybackService>();

        services.AddSingleton<ISearchService, YoutubeApiSearchService>();
        services.AddSingleton<ISearchSuggestionService, YoutubeApiSearchSuggestionService>();
        services.AddSingleton<IChannelService, YoutubeApiChannelService>();
        services.AddSingleton<IPostService, YoutubeApiPostService>();
        services.AddSingleton<IVideoEngagementService>(static provider =>
            new ReturnYouTubeDislikeService(
                provider.GetRequiredService<IHttpClientFactory>(),
                provider.GetRequiredService<IPreferencesService>()));
        services.AddSingleton<IYouTubeRatingService, YoutubeApiRatingService>();
        services.AddSingleton<ISponsorBlockService>(static provider =>
            new SponsorBlockService(provider.GetRequiredService<IHttpClientFactory>()));
        services.AddSingleton<YouTubeRichSubtitleService>(static provider =>
            new YouTubeRichSubtitleService(provider.GetRequiredService<IYouTubeClientProvider>()));
        services.AddSingleton<IExternalSubtitlePreparer>(static provider =>
            provider.GetRequiredService<YouTubeRichSubtitleService>());
        services.AddSingleton<ISubtitleDownloadService>(static provider =>
            provider.GetRequiredService<YouTubeRichSubtitleService>());
        services.AddSingleton<IThumbnailService>(static provider =>
            new ThumbnailCacheService(provider.GetRequiredService<IHttpClientFactory>()));
        services.AddSingleton<ILibraryService, JsonLibraryService>();
        services.AddSingleton<YoutubeApiMediaResolver>();
        services.AddSingleton<IYouTubeMediaResolver>(static provider =>
            provider.GetRequiredService<YoutubeApiMediaResolver>());
        services.AddSingleton<DownloadCoordinatorService>();
        services.AddSingleton<IDownloadService>(static provider =>
            provider.GetRequiredService<DownloadCoordinatorService>());
        services.AddSingleton<IYouTubeCommentService, YoutubeApiCommentService>();
        services.AddSingleton<ILiveStreamService, YoutubeApiLiveStreamService>();
        services.AddSingleton<ILiveChatService, YoutubeApiLiveChatService>();
        services.AddSingleton<ILiveRecordingService, YoutubeApiLiveRecordingService>();
        services.AddSingleton<IAuthenticatedHomeFeedService, YoutubeApiHomeFeedService>();
        services.AddSingleton<IAuthenticatedHistoryService, YoutubeApiHistoryService>();
        services.AddSingleton<IAuthenticatedSubscriptionsService, YoutubeApiSubscriptionsService>();
        services.AddSingleton<HomeFeedCoordinator>();
        services.AddSingleton<RuntimeDependencyDiagnostics>();
        services.AddSingleton<INativeAuthService, NativeAuthService>();
        // --- Window-scoped presentation services (one isolated set per MainWindow) ---
        services.AddScoped<PlayerDependencies>();
        services.AddScoped(static provider =>
            new Lazy<PlayerDependencies>(provider.GetRequiredService<PlayerDependencies>));
        services.AddScoped<NotificationService>();
        services.AddScoped<INotificationService>(static provider =>
            provider.GetRequiredService<NotificationService>());
        services.AddScoped<ShellNavigator>();
        services.AddScoped<INavigationService>(static provider =>
            provider.GetRequiredService<ShellNavigator>());
        services.AddScoped<ShellRefreshCoordinator>();
        services.AddScoped<IShellRefreshCoordinator>(static provider =>
            provider.GetRequiredService<ShellRefreshCoordinator>());
        services.AddScoped<WindowEmbeddedPlayerPresenter>();
        services.AddScoped<IEmbeddedPlayerPresenter>(static provider =>
            provider.GetRequiredService<WindowEmbeddedPlayerPresenter>());
        services.AddScoped<IPlaybackModeRoutingService>(static provider =>
            new PlaybackModeRoutingService(
                provider.GetRequiredService<IPreferencesService>(),
                provider.GetRequiredService<IPlaybackService>(),
                provider.GetRequiredService<IEmbeddedPlayerPresenter>(),
                provider.GetRequiredService<ILibraryService>(),
                provider.GetRequiredService<INotificationService>()));
        services.AddScoped<AccountViewModel>(static provider =>
        {
            var dispatcher = provider.GetService<IUiDispatcher>();
            Action<Action>? dispatch = dispatcher is not null ? dispatcher.TryDispatch : null;
            return new AccountViewModel(
                provider.GetRequiredService<IAccountProfileService>(),
                provider.GetRequiredService<ISessionService>(),
                dispatch,
                provider.GetRequiredService<IPreferencesService>(),
                provider.GetRequiredService<IWatchHistoryPauseState>(),
                provider.GetRequiredService<IOfflineModeService>());
        });
        services.AddScoped<QueueViewModel>(static provider => new QueueViewModel(
            provider.GetRequiredService<IQueueService>(),
            provider.GetRequiredService<IPlaybackModeRoutingService>()));
        services.AddScoped<SearchViewModel>(static provider =>
        {
            var nav = provider.GetRequiredService<INavigationService>();
            var vm = new SearchViewModel(
                provider.GetRequiredService<ISearchService>(),
                provider.GetRequiredService<IPlaybackModeRoutingService>(),
                provider.GetRequiredService<ISearchSuggestionService>())
            {
                OpenChannelRequested = channelTarget =>
                {
                    var url = channelTarget.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                        ? channelTarget
                        : $"https://www.youtube.com/{channelTarget.TrimStart('/')}";
                    nav.NavigateToChannel(url);
                    return Task.CompletedTask;
                },
                OpenPostRequested = postId =>
                {
                    nav.NavigateToPost(postId);
                    return Task.CompletedTask;
                }
            };
            return vm;
        });
        services.AddScoped<VideoCardServices>(static provider => new VideoCardServices(
            provider.GetRequiredService<IThumbnailService>(),
            provider.GetRequiredService<INavigationService>(),
            provider.GetRequiredService<IPlaybackModeRoutingService>(),
            provider.GetRequiredService<IQueueService>(),
            provider.GetRequiredService<INotificationService>(),
            provider.GetRequiredService<ILibraryService>(),
            provider.GetRequiredService<IDownloadService>(),
            provider.GetRequiredService<IPreferencesService>()));

        return services;
    }
}

/// <summary>Builds a standalone service provider (primarily for unit testing).</summary>
public static class ApplicationComposition
{
    public static ServiceProvider CreateServiceProvider(ApplicationConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return new ServiceCollection()
            .AddSilverScreenServices(configuration)
            .BuildServiceProvider(new ServiceProviderOptions
            {
#if DEBUG
                ValidateOnBuild = true,
                ValidateScopes = true
#endif
            });
    }

    internal static void SweepStaleTemporaryFiles()
    {
        try
        {
            TemporaryCookieFile.SweepStale();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Stale temporary file sweep failed at startup");
        }
    }
}