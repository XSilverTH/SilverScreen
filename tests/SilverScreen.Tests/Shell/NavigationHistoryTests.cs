using SilverScreen.Browsing.Channel;

namespace SilverScreen.Tests.Shell;

public sealed class NavigationHistoryTests
{
    [Fact]
    public void NavigateTo_DetailPages_PushesToBackStackAndGoesBackInReverseOrder()
    {
        using var nav = new ShellNavigator();

        Assert.True(nav.NavigateTo(NavigationPage.Search, "query"));
        var channel = new ChannelNavigationArgs("https://youtube.com/@channel", "Channel");
        Assert.True(nav.NavigateTo(NavigationPage.Channel, channel));

        Assert.Equal(NavigationPage.Channel, nav.CurrentPage);
        Assert.Equal(NavigationPage.Search, nav.PreviousPage);
        Assert.True(nav.CanGoBack);
        Assert.True(nav.ShowShellBackButton);
        Assert.Equal("Back to Search: query", nav.BackTooltipText);

        Assert.True(nav.GoBack());
        Assert.Equal(NavigationPage.Search, nav.CurrentPage);
        Assert.Equal(NavigationPage.Home, nav.PreviousPage);
        Assert.True(nav.ShowShellBackButton);
        Assert.Equal("Back to Home", nav.BackTooltipText);

        Assert.True(nav.GoBack());
        Assert.Equal(NavigationPage.Home, nav.CurrentPage);
        Assert.Null(nav.PreviousPage);
        Assert.False(nav.CanGoBack);
        Assert.False(nav.ShowShellBackButton);

        Assert.False(nav.GoBack());
    }

    [Fact]
    public void NavigateTo_NestedChannels_PushesEachChannelToBackStack()
    {
        using var nav = new ShellNavigator();

        var channelA = new ChannelNavigationArgs("https://youtube.com/@channelA", "Channel A");
        var channelB = new ChannelNavigationArgs("https://youtube.com/@channelB", "Channel B");
        var channelC = new ChannelNavigationArgs("https://youtube.com/@channelC", "Channel C");

        Assert.True(nav.NavigateTo(NavigationPage.Channel, channelA));
        Assert.Equal(NavigationPage.Channel, nav.CurrentPage);
        Assert.Equal(channelA, nav.CurrentParameter);
        Assert.Equal(NavigationPage.Home, nav.PreviousPage);

        // Nested channel navigation: Channel A -> Channel B
        Assert.True(nav.NavigateTo(NavigationPage.Channel, channelB));
        Assert.Equal(NavigationPage.Channel, nav.CurrentPage);
        Assert.Equal(channelB, nav.CurrentParameter);
        Assert.Equal(NavigationPage.Channel, nav.PreviousPage);
        Assert.Equal(channelA, nav.PreviousParameter);
        Assert.Equal("Back to Channel A", nav.BackTooltipText);

        // Nested channel navigation: Channel B -> Channel C
        Assert.True(nav.NavigateTo(NavigationPage.Channel, channelC));
        Assert.Equal(NavigationPage.Channel, nav.CurrentPage);
        Assert.Equal(channelC, nav.CurrentParameter);

        // Pop back to Channel B
        Assert.True(nav.GoBack());
        Assert.Equal(NavigationPage.Channel, nav.CurrentPage);
        Assert.Equal(channelB, nav.CurrentParameter);

        // Pop back to Channel A
        Assert.True(nav.GoBack());
        Assert.Equal(NavigationPage.Channel, nav.CurrentPage);
        Assert.Equal(channelA, nav.CurrentParameter);

        Assert.True(nav.NavigateToChannel(channelB.Url, channelB.Name));
        Assert.Equal(channelB, nav.CurrentParameter);
        Assert.True(nav.GoBack());
        Assert.Equal(channelA, nav.CurrentParameter);

        // Pop back to Home
        Assert.True(nav.GoBack());
        Assert.Equal(NavigationPage.Home, nav.CurrentPage);
        Assert.Null(nav.CurrentParameter);
        Assert.False(nav.CanGoBack);
    }

    [Fact]
    public void NavigateTo_SamePageWithSameParameter_ReturnsFalse()
    {
        using var nav = new ShellNavigator();

        var channelA = new ChannelNavigationArgs("https://youtube.com/@channelA", "Channel A");

        Assert.True(nav.NavigateTo(NavigationPage.Channel, channelA));
        Assert.False(nav.NavigateTo(NavigationPage.Channel,
            new ChannelNavigationArgs("https://youtube.com/@channelA", "Channel A")));

        // Back stack should only have Home, not a duplicate Channel A
        Assert.True(nav.GoBack());
        Assert.Equal(NavigationPage.Home, nav.CurrentPage);
        Assert.False(nav.CanGoBack);
    }

