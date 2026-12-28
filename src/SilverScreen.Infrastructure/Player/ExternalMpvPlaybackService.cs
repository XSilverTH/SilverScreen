using System.ComponentModel;
using System.Diagnostics;
using Serilog;
using SilverScreen.Core.Account.Session;
using SilverScreen.Core.Common;
using SilverScreen.Core.Player;
using SilverScreen.Core.Preferences;

namespace SilverScreen.Infrastructure.Player;

public sealed class ExternalMpvPlaybackService(
    IPreferencesService preferencesService,
    PlaybackCoordinator playbackCoordinator,
    IYouTubeMediaResolver? mediaResolver = null)
    : IPlaybackService, IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<ExternalMpvPlaybackService>();
    private static readonly TimeSpan YtdlHookFailureWindow = TimeSpan.FromSeconds(15);
    private readonly Dictionary<long, MpvIpcPlaybackObserver> _activeObservers = [];
    private readonly Lock _activeObserversLock = new();

    private readonly PlaybackCoordinator _coordinator =
        playbackCoordinator ?? throw new ArgumentNullException(nameof(playbackCoordinator));

    private readonly bool _ownsCoordinator;

    private readonly IPreferencesService _preferencesService =
        preferencesService ?? throw new ArgumentNullException(nameof(preferencesService));

    private bool _disposed;

    internal ExternalMpvPlaybackService(
        IPreferencesService preferencesService,
        ICookieFileProvider? cookieFileProvider = null,
        IPlaybackPresenceService? playbackPresenceService = null,
        IYouTubePlaybackTelemetryService? playbackTelemetryService = null,
        IYouTubeMediaResolver? mediaResolver = null)
        : this(
            preferencesService,
            new PlaybackCoordinator(cookieFileProvider, playbackPresenceService, playbackTelemetryService),
            mediaResolver)
    {
        _ownsCoordinator = true;
    }

    public void Dispose()
    {
        lock (_activeObserversLock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var observer in _activeObservers.Values) observer.Dispose();
            _activeObservers.Clear();
        }

        if (_ownsCoordinator)
            _coordinator.Dispose();
    }

    public Task<string> PlayAsync(PlaybackRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Videos.IsDefaultOrEmpty
            ? Task.FromResult(PlaybackRequest.EmptyQueueMessage)
            : LaunchMpvAsync(request, false);
    }

    private async Task<string> LaunchMpvAsync(
        PlaybackRequest request,
        bool isFallbackRetry,
        IReadOnlyList<string>? extraArguments = null,
        IReadOnlyList<string>? playbackUrls = null)
    {
        CookieFileLease? cookieFile = null;
        DirectoryInfo? ipcDirectory = null;
        var activeOptions = GetActiveOptions();

        try
        {
            cookieFile = _coordinator.AcquireCookieFileLease();
            ipcDirectory = Directory.CreateTempSubdirectory(ApplicationPaths.Slug + "-mpv-");
            var ipcEndpoint = Path.Combine(ipcDirectory.FullName, "mpv.sock");

            var command = MpvCommandBuilder.Build(request, activeOptions, cookieFile?.Path, ipcEndpoint, playbackUrls);
            if (extraArguments is { Count: > 0 })
                command = command with { Arguments = [.. command.Arguments, .. extraArguments] };
            Logger.Debug(
                "Launching MPV. ExecutablePath: {ExecutablePath}; TempCookiesProvided: {TempCookiesProvided}; VideoCount: {VideoCount}; StartIndex: {StartIndex}",
                command.ExecutablePath, cookieFile is not null, request.Videos.Length, request.EffectiveStartIndex);

            var startInfo = MpvCommandBuilder.BuildStartInfo(command);
            var launchTimestamp = DateTimeOffset.UtcNow;
            var started = await Task.Run(() =>
            {
                lock (_activeObserversLock)
                {
                    return _disposed ? null : Process.Start(startInfo);
                }
            }).ConfigureAwait(false);
            if (started is null)
            {
                Logger.Warning("MPV process start returned no process");
                return RuntimeDependencyGuidance.MpvUnavailable(activeOptions.MpvExecutablePath);
            }

            _ = DrainProcessOutputAsync(started);
            Logger.Debug("MPV process started. ProcessId: {ProcessId}", TryGetProcessId(started));
            var playbackId = RegisterActivePlayback(request);
            var observer = new MpvIpcPlaybackObserver(started, ipcEndpoint, ipcDirectory,
                state => UpdateActivePlayback(playbackId, state));
            AttachObserver(playbackId, observer);

            // Ownership transfers to observer and exit watcher.
            ipcDirectory = null;
            var cookieFileForProcess = cookieFile;
            cookieFile = null;

            ObserveProcessExitAsync(started, cookieFileForProcess, playbackId, request, launchTimestamp,
                isFallbackRetry).FireAndForget(Logger);

            return "Opening in MPV.";
        }
        catch (Win32Exception ex)
        {
            Logger.Warning(ex, "MPV process start failed");
            return RuntimeDependencyGuidance.MpvUnavailable(activeOptions.MpvExecutablePath);
        }
        catch (InvalidOperationException ex)
        {
            Logger.Warning(ex, "MPV playback request rejected");
            return DiagnosticSanitizer.Sanitize(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warning(ex, "MPV temporary file setup failed");
            return "Could not prepare temporary files for MPV playback. Try again.";
        }
        finally
        {
            CleanupCookieLease(cookieFile, "MPV launch did not transfer ownership");
            CleanupIpcDirectory(ipcDirectory);
        }
    }

    private PlaybackOptions GetActiveOptions()
    {
        var prefs = _preferencesService.GetPreferences();
        return new PlaybackOptions
        {
            MpvExecutablePath = string.IsNullOrWhiteSpace(prefs.MpvExecutablePath)
                ? AppPreferences.DefaultMpvExecutablePath
                : prefs.MpvExecutablePath.Trim(),
            VideoQuality = prefs.Quality.ToPersistedString(),
            PreferredCodec = prefs.PreferredCodec,
            Fullscreen = prefs.OpenInFullscreen,
            AutoAdvanceNextVideo = prefs.AutoAdvanceNextVideo,
            ExternalMpvEnabled = true
        };
    }

    internal long RegisterActivePlayback(PlaybackRequest request)
    {
        return _coordinator.RegisterActivePlayback(request);
    }

    internal void UpdateActivePlayback(long playbackId, PlaybackPresenceState state)
    {
        _coordinator.UpdateActivePlayback(playbackId, state);
    }

    private void AttachObserver(long playbackId, MpvIpcPlaybackObserver observer)
    {
        lock (_activeObserversLock)
        {
            if (_disposed)
            {
                observer.Dispose();
                return;
            }

            _activeObservers[playbackId] = observer;
        }
    }

    internal void CompleteActivePlayback(long playbackId)
    {
        lock (_activeObserversLock)
        {
            if (_activeObservers.Remove(playbackId, out var observer)) observer.Dispose();
        }

        _coordinator.CompleteActivePlayback(playbackId);
    }

    private static async Task DrainProcessOutputAsync(Process process)
    {
        try
        {
            await Task.WhenAll(process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync())
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Diagnostics from mpv are intentionally discarded; they may contain credential-bearing URLs.
        }
    }

    private async Task ObserveProcessExitAsync(
        Process process,
        IDisposable? cookieFileLease,
        long playbackId,
        PlaybackRequest request,
        DateTimeOffset launchTimestamp,
        bool isFallbackRetry)
    {
        int? exitCode;
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed while waiting for MPV process exit");
        }
        finally
        {
            exitCode = TryGetExitCode(process);
            CompleteActivePlayback(playbackId);
            Logger.Information("MPV process exited. ProcessId: {ProcessId}; ExitCode: {ExitCode}",
                TryGetProcessId(process), exitCode);
            CleanupCookieLease(cookieFileLease, "MPV process exited");
            try
            {
                process.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "Failed to dispose MPV process instance");
            }
        }

        await MaybeRetryWithFallbackAsync(request, exitCode, launchTimestamp, isFallbackRetry)
            .ConfigureAwait(false);
    }

    private async Task MaybeRetryWithFallbackAsync(
        PlaybackRequest request,
        int? exitCode,
        DateTimeOffset launchTimestamp,
        bool isFallbackRetry)
    {
        if (isFallbackRetry || exitCode is null or 0 ||
            DateTimeOffset.UtcNow - launchTimestamp > YtdlHookFailureWindow ||
            mediaResolver is null || request.Videos.IsDefaultOrEmpty)
            return;

        var videoId = NormalizeToVideoId(request.Videos[request.EffectiveStartIndex].Id);
        if (videoId is null)
        {
            Logger.Warning("Skipping MPV fallback retry: invalid video ID");
            return;
        }

        Logger.Warning("MPV exited quickly with code {ExitCode}; attempting native fallback resolution", exitCode);

        YouTubeMediaResolutionResult fallback;
        try
        {
            fallback = await mediaResolver.ResolveStockMediaAsync(videoId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "MPV fallback resolution threw unexpectedly");
            return;
        }

        if (fallback is not YouTubeMediaResolutionResult.Success(var media) ||
            string.IsNullOrWhiteSpace(media.VideoUrl))
        {
            var statusMessage = fallback is YouTubeMediaResolutionResult.Failure(var message)
                ? message
                : "Media is unavailable for this video.";
            Logger.Warning("MPV fallback resolution failed: {Status}", statusMessage);
            return;
        }

        if (media.AvailableAt is { } availableAt &&
            !await WaitForFallbackAvailabilityAsync(availableAt, TimeProvider.System).ConfigureAwait(false))
        {
            Logger.Warning("MPV fallback stream is still unavailable; skipping fallback relaunch");
            return;
        }

        Logger.Information("MPV fallback resolved direct media; relaunching once");
        var retryPlaybackUrls = MpvCommandBuilder.GetPlaybackUrls(request).ToArray();
        retryPlaybackUrls[request.EffectiveStartIndex] = media.VideoUrl;
        var extraArgs = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(media.AudioUrl))
            extraArgs.Add($"--audio-file={media.AudioUrl}");
        if (!string.IsNullOrWhiteSpace(media.UserAgent))
            extraArgs.Add($"--user-agent={media.UserAgent}");
        if (Volatile.Read(ref _disposed))
            return;

        var status = await LaunchMpvAsync(request, true, extraArgs.Count > 0 ? extraArgs : null, retryPlaybackUrls)
            .ConfigureAwait(false);
        Logger.Information("MPV fallback relaunch finished: {Status}", status);
    }

    internal static async Task<bool> WaitForFallbackAvailabilityAsync(
        DateTimeOffset availableAt, TimeProvider timeProvider)
    {
        var availabilityDelay = availableAt - timeProvider.GetUtcNow();
        if (availabilityDelay <= TimeSpan.Zero)
            return true;

        var boundedDelay = availabilityDelay > TimeSpan.FromSeconds(30)
            ? TimeSpan.FromSeconds(30)
            : availabilityDelay;
        await Task.Delay(boundedDelay, timeProvider).ConfigureAwait(false);
        return timeProvider.GetUtcNow() >= availableAt;
    }

    private static string? NormalizeToVideoId(string? videoIdOrUrl)
    {
        if (string.IsNullOrWhiteSpace(videoIdOrUrl))
            return null;
        var text = videoIdOrUrl.Trim();
        if (PlaybackRequest.LooksLikeYouTubeVideoId(text))
            return text;
        return YouTubeUrlParser.Parse(text) switch
        {
            YouTubeUrlParseResult.Video(var videoId) => videoId,
            YouTubeUrlParseResult.Shorts(var videoId) => videoId,
            _ => null
        };
    }

    private static void CleanupCookieLease(IDisposable? cookieFileLease, string reason)
    {
        if (cookieFileLease is null) return;
        try
        {
            cookieFileLease.Dispose();
            Logger.Debug("Cleaned up temporary MPV cookie lease ({Reason})", reason);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to clean up temporary MPV cookie file ({Reason})", reason);
        }
    }

    private static int? TryGetExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch
        {
            return null;
        }
    }

    private static int? TryGetProcessId(Process process)
    {
        try
        {
            return process.Id;
        }
        catch
        {
            return null;
        }
    }

    private static void CleanupIpcDirectory(DirectoryInfo? directory)
    {
        if (directory is null) return;
        try
        {
            if (directory.Exists) directory.Delete(true);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to clean up MPV IPC directory {Directory}", directory.FullName);
        }
    }
}