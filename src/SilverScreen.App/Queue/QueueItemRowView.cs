using Gdk;
using Gio;
using Giral;
using GObject;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Queue;

namespace SilverScreen.Queue;

[View]
public sealed partial class QueueItemRowView(
    QueueViewModel queueViewModel,
    QueueRowCoordinator coordinator,
    IThumbnailService thumbnails)
    : View<Box, QueueItem>
{
    private const int ThumbnailWidth = 96;
    private const int ThumbnailHeight = 54;
    private static readonly ILogger Logger = Log.ForContext<QueueItemRowView>();
    private static readonly SemaphoreSlim DecodeSemaphore = new(4, 4);

    private ItemContext? _itemContext;
    private SimpleAction? _playNowAction;
    private SimpleAction? _moveUpAction;
    private SimpleAction? _moveDownAction;

    protected override void OnInitialized()
    {
        var detailsClick = GestureClick.New();
        SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> onClicked = (_, _) => RequestPlay();
        detailsClick.OnReleased += onClicked;
        Details.AddController(detailsClick);

        var thumbnailClick = GestureClick.New();
        thumbnailClick.OnReleased += onClicked;
        Thumbnail.AddController(thumbnailClick);

        Lifetime.OnRetire(() =>
        {
            detailsClick.OnReleased -= onClicked;
            Details.RemoveController(detailsClick);

            thumbnailClick.OnReleased -= onClicked;
            Thumbnail.RemoveController(thumbnailClick);
        });
    }

    protected override void OnItemInitialized(ItemContext itemContext)
    {
        _itemContext = itemContext;
        itemContext.SetDragHandle(Grip);
    }

    protected override void OnViewModelBound()
    {
        var item = ViewModel;
        Title.SetText(item.Video.Title);
        Channel.SetText(item.Video.ChannelName);
        DurationPill.SetText(PresentationFormatting.FormatCompactDuration(item.Video.Duration));
        ThumbnailPicture.AlternativeText = $"{item.Video.Title} thumbnail";

        var fraction = item.Video.PlaybackProgress?.WatchedFraction;
        WatchedProgress.SetVisible(fraction is > 0);
        WatchedProgress.Fraction = fraction is > 0 ? fraction.Value : 0;

        var actions = ItemActions("queue");
        _playNowAction = actions.Add("play-now", RequestPlay);
        _moveUpAction = actions.Add("move-up", () => MoveBy(-1));
        _moveDownAction = actions.Add("move-down", () => MoveBy(1));

        Bindings.Observe(queueViewModel, static vm => vm.State, _ => UpdatePositionAndPlaybackState());
        if (_itemContext is { } ctx)
        {
            var ctxBindings = Bindings.For(ctx);
            ctxBindings.Observe(static c => c.Index, _ => UpdatePositionAndPlaybackState());
            ctxBindings.Observe(static c => c.Count, _ => UpdatePositionAndPlaybackState());
        }

        ThumbnailStack.VisibleChildName = "placeholder";
        Bind(ThumbnailPicture, p => p.Paintable)
            .FromAsync(ct => LoadThumbnailAsync(item.Video, ct))
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .OnStateChanged(_ =>
            {
                if (!IsRetired)
                    ThumbnailStack.VisibleChildName = ThumbnailPicture.Paintable is not null
                        ? "picture"
                        : "placeholder";
            });

        BindingLifetime.OnRetire(() =>
        {
            _playNowAction = null;
            _moveUpAction = null;
            _moveDownAction = null;
            ThumbnailStack.VisibleChildName = "placeholder";
            Position.SetText(string.Empty);
            Title.SetText(string.Empty);
            Channel.SetText(string.Empty);
            DurationPill.SetText(string.Empty);
            Position.SetVisible(true);
            PlayingIcon.SetVisible(false);
            WatchedProgress.SetVisible(false);
            Root.RemoveCssClass("now-playing");
            Root.RemoveCssClass("played");
        });
    }

    private void UpdatePositionAndPlaybackState()
    {
        if (IsRetired || _itemContext is not { } ctx || ctx.Index < 0)
            return;

        var index = ctx.Index;
        var count = ctx.Count;
        var currentPlayingIndex = queueViewModel.State.CurrentPlayingIndex;

        Position.SetText((index + 1).ToString());
        if (_playNowAction is not null)
            _playNowAction.Enabled = coordinator.PlayRequested is not null && index != currentPlayingIndex;
        if (_moveUpAction is not null)
            _moveUpAction.Enabled = index > 0;
        if (_moveDownAction is not null)
            _moveDownAction.Enabled = index < count - 1;

        var isPlaying = index == currentPlayingIndex;
        Position.SetVisible(!isPlaying);
        PlayingIcon.SetVisible(isPlaying);

        if (isPlaying)
        {
            Root.AddCssClass("now-playing");
            Root.RemoveCssClass("played");
        }
        else if (currentPlayingIndex >= 0 && index < currentPlayingIndex)
        {
            Root.RemoveCssClass("now-playing");
            Root.AddCssClass("played");
        }
        else
        {
            Root.RemoveCssClass("now-playing");
            Root.RemoveCssClass("played");
        }
    }

    private void RequestPlay()
    {
        if (TryGetViewModel(out var item) && _itemContext is { Index: >= 0 } ctx)
            coordinator.PlayRequested?.Invoke(item.Id, ctx.Index);
    }

    private void MoveBy(int delta)
    {
        if (TryGetViewModel(out var item) && _itemContext is { Index: >= 0 } ctx)
            coordinator.MoveRequested?.Invoke(item.Id, ctx.Index + delta);
    }

    private void OnRemoveButtonClicked()
    {
        if (TryGetViewModel(out var item))
            coordinator.RemoveRequested?.Invoke(item.Id);
    }

    private async Task<Paintable?> LoadThumbnailAsync(VideoSummary video, CancellationToken ct)
    {
        try
        {
            var result = await thumbnails.GetThumbnailAsync(video, ct).ConfigureAwait(false);
            if (result is null)
                return null;

            using var pixbuf = await ImagePixbufLoader.DecodeAsync(
                result.LocalPath, ThumbnailWidth, ThumbnailHeight, ct, DecodeSemaphore).ConfigureAwait(false);
            if (pixbuf is null)
                return null;

            return Texture.NewForPixbuf(pixbuf);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Failed to load thumbnail for queue item");
            return null;
        }
    }
}
