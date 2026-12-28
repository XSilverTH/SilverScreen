using Gio;
using Giral;
using GObject;
using Gtk;
using SilverScreen.Common;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Queue;

namespace SilverScreen.Queue;

[View]
public sealed partial class QueueItemRowView(
    QueueViewModel queueViewModel,
    IThumbnailService thumbnails)
    : View<Box, QueueItem>
{
    private const int ThumbnailWidth = 96;
    private const int ThumbnailHeight = 54;

    private ItemContext? _itemContext;
    private SimpleAction? _moveDownAction;
    private SimpleAction? _moveUpAction;
    private SimpleAction? _playNowAction;

    protected override void OnInitialized()
    {
        SignalHandler<GestureClick, GestureClick.ReleasedSignalArgs> onClicked = (_, _) => RequestPlay();
        AttachClick(Details);
        AttachClick(Thumbnail);
        return;

        void AttachClick(Widget target)
        {
            var click = GestureClick.New();
            click.OnReleased += onClicked;
            target.AddController(click);
            Lifetime.OnRetire(() =>
            {
                click.OnReleased -= onClicked;
                target.RemoveController(click);
            });
        }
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
        Channel.SetText(item.Video.DisplayChannelName);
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

        MediaStackState.Reset(ThumbnailStack, true);
        Bind(ThumbnailPicture, p => p.Paintable)
            .FromAsync(ct => ImagePixbufLoader.LoadVideoThumbnailTextureAsync(
                thumbnails, item.Video, ThumbnailWidth, ThumbnailHeight, cancellationToken: ct))
            .LatestWins()
            .Owned()
            .PendingValue(null)
            .OnStateChanged(state =>
            {
                if (!IsRetired)
                    MediaStackState.Apply(ThumbnailStack, state, ThumbnailPicture.Paintable is not null);
            });

        BindingLifetime.OnRetire(() =>
        {
            _playNowAction = _moveUpAction = _moveDownAction = null;
            ThumbnailPicture.SetPaintable(null);
            ThumbnailStack.VisibleChildName = MediaStackState.Loading;
        });
    }

    private void UpdatePositionAndPlaybackState()
    {
        if (IsRetired || _itemContext is not { Index: >= 0 } ctx)
            return;

        var index = ctx.Index;
        var currentPlayingIndex = queueViewModel.State.CurrentPlayingIndex;

        Position.SetText((index + 1).ToString());
        _playNowAction?.Enabled = index != currentPlayingIndex;
        _moveUpAction?.Enabled = index > 0;
        _moveDownAction?.Enabled = index < ctx.Count - 1;

        var isPlaying = index == currentPlayingIndex;
        Position.SetVisible(!isPlaying);
        PlayingIcon.SetVisible(isPlaying);
        Root.SetCssClass("now-playing", isPlaying);
        Root.SetCssClass("played", !isPlaying && currentPlayingIndex >= 0 && index < currentPlayingIndex);
    }

    private void RequestPlay()
    {
        if (TryGetViewModel(out var item) && _itemContext is { Index: >= 0 } ctx)
            queueViewModel.PlayItem(item.Id, ctx.Index);
    }

    private void MoveBy(int delta)
    {
        if (TryGetViewModel(out var item) && _itemContext is { Index: >= 0 } ctx)
            queueViewModel.Move(item.Id, ctx.Index + delta);
    }

    private void OnRemoveButtonClicked()
    {
        if (TryGetViewModel(out var item))
            queueViewModel.Remove(item.Id);
    }
}
