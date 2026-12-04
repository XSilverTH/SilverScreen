using Microsoft.Extensions.DependencyInjection;
using SilverScreen.Core.Player;
using SilverScreen.Infrastructure.Player;
using SilverScreen.Infrastructure.YouTube;

namespace SilverScreen.Tests.Player;

public sealed class YouTubePlaybackTelemetryTests
{
    [Fact]
    public void DependencyInjectionResolvesTelemetryServiceWithClientProvider()
    {
        var services = new ServiceCollection();
        services.AddSilverScreenServices(new ApplicationConfiguration());

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });

        var telemetry = provider.GetRequiredService<IYouTubePlaybackTelemetryService>();
        Assert.IsType<YouTubePlaybackTelemetryService>(telemetry);
    }
}
