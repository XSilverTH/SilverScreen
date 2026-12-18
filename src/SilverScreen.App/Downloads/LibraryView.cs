using Adw;
using Giral;
using SilverScreen.Core.Downloads;

namespace SilverScreen.Downloads;

[View]
public sealed partial class LibraryView(
    ILibraryService library,
    IShellRefreshCoordinator refreshCoordinator)
    : View<Bin>
{
    private CollectionModel<LibraryEntry, string>? _entriesModel;

    protected override void OnInitialized()
    {
        _entriesModel = new CollectionModel<LibraryEntry, string>(Lifetime, static e => e.Video.Id);
        ViewBindings.BindItems(LibraryGrid)
            .ItemsSource(_entriesModel)
            .Selection(ItemSelectionMode.None)
            .PreserveScroll()
            .Template<LibraryItemCardView>()
            .Connect();

        library.LibraryChanged += OnLibraryChanged;
        Lifetime.OnRetire(() => library.LibraryChanged -= OnLibraryChanged);

        RenderLibrary();
    }

    protected override void OnActivated()
    {
        if (ActivationLifetime is not { } active) return;
        var reg = refreshCoordinator.RegisterActivePage(RefreshAsync, static () => false);
        active.OnRetire(reg.Dispose);
    }

    private async Task RefreshAsync()
    {
        await library.ReloadAsync().ConfigureAwait(false);
        ViewAsync.Post(RenderLibrary);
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

    private void RenderLibrary()
    {
        var allEntries = library.Entries;
        var query = SearchEntry.GetText().Trim();
        var filterIdx = (int)FilterDropdown.GetSelected();

        var filtered = allEntries.Where(entry =>
        {
            switch (filterIdx)
            {
                case 1 when entry.MediaMode != DownloadMediaMode.VideoAndAudio:
                case 2 when entry.MediaMode != DownloadMediaMode.AudioOnly:
                    return false;
            }

            return string.IsNullOrEmpty(query) ||
                   entry.Video.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   entry.Video.ChannelName.Contains(query, StringComparison.OrdinalIgnoreCase);
        }).ToArray();

        var totalBytes = allEntries.Sum(e => Math.Max(0, e.FileSizeBytes));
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
