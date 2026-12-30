using Giral;
using SilverScreen.Core.Player;

namespace SilverScreen.Shell;

/// <summary>
///     Window-scoped bridge between <see cref="IPlaybackModeRoutingService" /> and the lazily-mounted
///     <see cref="EmbeddedPlayerView" /> inside <see cref="MainWindow" />.
/// </summary>
public sealed class WindowEmbeddedPlayerPresenter : IEmbeddedPlayerPresenter
{
    private EmbeddedPlayerView? _attached;
    private IUiDispatcher? _dispatcher;
    private Func<Task<EmbeddedPlayerView?>>? _ensurePlayer;
    private EventHandler? _playbackStateChanged;

    public bool HasMedia => _attached?.HasMedia ?? false;
    public bool HasActiveSession => _attached?.HasActiveSession ?? false;
    public bool IsPaused => _attached?.IsPaused ?? true;
    public bool IsEnded => _attached?.IsEnded ?? false;
    public NowPlayingSnapshot NowPlaying => _attached?.NowPlaying ?? NowPlayingSnapshot.Empty;

    public event EventHandler? PlaybackStateChanged
    {
        add => _playbackStateChanged += value;
        remove => _playbackStateChanged -= value;
    }

    public async Task<string> PresentAsync(PlaybackRequest request)
    {
        switch (_attached)
        {
            case { IsRetired: false } current:
                return await current.PresentAsync(request).ConfigureAwait(false);
            case { IsRetired: true }:
                DetachView();
                break;
        }

        var ensure = _ensurePlayer;
        var dispatcher = _dispatcher;
        if (ensure is null || dispatcher is null)
            return "Window closed.";

        EmbeddedPlayerView? player;
        if (dispatcher.CheckAccess())
        {
            player = await ensure();
        }
        else
        {
            var tcs = new TaskCompletionSource<EmbeddedPlayerView?>(TaskCreationOptions.RunContinuationsAsynchronously);
            dispatcher.Post(async void () =>
            {
                try
                {
                    tcs.TrySetResult(await ensure());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            player = await tcs.Task.ConfigureAwait(false);
        }

        if (player is null)
            return "Window closed.";

        Attach(player);
        return await player.PresentAsync(request).ConfigureAwait(false);
    }

    public Task TogglePauseAsync()
    {
        return _attached is not null ? _attached.TogglePauseAsync() : Task.CompletedTask;
    }

    public Task NextAsync()
    {
        return _attached is not null ? _attached.NextAsync() : Task.CompletedTask;
    }

    public Task StopAsync()
    {
        return _attached is not null ? _attached.StopAsync() : Task.CompletedTask;
    }

    internal void Bind(Func<Task<EmbeddedPlayerView?>> ensurePlayer, IUiDispatcher dispatcher)
    {
        _ensurePlayer = ensurePlayer ?? throw new ArgumentNullException(nameof(ensurePlayer));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    internal void Attach(EmbeddedPlayerView embeddedPlayer)
    {
        ArgumentNullException.ThrowIfNull(embeddedPlayer);
        if (ReferenceEquals(_attached, embeddedPlayer))
            return;

        if (_attached is not null)
            _attached.PlaybackStateChanged -= OnInnerPlaybackStateChanged;

        _attached = embeddedPlayer;
        embeddedPlayer.PlaybackStateChanged += OnInnerPlaybackStateChanged;
        _playbackStateChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void DetachView()
    {
        if (_attached is null)
            return;

        _attached.PlaybackStateChanged -= OnInnerPlaybackStateChanged;
        _attached = null;
        _playbackStateChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void Detach()
    {
        if (_attached is not null)
        {
            _attached.PlaybackStateChanged -= OnInnerPlaybackStateChanged;
            _attached = null;
        }

        _ensurePlayer = null;
        _dispatcher = null;
        _playbackStateChanged = null;
    }

    private void OnInnerPlaybackStateChanged(object? sender, EventArgs e)
    {
        _playbackStateChanged?.Invoke(sender, e);
    }
}