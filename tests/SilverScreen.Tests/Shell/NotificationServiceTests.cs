using Microsoft.Extensions.DependencyInjection;
using SilverScreen.Core.Player;

namespace SilverScreen.Tests.Shell;

public sealed class NotificationServiceTests
{
    [Fact]
    public void NotificationService_InitialState_HasNoOverlayAttached()
    {
        var service = new NotificationService();
        Assert.False(service.IsOverlayAttached);
    }

    [Fact]
    public void Attach_WithNullArguments_ThrowsArgumentNullException()
    {
        var service = new NotificationService();
        Assert.Throws<ArgumentNullException>(() => service.Attach(null!, null!, null!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ShowToast_NullOrWhitespace_DoesNotThrowEvenWithoutOverlay(string? invalidMessage)
    {
        var service = new NotificationService();
        service.ShowToast(invalidMessage!);
    }

    [Fact]
    public void ShowToast_WithoutOverlay_DropsSilentlyWithoutThrowing()
    {
        var service = new NotificationService();
        service.ShowToast("A notification message");
        service.ShowActionToast("Action message", "Undo", () => { });
    }

    [Fact]
    public void Detach_ClearsOverlay()
    {
        var service = new NotificationService();
        service.Detach();
        Assert.False(service.IsOverlayAttached);
    }

    [Fact]
    public void DependencyInjection_RegistersWindowScopedNavigationAndNotificationServices()
    {
        using var provider = ApplicationComposition.CreateServiceProvider(new ApplicationConfiguration());
        using var scopeA = provider.CreateScope();
        using var scopeB = provider.CreateScope();

        var navInterfaceA = scopeA.ServiceProvider.GetRequiredService<INavigationService>();
        var navConcreteA = scopeA.ServiceProvider.GetRequiredService<ShellNavigator>();
        Assert.Same(navInterfaceA, navConcreteA);

        var navConcreteB = scopeB.ServiceProvider.GetRequiredService<ShellNavigator>();
        Assert.NotSame(navConcreteA, navConcreteB);

        var notifyInterfaceA = scopeA.ServiceProvider.GetRequiredService<INotificationService>();
        var notifyConcreteA = scopeA.ServiceProvider.GetRequiredService<NotificationService>();
        Assert.Same(notifyInterfaceA, notifyConcreteA);

        var notifyConcreteB = scopeB.ServiceProvider.GetRequiredService<NotificationService>();
        Assert.NotSame(notifyConcreteA, notifyConcreteB);
    }

    [Fact]
    public void DependencyInjection_RegistersLazyPlaybackAndPlayerDependencies()
    {
        using var provider = ApplicationComposition.CreateServiceProvider(new ApplicationConfiguration());
        using var scope = provider.CreateScope();

        var lazyPlayback = scope.ServiceProvider.GetRequiredService<Lazy<IPlaybackService>>();
        var lazyPlayerDeps = scope.ServiceProvider.GetRequiredService<Lazy<PlayerDependencies>>();
        var presence = scope.ServiceProvider.GetRequiredService<IPlaybackPresenceService>();

        Assert.False(lazyPlayback.IsValueCreated);
        Assert.False(lazyPlayerDeps.IsValueCreated);
        Assert.NotNull(presence);
        Assert.False(string.IsNullOrWhiteSpace(ApplicationMetadata.Version));
    }
}
