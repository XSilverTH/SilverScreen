using System.Security;
using Giral;
using GObject;
using Gtk;
using Pango;
using Serilog;
using SilverScreen.Core.Common;
using Functions = Gdk.Functions;

namespace SilverScreen.Browsing.Search;

[View(Composable = true)]
public sealed partial class SearchPopoverView(
    SearchViewModel viewModel,
    INavigationService navigationService,
    INotificationService notificationService)
    : View<Box>
{
    private static readonly ILogger Logger = Log.ForContext<SearchPopoverView>();
    private string[] _currentSuggestions = [];
    private string _originalTypedQuery = string.Empty;
    private int _selectedSuggestionIndex = -1;
    private ScopedOperation<string, (string Query, IReadOnlyList<string> Suggestions)>? _suggestOp;
    private bool _suppressSearchChanged;

    protected override void OnInitialized()
    {
        SuggestionsScroll.CanFocus = false;
        SuggestionsScroll.FocusOnClick = false;
        SuggestionsList.CanFocus = false;
        SuggestionsList.FocusOnClick = false;

        SignalHandler<ListBox, ListBox.RowActivatedSignalArgs> onRowActivated = OnSuggestionRowActivated;
        SuggestionsList.OnRowActivated += onRowActivated;

        var searchKeyController = EventControllerKey.New();
        searchKeyController.SetPropagationPhase(PropagationPhase.Capture);
        ReturningSignalHandler<EventControllerKey, EventControllerKey.KeyPressedSignalArgs, bool> onKey =
            OnSearchKeyPressed;
        searchKeyController.OnKeyPressed += onKey;
        SearchEntry.AddController(searchKeyController);

        Lifetime.OnRetire(() =>
        {
            SuggestionsList.OnRowActivated -= onRowActivated;
            searchKeyController.OnKeyPressed -= onKey;
            SearchEntry.RemoveController(searchKeyController);
        });

        _suggestOp = ViewAsync.LatestWins<string, (string Query, IReadOnlyList<string> Suggestions)>(
            async (query, ct) => (query, await viewModel.FetchSuggestionsAsync(query, ct).ConfigureAwait(false)),
            result => UpdateSuggestions(result.Query, result.Suggestions),
            debounce: TimeSpan.FromMilliseconds(120));
    }

    public void OnOpened()
    {
        if (IsRetired)
            return;

        ViewAsync.Idle(() =>
        {
            if (IsRetired)
                return;
            SearchEntry.GrabFocus();
            SearchEntry.SelectRegion(0, -1);
        });
    }

    public void OnClosed()
    {
        if (!IsRetired)
            DismissSuggestions();
    }

    private void OnSearchEntryActivated()
    {
        Submit(SearchEntry.GetText());
    }

    private void Submit(string query)
    {
        DismissSuggestions();
        PopdownHostPopover();

        var trimmed = query.Trim();
        if (SearchViewModel.IsDirectVideoUrl(trimmed))
            SearchEntry.SetText(string.Empty);

        if (string.IsNullOrWhiteSpace(trimmed))
            return;

        if (!SearchViewModel.IsDirectVideoUrl(trimmed) &&
            !SearchViewModel.IsChannelTarget(trimmed) &&
            !SearchViewModel.IsPostTarget(trimmed))
            navigationService.NavigateToSearch(trimmed);

        SubmitSearchAsync(trimmed).FireAndForget(Logger);
    }

    private async Task SubmitSearchAsync(string query)
    {
        var notice = await viewModel.SubmitAsync(query).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(notice))
            notificationService.ShowToast(notice);
    }

    private bool OnSearchKeyPressed(EventControllerKey sender, EventControllerKey.KeyPressedSignalArgs args)
    {
        if (IsRetired)
            return false;

        var keyval = Functions.KeyvalToLower(args.Keyval);
        var keyName = Functions.KeyvalName(keyval);

        switch (keyName)
        {
            case "Down":
                if (_currentSuggestions.Length == 0)
                    return false;

                if (!SuggestionsRevealer.RevealChild)
                    SuggestionsRevealer.RevealChild = true;

                _selectedSuggestionIndex = Math.Min(_selectedSuggestionIndex + 1, _currentSuggestions.Length - 1);
                if (_selectedSuggestionIndex >= 0)
                    HighlightSuggestion(_selectedSuggestionIndex);
                return true;

            case "Up":
                if (_currentSuggestions.Length == 0)
                    return false;

                switch (_selectedSuggestionIndex)
                {
                    case > 0:
                        _selectedSuggestionIndex--;
                        HighlightSuggestion(_selectedSuggestionIndex);
                        return true;
                    case 0:
                        _selectedSuggestionIndex = -1;
                        SuggestionsList.UnselectAll();
                        SetEntryTextSilently(_originalTypedQuery);
                        return true;
                    default:
                        return false;
                }

            case "Escape":
                if (SuggestionsRevealer.RevealChild)
                {
                    DismissSuggestions();
                    return true;
                }

                PopdownHostPopover();
                return true;

            case "Return":
            case "KP_Enter":
                if (_selectedSuggestionIndex >= 0 && _selectedSuggestionIndex < _currentSuggestions.Length)
                {
                    var selectedQuery = _currentSuggestions[_selectedSuggestionIndex];
                    SetEntryTextSilently(selectedQuery);
                    Submit(selectedQuery);
                    return true;
                }

                Submit(SearchEntry.GetText());
                return true;

            case "Tab":
                if (_selectedSuggestionIndex < 0 || _selectedSuggestionIndex >= _currentSuggestions.Length)
                    return false;

                var completed = _currentSuggestions[_selectedSuggestionIndex];
                _originalTypedQuery = completed;
                SetEntryTextSilently(completed);
                SearchEntry.GrabFocus();
                return true;

            default:
                return false;
        }
    }

    private void HighlightSuggestion(int index)
    {
        if (index < 0 || index >= _currentSuggestions.Length)
            return;

        if (SuggestionsList.GetRowAtIndex(index) is { } row)
            SuggestionsList.SelectRow(row);

        SetEntryTextSilently(_currentSuggestions[index]);
        SearchEntry.GrabFocus();
    }

    private void SetEntryTextSilently(string text)
    {
        _suppressSearchChanged = true;
        try
        {
            SearchEntry.SetText(text);
            SearchEntry.SetPosition(-1);
        }
        finally
        {
            _suppressSearchChanged = false;
        }
    }

    private void OnSearchTextChanged()
    {
        if (IsRetired || _suppressSearchChanged)
            return;

        var text = SearchEntry.GetText();
        _originalTypedQuery = text;
        _selectedSuggestionIndex = -1;

        if (string.IsNullOrWhiteSpace(text) ||
            text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            YouTubeUrlParser.Parse(text) is not YouTubeUrlParseResult.NotYouTube)
        {
            DismissSuggestions();
            return;
        }

        _suggestOp?.Trigger(text);
    }

    private void UpdateSuggestions(string query, IReadOnlyList<string> suggestions)
    {
        if (IsRetired)
            return;

        if (suggestions.Count == 0)
        {
            DismissSuggestions();
            return;
        }

        _currentSuggestions = [.. suggestions.Take(8)];
        _selectedSuggestionIndex = -1;

        while (SuggestionsList.GetFirstChild() is { } child)
            SuggestionsList.Remove(child);

        foreach (var suggestion in _currentSuggestions)
        {
            var row = ListBoxRow.New();
            row.Selectable = true;
            row.Activatable = true;
            row.CanFocus = false;
            row.FocusOnClick = false;
            row.AddCssClass("search-suggestion-row");

            var rowBox = Box.New(Orientation.Horizontal, 10);
            rowBox.MarginTop = 4;
            rowBox.MarginBottom = 4;
            rowBox.MarginStart = 10;
            rowBox.MarginEnd = 10;

            var icon = Image.NewFromIconName("system-search-symbolic");
            icon.PixelSize = 16;
            icon.Valign = Align.Center;
            icon.AddCssClass("dim-label");
            icon.AddCssClass("suggestion-icon");
            rowBox.Append(icon);

            var label = Label.New(null);
            label.Hexpand = true;
            label.Xalign = 0;
            label.Valign = Align.Center;
            label.Ellipsize = EllipsizeMode.End;
            label.UseMarkup = true;
            label.SetMarkup(FormatSuggestionMarkup(query, suggestion));
            label.AddCssClass("suggestion-label");
            rowBox.Append(label);

            row.SetChild(rowBox);
            SuggestionsList.Append(row);
        }

        SuggestionsRevealer.RevealChild = true;
    }

    private void OnSuggestionRowActivated(ListBox sender, ListBox.RowActivatedSignalArgs args)
    {
        var index = args.Row.GetIndex();
        if (index < 0 || index >= _currentSuggestions.Length)
            return;

        var suggestion = _currentSuggestions[index];
        SetEntryTextSilently(suggestion);
        Submit(suggestion);
    }

    private void DismissSuggestions()
    {
        _suggestOp?.Cancel();
        _selectedSuggestionIndex = -1;
        _currentSuggestions = [];
        SuggestionsRevealer.RevealChild = false;
    }

    private void PopdownHostPopover()
    {
        for (var parent = Root.GetParent(); parent is not null; parent = parent.GetParent())
            if (parent is Popover popover)
            {
                popover.Popdown();
                return;
            }
    }

    private static string FormatSuggestionMarkup(string rawQuery, string suggestion)
    {
        var trimmedQuery = rawQuery.Trim();
        var escapedSuggestion = SecurityElement.Escape(suggestion);

        if (string.IsNullOrWhiteSpace(trimmedQuery) ||
            !suggestion.StartsWith(trimmedQuery, StringComparison.OrdinalIgnoreCase))
            return escapedSuggestion;

        var typedPart = SecurityElement.Escape(suggestion[..trimmedQuery.Length]);
        var completionPart = SecurityElement.Escape(suggestion[trimmedQuery.Length..]);
        return $"{typedPart}<b>{completionPart}</b>";
    }
}