namespace SilverScreen.Tests.Shell;

public sealed class ShellRefreshCoordinatorTests
{
    [Fact]
    public void IsLoading_WithoutHandler_ReturnsFalse()
    {
        var coordinator = new ShellRefreshCoordinator();

        Assert.False(coordinator.IsLoading);
    }

    [Fact]
    public void IsLoading_WithHandler_ReturnsHandlerResult()
    {
        var coordinator = new ShellRefreshCoordinator();
        var loading = false;

        using var _ = coordinator.RegisterActivePage(() => Task.CompletedTask, () => loading);

        Assert.False(coordinator.IsLoading);

        loading = true;
        Assert.True(coordinator.IsLoading);
    }

    [Fact]
    public async Task RefreshActivePageAsync_InvokesRegisteredHandler()
    {
        var coordinator = new ShellRefreshCoordinator();
        var invoked = false;

        using var _ = coordinator.RegisterActivePage(() =>
        {
            invoked = true;
            return Task.CompletedTask;
        }, () => false);

        await coordinator.RefreshActivePageAsync();

        Assert.True(invoked);
    }

    [Fact]
    public void NotifyLoadingChanged_FiresEventWithCurrentLoadingState()
    {
        var coordinator = new ShellRefreshCoordinator();
        var loading = false;
        var receivedStates = new List<bool>();

        using var _ = coordinator.RegisterActivePage(() => Task.CompletedTask, () => loading);
        coordinator.LoadingChanged += (_, state) => receivedStates.Add(state);

        loading = true;
        coordinator.NotifyLoadingChanged();

        loading = false;
        coordinator.NotifyLoadingChanged();

        Assert.Equal([true, false], receivedStates);
    }

    [Fact]
    public async Task RegisterActivePage_UsesMostRecentRegistrationAndRestoresPreviousOnDispose()
    {
        var coordinator = new ShellRefreshCoordinator();
        var calls = new List<string>();
        const bool pageALoading = false;
        const bool pageBLoading = true;

        using var regA = coordinator.RegisterActivePage(
            () =>
            {
                calls.Add("A");
                return Task.CompletedTask;
            },
            () => pageALoading);

        Assert.False(coordinator.IsLoading);

        var regB = coordinator.RegisterActivePage(
            () =>
            {
                calls.Add("B");
                return Task.CompletedTask;
            },
            () => pageBLoading);

        Assert.True(coordinator.IsLoading);
        await coordinator.RefreshActivePageAsync();

        regB.Dispose();

        Assert.False(coordinator.IsLoading);
        await coordinator.RefreshActivePageAsync();

        Assert.Equal(["B", "A"], calls);
    }
}