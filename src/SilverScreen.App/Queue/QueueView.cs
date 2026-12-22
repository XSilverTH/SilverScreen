using Giral;
using Gtk;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SilverScreen.Common;
using SilverScreen.Core.Common;
using SilverScreen.Core.Queue;
using SilverScreen.Downloads;

namespace SilverScreen.Queue;

/// <summary>Feature-scoped row callback coordinator shared between <see cref="QueueView" /> and its row templates.</summary>
public sealed class QueueRowCoordinator
{
    public Action<Guid, int>? PlayRequested { get; set; }
    public Action<Guid, int>? MoveRequested { get; set; }
    public Action<Guid>? RemoveRequested { get; set; }
}

[View(Composable = true, Lazy = true)]
public sealed partial class QueueView(
    QueueViewModel viewModel,
    QueueRowCoordinator rowCoordinator)
    : View<Box>, IFeatureScope
{
    private static readonly ILogger Logger = Log.ForContext<QueueView>();
    private DownloadActionHelper.PresetPopoverHandle? _downloadPopover;

    private CollectionModel<QueueItem, Guid>? _queueModel;
    private Action<int>? _trackJumpRequested;
    private bool _isQueuePlaybackActive;

    public Action<int>? TrackJumpRequested
    {
        set => _trackJumpRequested = value;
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

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<QueueRowCoordinator>();
    }

    public event EventHandler? CloseRequested;
    public event EventHandler<string>? PlayFailed;

    protected override void OnInitialized()
    {
        rowCoordinator.PlayRequested = OnRowPlayRequested;
        rowCoordinator.MoveRequested = viewModel.Move;
        rowCoordinator.RemoveRequested = viewModel.Remove;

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
            _downloadPopover?.Dispose();
            _downloadPopover = null;
            CloseRequested = null;
            PlayFailed = null;
        });

        ViewBindings.Observe(viewModel, static vm => vm.State, Render);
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
        if (viewModel.Preferences is null || viewModel.Downloads is null)
            return;

        DownloadActionHelper.HandleButtonTrigger(
            QueueDownloadButton,
            Context,
            viewModel.GetQueuedVideos,
            viewModel.Preferences,
            viewModel.Downloads,
            viewModel.Notifications,
            ref _downloadPopover);
    }

    private void OnPlayButtonClicked()
    {
        PlayAllAndReportAsync().FireAndForget(Logger);
    }

    private async Task PlayAllAndReportAsync()
    {
        var error = await viewModel.PlayAllAsync().ConfigureAwait(false);
        if (!string.IsNullOrEmpty(error))
            ViewAsync.Post(() => PlayFailed?.Invoke(this, error));
    }

    private void OnItemsReordered(int fromIndex, int toIndex)
    {
        var items = viewModel.State.Items;
        if (fromIndex < 0 || fromIndex >= items.Count || toIndex < 0 || toIndex >= items.Count || fromIndex == toIndex)
            return;

        viewModel.Move(items[fromIndex].Id, toIndex);
    }

    private void OnRowPlayRequested(Guid itemId, int index)
    {
        if (_trackJumpRequested is not null)
        {
            _trackJumpRequested(index);
            return;
        }

        viewModel.Move(itemId, 0);
        PlayAllAndReportAsync().FireAndForget(Logger);
    }

    private void Render(QueuePresentationState state)
    {
        _queueModel?.SetItems(state.Items);

        if (state.CurrentPlayingIndex >= 0 && state.CurrentPlayingIndex < state.Items.Count)
        {
            long remainingTicks = 0;
            for (var i = state.CurrentPlayingIndex; i < state.Items.Count; i++)
                remainingTicks += state.Items[i].Video.Duration.Ticks;
            var remainingDuration = TimeSpan.FromTicks(remainingTicks);
            QueueSummaryLabel.SetText(
                $"Playing {state.CurrentPlayingIndex + 1} of {state.Items.Count} · {PresentationFormatting.FormatCompactDuration(remainingDuration)} remaining");
        }
        else
        {
            QueueSummaryLabel.SetText(FormatSummary(state.Items.Count, state.TotalDuration));
        }

        QueueEmptyPage.Visible = !state.IsVisible;
        QueueScrolledWindow.Visible = state.IsVisible;
        QueueFooter.Visible = state.IsVisible && !_isQueuePlaybackActive;
        QueueDownloadButton.Visible =
            state.IsVisible && viewModel.Downloads is not null && viewModel.Preferences is not null;
        QueuePlayButton.Sensitive = state.CanPlay;
        QueuePlayStack.VisibleChildName = state.IsLaunching ? "launching" : "idle";
    }

    private static string FormatSummary(int count, TimeSpan duration)
    {
        var noun = count == 1 ? "video" : "videos";
        return $"{count} {noun} · {PresentationFormatting.FormatCompactDuration(duration)}";
    }
}