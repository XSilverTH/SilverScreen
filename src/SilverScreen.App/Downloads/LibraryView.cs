using Adw;
using Giral;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Downloads;

namespace SilverScreen.Downloads;

[View]
public sealed partial class LibraryView(
    IDownloadService downloads,
    ILibraryService library,
    IShellRefreshCoordinator refreshCoordinator)
    : View<Bin>
{
    private static readonly ILogger Logger = Log.ForContext<LibraryView>();
    private CollectionModel<LibraryEntry, string>? _entriesModel;

    private CollectionModel<DownloadJob, Guid>? _jobsModel;

    protected override void OnInitialized()
    {
        _jobsModel = new CollectionModel<DownloadJob, Guid>(Lifetime, static j => j.Id);
        ViewBindings.BindItems(DownloadsList)
            .ItemsSource(_jobsModel)
            .Template<DownloadJobRowView>()
            .Connect();

        _entriesModel = new CollectionModel<LibraryEntry, string>(Lifetime, static e => e.Video.Id);
        ViewBindings.BindItems(LibraryGrid)
            .ItemsSource(_entriesModel)
            .Selection(ItemSelectionMode.None)
            .PreserveScroll()
            .Template<LibraryItemCardView>()
            .Connect();

        downloads.JobsChanged += OnDownloadsChanged;
        library.LibraryChanged += OnLibraryChanged;
        Lifetime.OnRetire(() =>
        {
            downloads.JobsChanged -= OnDownloadsChanged;
            library.LibraryChanged -= OnLibraryChanged;
        });

        RenderDownloads();
        RenderLibrary();
    }

    protected override void OnActivated()
    {
        if (ActivationLifetime is { } active)
        {
            var reg = refreshCoordinator.RegisterActivePage(RefreshAsync, static () => false);
            active.OnRetire(reg.Dispose);
        }
    }

    public async Task RefreshAsync()
    {
        await library.ReloadAsync().ConfigureAwait(false);
        ViewAsync.Post(() =>
        {
            RenderDownloads();
            RenderLibrary();
        });
    }

    private void OnDownloadsChanged(object? sender, EventArgs e)
    {
        ViewAsync.Post(RenderDownloads);
    }

    private void OnLibraryChanged(object? sender, EventArgs e)
    {
        ViewAsync.Post(RenderLibrary);
    }

    private void OnSearchChanged()
    {
        RenderLibrary();
    }

    private void OnFilterChanged()
    {
        RenderLibrary();
    }

    private void OnClearFinishedClicked()
    {
        downloads.ClearFinishedAsync().FireAndForget(Logger);
    }

    private void RenderDownloads()
    {
        var jobs = downloads.Jobs;
        DownloadsSection.Visible = jobs.Count > 0;
        if (jobs.Count == 0)
        {
            _jobsModel?.SetItems([]);
            ClearFinishedButton.Visible = false;
            return;
        }

        var activeCount = jobs.Count(static j => j.IsActive);
        DownloadsHeading.SetText(activeCount > 0 ? $"Downloads ({activeCount} active)" : "Downloads");
        ClearFinishedButton.Visible = jobs.Any(static j => j.IsFinished);
        _jobsModel?.SetItems(jobs);
    }

    private void RenderLibrary()
    {
        var allEntries = library.Entries;
        var query = SearchEntry.GetText().Trim();
        var filterIdx = (int)FilterDropdown.GetSelected();

        var filtered = allEntries.Where(entry =>
        {
            if (filterIdx == 1 && entry.MediaMode != DownloadMediaMode.VideoAndAudio)
                return false;
            if (filterIdx == 2 && entry.MediaMode != DownloadMediaMode.AudioOnly)
                return false;
            if (!string.IsNullOrEmpty(query) &&
                !entry.Video.Title.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !entry.Video.ChannelName.Contains(query, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }).ToArray();

        long totalBytes = 0;
        foreach (var e in allEntries)
            totalBytes += Math.Max(0, e.FileSizeBytes);
        var noun = allEntries.Count == 1 ? "item" : "items";
        LibrarySummaryLabel.SetText(allEntries.Count == 0
            ? "0 items"
            : $"{allEntries.Count} {noun} · {DownloadActionHelper.FormatBytes(totalBytes)}");

        _entriesModel?.SetItems(filtered);

        if (filtered.Length > 0)
        {
            LibraryContentStack.VisibleChildName = "grid";
            return;
        }

        if (allEntries.Count == 0)
        {
            LibraryEmptyPage.Title = "Your Library is empty";
            LibraryEmptyPage.Description = "Download videos to browse and watch them offline";
            LibraryEmptyPage.IconName = "folder-download-symbolic";
        }
        else
        {
            LibraryEmptyPage.Title = "No matching items";
            LibraryEmptyPage.Description = "Try a different search term or filter";
            LibraryEmptyPage.IconName = "edit-find-symbolic";
        }

        LibraryContentStack.VisibleChildName = "empty";
    }
}