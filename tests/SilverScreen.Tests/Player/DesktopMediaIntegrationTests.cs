using SilverScreen.Shell;
using Tmds.DBus.Protocol;

namespace SilverScreen.Tests.Player;

public sealed class DesktopMediaIntegrationTests
{
    [Fact]
    public async Task IdleInhibitor_UsesIdleFlagOnly_AndClosesPortalRequestWhenPaused()
    {
        var recordedFlags = new List<uint>();
        var closedHandles = new List<ObjectPath>();
        var screenSaverCalls = 0;
        var gtkStates = new List<bool>();
        var expectedHandle = new ObjectPath("/org/freedesktop/portal/desktop/request/1_42/silverscreen_1");

        using var inhibitor = new DesktopMediaIntegration.DesktopIdleInhibitor(
            (token, flags, _) =>
            {
                recordedFlags.Add(flags);
                Assert.False(string.IsNullOrWhiteSpace(token));
                return Task.FromResult(new DesktopMediaIntegration.PortalInhibitAttemptResult(true, expectedHandle));
            },
            handle =>
            {
                closedHandles.Add(handle);
                return Task.CompletedTask;
            },
            (_, _) =>
            {
                screenSaverCalls++;
                return Task.FromResult(1u);
            },
            _ => Task.CompletedTask,
            gtkStates.Add);

        inhibitor.SetPlaying(true);
        await inhibitor.SyncDbusAsync();

        Assert.Equal([DesktopMediaIntegration.PortalIdleInhibitFlag], recordedFlags);
        Assert.Equal(8u, DesktopMediaIntegration.PortalIdleInhibitFlag);
        Assert.Equal(0, screenSaverCalls);
        Assert.Empty(closedHandles);
        Assert.Equal([true], gtkStates);

        inhibitor.SetPlaying(false);
        await inhibitor.SyncDbusAsync();

        Assert.Equal([expectedHandle], closedHandles);
        Assert.Equal([true, false], gtkStates);
    }

    [Fact]
    public async Task IdleInhibitor_FallsBackToScreenSaver_WhenPortalRejectsRequest()
    {
        var portalCalls = 0;
        var closedHandles = new List<ObjectPath>();
        var screenSaverApps = new List<string>();
        var unInhibitedCookies = new List<uint>();

        using var inhibitor = new DesktopMediaIntegration.DesktopIdleInhibitor(
            (_, _, _) =>
            {
                portalCalls++;
                return Task.FromResult(new DesktopMediaIntegration.PortalInhibitAttemptResult(false, default));
            },
            handle =>
            {
                closedHandles.Add(handle);
                return Task.CompletedTask;
            },
            (appName, _) =>
            {
                screenSaverApps.Add(appName);
                return Task.FromResult(777u);
            },
            cookie =>
            {
                unInhibitedCookies.Add(cookie);
                return Task.CompletedTask;
            },
            _ => { });

        inhibitor.SetPlaying(true);
        await inhibitor.SyncDbusAsync();

        Assert.Equal(1, portalCalls);
        Assert.Empty(closedHandles);
        Assert.Single(screenSaverApps);

        // Pausing releases the ScreenSaver cookie; resuming uses ScreenSaver without retrying rejected portal.
        inhibitor.SetPlaying(false);
        await inhibitor.SyncDbusAsync();
        Assert.Equal([777u], unInhibitedCookies);

        inhibitor.SetPlaying(true);
        await inhibitor.SyncDbusAsync();
        Assert.Equal(1, portalCalls);
        Assert.Equal(2, screenSaverApps.Count);
    }

    [Fact]
    public async Task IdleInhibitor_FallsBackToScreenSaver_WhenPortalThrows()
    {
        var screenSaverCalls = 0;
        var unInhibitedCookies = new List<uint>();

        using var inhibitor = new DesktopMediaIntegration.DesktopIdleInhibitor(
            (_, _, _) => throw new InvalidOperationException("Portal unavailable"),
            _ => Task.CompletedTask,
            (_, _) =>
            {
                screenSaverCalls++;
                return Task.FromResult(99u);
            },
            cookie =>
            {
                unInhibitedCookies.Add(cookie);
                return Task.CompletedTask;
            },
            _ => { });

        inhibitor.SetPlaying(true);
        await inhibitor.SyncDbusAsync();

        Assert.Equal(1, screenSaverCalls);

        inhibitor.SetPlaying(false);
        await inhibitor.SyncDbusAsync();

        Assert.Equal([99u], unInhibitedCookies);
    }

    [Fact]
    public async Task IdleInhibitor_ReleasesInFlightPortalHandle_IfPlaybackStopsBeforeCompletion()
    {
        var portalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPortalComplete = new TaskCompletionSource<ObjectPath>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closedHandles = new List<ObjectPath>();
        var inFlightHandle = new ObjectPath("/org/freedesktop/portal/desktop/request/1_42/inflight");

        using var inhibitor = new DesktopMediaIntegration.DesktopIdleInhibitor(
            async (_, _, _) =>
            {
                portalStarted.TrySetResult();
                var handle = await allowPortalComplete.Task;
                return new DesktopMediaIntegration.PortalInhibitAttemptResult(true, handle);
            },
            handle =>
            {
                closedHandles.Add(handle);
                return Task.CompletedTask;
            },
            (_, _) => Task.FromResult(1u),
            _ => Task.CompletedTask,
            _ => { });

        inhibitor.SetPlaying(true);
        await portalStarted.Task;

        inhibitor.SetPlaying(false);
        allowPortalComplete.TrySetResult(inFlightHandle);
        await inhibitor.SyncDbusAsync();

        Assert.Equal([inFlightHandle], closedHandles);
    }

    [Fact]
    public void TryBuildPortalRequestPath_FormatsUniqueNameAndToken()
    {
        var path = DesktopMediaIntegration.TryBuildPortalRequestPath(":1.31709", "silverscreen_1");
        Assert.Equal(new ObjectPath("/org/freedesktop/portal/desktop/request/1_31709/silverscreen_1"), path);

        Assert.Null(DesktopMediaIntegration.TryBuildPortalRequestPath(null, "silverscreen_1"));
        Assert.Null(DesktopMediaIntegration.TryBuildPortalRequestPath(":", "silverscreen_1"));
        Assert.Null(DesktopMediaIntegration.TryBuildPortalRequestPath(":1.31709", ""));
    }
}