    [Fact]
    public void PageChanged_AndPropertyChanged_FireWithCorrectPayloadAndDirection()
    {
        using var nav = new ShellNavigator();

        NavigationPageChangedEventArgs? lastArgs = null;
        var changedProps = new HashSet<string>(StringComparer.Ordinal);
        nav.PageChanged += (_, args) => lastArgs = args;
        nav.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is not null)
                changedProps.Add(args.PropertyName);
        };

        var channelArgs = new ChannelNavigationArgs("https://youtube.com/@channelA", "Channel A");
        nav.NavigateTo(NavigationPage.Channel, channelArgs);

        Assert.NotNull(lastArgs);
        Assert.Equal(NavigationPage.Home, lastArgs.PreviousPage);
        Assert.Equal(NavigationPage.Channel, lastArgs.CurrentPage);
        Assert.Null(lastArgs.PreviousParameter);
        Assert.Equal(channelArgs, lastArgs.CurrentParameter);
        Assert.False(lastArgs.IsBackNavigation);
        Assert.Contains(nameof(ShellNavigator.CurrentPage), changedProps);
        Assert.Contains(nameof(ShellNavigator.CanGoBack), changedProps);
        Assert.Contains(nameof(ShellNavigator.ShowShellBackButton), changedProps);
        Assert.Contains(nameof(ShellNavigator.BackTooltipText), changedProps);

        nav.GoBack();

        Assert.NotNull(lastArgs);
        Assert.Equal(NavigationPage.Channel, lastArgs.PreviousPage);
        Assert.Equal(NavigationPage.Home, lastArgs.CurrentPage);
        Assert.Equal(channelArgs, lastArgs.PreviousParameter);
        Assert.Null(lastArgs.CurrentParameter);
        Assert.True(lastArgs.IsBackNavigation);
    }

    [Fact]
    public void NavigateTo_PrimaryTab_ClearsDetailBackStack()
    {
        using var nav = new ShellNavigator();

        nav.NavigateTo(NavigationPage.Search, "query");
        Assert.True(nav.CanGoBack);

        Assert.True(nav.NavigateTo(NavigationPage.Subscriptions));
        Assert.Equal(NavigationPage.Subscriptions, nav.CurrentPage);
        Assert.Null(nav.PreviousPage);
        Assert.False(nav.CanGoBack);

        nav.NavigateTo(NavigationPage.Search, "query");
        Assert.Equal(NavigationPage.Subscriptions, nav.PreviousPage);

        Assert.True(nav.GoBack());
        Assert.Equal(NavigationPage.Subscriptions, nav.CurrentPage);
        Assert.False(nav.CanGoBack);
    }

    [Fact]
    public void NavigatingFromPlayerToChannel_DoesNotAddPlayerToBackStack()
    {
        using var nav = new ShellNavigator();
        nav.NavigateTo(NavigationPage.Subscriptions);

        Assert.True(nav.NavigateTo(NavigationPage.Player));
        Assert.True(nav.IsInPlayer);
        Assert.False(nav.ShowShellBackButton);

        var channel = new ChannelNavigationArgs("https://youtube.com/@channel", "Channel");
        Assert.True(nav.NavigateTo(NavigationPage.Channel, channel));
        Assert.False(nav.IsInPlayer);

        Assert.Equal(NavigationPage.Subscriptions, nav.PreviousPage);
        Assert.True(nav.GoBack());
        Assert.Equal(NavigationPage.Subscriptions, nav.CurrentPage);
        Assert.False(nav.CanGoBack);
    }

    [Fact]
    public void NavigatingBetweenChannelsThroughPlayer_ReturnsToPageBeforeVideo()
    {
        using var nav = new ShellNavigator();
        var channelA = new ChannelNavigationArgs("https://youtube.com/@channelA", "Channel A");
        var channelB = new ChannelNavigationArgs("https://youtube.com/@channelB", "Channel B");

        Assert.True(nav.NavigateTo(NavigationPage.Channel, channelA));
        Assert.True(nav.NavigateTo(NavigationPage.Player));
        Assert.True(nav.NavigateTo(NavigationPage.Channel, channelB));

        Assert.Equal(NavigationPage.Channel, nav.PreviousPage);
        Assert.Equal(channelA, nav.PreviousParameter);
        Assert.True(nav.GoBack());
        Assert.Equal(channelA, nav.CurrentParameter);
    }

    [Fact]
    public void DirectVideoPlayback_FromHome_PushesOnlyHomeBeforePlayer()
    {
        using var nav = new ShellNavigator();

        Assert.True(nav.NavigateTo(NavigationPage.Player));
        Assert.Equal(NavigationPage.Player, nav.CurrentPage);
        Assert.Equal(NavigationPage.Home, nav.PreviousPage);
        Assert.True(nav.IsInPlayer);

        Assert.True(nav.GoBack());
        Assert.Equal(NavigationPage.Home, nav.CurrentPage);
        Assert.False(nav.CanGoBack);
        Assert.False(nav.IsInPlayer);
    }

    [Fact]
    public void PrimaryTabMetadata_ReturnsExpectedTabIds()
    {
        Assert.True(ShellNavigator.IsPrimaryTab(NavigationPage.Home));
        Assert.True(ShellNavigator.IsPrimaryTab(NavigationPage.Subscriptions));
        Assert.True(ShellNavigator.IsPrimaryTab(NavigationPage.History));
        Assert.True(ShellNavigator.IsPrimaryTab(NavigationPage.Library));
        Assert.False(ShellNavigator.IsPrimaryTab(NavigationPage.Search));
        Assert.False(ShellNavigator.IsPrimaryTab(NavigationPage.Channel));
        Assert.False(ShellNavigator.IsPrimaryTab(NavigationPage.Player));

        Assert.Equal("home", ShellNavigator.GetPrimaryTabId(NavigationPage.Home));
        Assert.Equal("library", ShellNavigator.GetPrimaryTabId(NavigationPage.Library));
        Assert.Null(ShellNavigator.GetPrimaryTabId(NavigationPage.Channel));

        using var nav = new ShellNavigator();
        Assert.False(nav.NavigateTo((NavigationPage)999));
    }

    [Fact]
    public void NavigateToChannel_WithValidUrlAndName_NavigatesWithChannelNavigationArgs()
    {
        using var navigator = new ShellNavigator();
        INavigationService nav = navigator;

        var result = nav.NavigateToChannel("https://youtube.com/@testchannel", "Test Channel");

        Assert.True(result);
        Assert.Equal(NavigationPage.Channel, nav.CurrentPage);
        var args = Assert.IsType<ChannelNavigationArgs>(nav.CurrentEntry.Parameter);
        Assert.Equal("https://youtube.com/@testchannel", args.Url);
        Assert.Equal("Test Channel", args.Name);
    }

    [Theory]
    [InlineData("https://www.youtube.com/@creator/playlists", ChannelSection.Playlists)]
    [InlineData("https://www.youtube.com/@creator/streams", ChannelSection.Live)]
    [InlineData("https://www.youtube.com/@creator/live", ChannelSection.Live)]
    [InlineData("https://www.youtube.com/@creator/channels", ChannelSection.Channels)]
    [InlineData("https://www.youtube.com/@creator/community", ChannelSection.Posts)]
    [InlineData("https://www.youtube.com/@creator/featured", ChannelSection.Videos)]
    public void NavigateToChannel_OpensLinkedTab(string url, ChannelSection expected)
    {
        using var nav = new ShellNavigator();

        Assert.True(nav.NavigateToChannel(url));

        Assert.Equal(expected, Assert.IsType<ChannelNavigationArgs>(nav.CurrentParameter).InitialSection);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NavigateToChannel_WithInvalidUrl_ThrowsArgumentException(string? invalidUrl)
    {
        using var navigator = new ShellNavigator();
        INavigationService nav = navigator;
        Assert.ThrowsAny<ArgumentException>(() => nav.NavigateToChannel(invalidUrl!));
    }

    [Fact]
    public void NavigateToSearch_WithValidQuery_NavigatesWithTrimmedString()
    {
        using var navigator = new ShellNavigator();
        INavigationService nav = navigator;

        var result = nav.NavigateToSearch("  test query  ");

        Assert.True(result);
        Assert.Equal(NavigationPage.Search, nav.CurrentPage);
        Assert.Equal("test query", nav.CurrentEntry.Parameter);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NavigateToSearch_WithInvalidQuery_ThrowsArgumentException(string? invalidQuery)
    {
        using var navigator = new ShellNavigator();
        INavigationService nav = navigator;
        Assert.ThrowsAny<ArgumentException>(() => nav.NavigateToSearch(invalidQuery!));
    }

    [Fact]
    public void NavigateToPlayer_NavigatesToPlayerPage()
    {
        using var navigator = new ShellNavigator();
        INavigationService nav = navigator;

        var result = nav.NavigateToPlayer();

        Assert.True(result);
        Assert.Equal(NavigationPage.Player, nav.CurrentPage);
    }
}