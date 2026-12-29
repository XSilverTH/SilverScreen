using SilverScreen.Core.Common;
using SilverScreen.Infrastructure.Common;

namespace SilverScreen.Tests.Common;

public sealed class OfflineModeServiceTests
{
    private sealed class FakeNetworkMonitor(bool initialAvailable) : INetworkAvailabilityMonitor
    {
        public bool IsNetworkAvailable { get; private set; } = initialAvailable;
        public event EventHandler<bool>? NetworkAvailabilityChanged;

        public void SetAvailable(bool available)
        {
            IsNetworkAvailable = available;
            NetworkAvailabilityChanged?.Invoke(this, available);
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task InitializeAsync_WhenOsReportsNoNetwork_EntersOfflineModeWithoutProbing()
    {
        var probeCount = 0;
        using var monitor = new FakeNetworkMonitor(false);
        using var service = new OfflineModeService(_ =>
        {
            probeCount++;
            return Task.FromResult(true);
        }, monitor);

        await service.InitializeAsync();

        Assert.True(service.IsStartupProbeComplete);
        Assert.True(service.IsOfflineMode);
        Assert.Equal(OfflineModeReason.UnreachableOnStartup, service.Reason);
        Assert.Equal(0, probeCount);
    }

    [Fact]
    public async Task InitializeAsync_WhenYouTubeUnreachable_EntersOfflineModeAndNotifiesOnRecovery()
    {
        var reachable = false;
        using var monitor = new FakeNetworkMonitor(true);
        using var service = new OfflineModeService(_ => Task.FromResult(reachable), monitor);

        var restoredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ConnectivityRestored += (_, _) => restoredTcs.TrySetResult();

        await service.InitializeAsync();

        Assert.True(service.IsOfflineMode);
        Assert.Equal(OfflineModeReason.UnreachableOnStartup, service.Reason);

        reachable = true;
        monitor.SetAvailable(true);

        await restoredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(service.IsOfflineMode); // Never force-switches without user consent
    }

    [Fact]
    public async Task ManualOfflineMode_DoesNotNotifyOnConnectivityChanges()
    {
        using var monitor = new FakeNetworkMonitor(true);
        using var service = new OfflineModeService(_ => Task.FromResult(true), monitor);
        await service.InitializeAsync();

        Assert.False(service.IsOfflineMode);

        var notified = false;
        service.ConnectivityRestored += (_, _) => notified = true;

        service.SetOfflineMode(true, OfflineModeReason.Manual);
        monitor.SetAvailable(false);
        monitor.SetAvailable(true);
        await Task.Delay(50);

        Assert.True(service.IsOfflineMode);
        Assert.Equal(OfflineModeReason.Manual, service.Reason);
        Assert.False(notified);
    }
}
