using Giral;
using Gtk;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Downloads;
using SilverScreen.Core.Preferences;
using SilverScreen.Core.Queue;
using SilverScreen.Downloads;

namespace SilverScreen.Queue;

[View(Composable = true, Lazy = true)]
public sealed partial class QueueView(
    QueueViewModel viewModel,
    IPreferencesService? preferences = null,
    IDownloadService? downloads = null,
    INotificationService? notifications = null)
    : View<Box>
{
    private static readonly ILogger Logger = Log.ForContext<QueueView>();
    private DownloadActionHelper.PresetPopoverHandle? _downloadPopover;
    private bool _isQueuePlaybackActive;
    private CollectionModel<QueueItem, Guid>? _queueModel;

    public Action<int>? TrackJumpRequested
    {
        set => viewModel.TrackJumpRequested = value;
    }

    public bool IsQueuePlaybackActive
    {
        set
        {
            _isQueuePlaybackActive = value;
            if (IsInitialized)
                QueueFooter.Visible = viewModel.State.IsVisible && !value;
        }
    }

    public event EventHandler? CloseRequested;
    public event EventHandler<string>? PlayFailed;

    protected override void OnInitialized()
    {
        viewModel.PlayFailed += OnPlayFailed;
        _queueModel = new CollectionModel<QueueItem, Guid>(Lifetime, static item => item.Id);
        ViewBindings.BindItems(QueueList)
            .ItemsSource(_queueModel)
            .Selection(ItemSelectionMode.None)
            .AllowReorder(
                new ReorderOptions
                {
                    DraggingCssClass = "queue-dragging",
                    DropBeforeCssClass = "queue-drop-before",
                    DropAfterCssClass = "queue-drop-after",
                    ShowDragPreview = true
                },
                OnItemsReordered)
            .Template<QueueItemRowView>()
            .Connect();

        Lifetime.OnRetire(() =>
        {
            viewModel.PlayFailed -= OnPlayFailed;
            _downloadPopover?.Dispose();
            _downloadPopover = null;
            CloseRequested = null;
            PlayFailed = null;
        });

        ViewBindings.Observe(viewModel, static vm => vm.State, Render);
    }

    private void OnPlayFailed(string error)
    {
        ViewAsync.Post(() => PlayFailed?.Invoke(this, error));
    }

    private void OnCloseButtonClicked()
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnClearButtonClicked()
    {
        viewModel.Clear();
    }

    private void OnDownloadAllButtonClicked()
    {
        if (preferences is null || downloads is null)
            return;

        DownloadActionHelper.HandleButtonTrigger(
            QueueDownloadButton, Context, viewModel.GetQueuedVideos,
            preferences, downloads, notifications, ref _downloadPopover);
    }

    private void OnPlayButtonClicked()
    {
        viewModel.PlayAllAndNotifyAsync().FireAndForget(Logger);
    }

    private void OnItemsReordered(int fromIndex, int toIndex)
    {
        var items = viewModel.State.Items;
        if (fromIndex >= 0 && fromIndex < items.Count && toIndex >= 0 && toIndex < items.Count && fromIndex != toIndex)
            viewModel.Move(items[fromIndex].Id, toIndex);
    }

    private void Render(QueuePresentationState state)
    {
        _queueModel?.SetItems(state.Items);

        if (state.CurrentPlayingIndex >= 0 && state.CurrentPlayingIndex < state.Items.Count)
        {
            long remainingTicks = 0;
            for (var i = state.CurrentPlayingIndex; i < state.Items.Count; i++)
                remainingTicks += state.Items[i].Video.Duration.Ticks;
            QueueSummaryLabel.SetText(
                $"Playing {state.CurrentPlayingIndex + 1} of {state.Items.Count} · {PresentationFormatting.FormatCompactDuration(TimeSpan.FromTicks(remainingTicks))} remaining");
        }
        else
        {
            var noun = state.Items.Count == 1 ? "video" : "videos";
            QueueSummaryLabel.SetText(
                $"{state.Items.Count} {noun} · {PresentationFormatting.FormatCompactDuration(state.TotalDuration)}");
        }

        QueueEmptyPage.Visible = !state.IsVisible;
        QueueScrolledWindow.Visible = state.IsVisible;
        QueueFooter.Visible = state.IsVisible && !_isQueuePlaybackActive;
        QueueDownloadButton.Visible = state.IsVisible && downloads is not null && preferences is not null;
        QueuePlayButton.Sensitive = state.CanPlay;
        QueuePlayStack.VisibleChildName = state.IsLaunching ? "launching" : "idle";
    }
}