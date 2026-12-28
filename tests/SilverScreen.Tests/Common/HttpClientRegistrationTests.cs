using System.Net;
using Microsoft.Extensions.DependencyInjection;
using SilverScreen.Core.Domain;
using SilverScreen.Core.Player;
using SilverScreen.Infrastructure.Common;
using SilverScreen.Infrastructure.Domain;
using SilverScreen.Infrastructure.Player;
using SilverScreen.Shell;

namespace SilverScreen.Tests.Common;

public sealed class HttpClientRegistrationTests
{
    [Fact]
    public void AddSilverScreenHttpClients_ConfiguresNamedClientsWithHttp2AndServiceTimeouts()
    {
        var services = new ServiceCollection();
        services.AddSilverScreenHttpClients();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
        var factory = provider.GetRequiredService<IHttpClientFactory>();

        using var thumbnailClient = factory.CreateClient(HttpClientNames.Thumbnails);
        Assert.Equal(ThumbnailCacheService.DefaultTimeout, thumbnailClient.Timeout);
        Assert.Equal(HttpVersion.Version20, thumbnailClient.DefaultRequestVersion);
        Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, thumbnailClient.DefaultVersionPolicy);

        using var rydClient = factory.CreateClient(HttpClientNames.ReturnYouTubeDislike);
        Assert.Equal(ReturnYouTubeDislikeService.DefaultTimeout, rydClient.Timeout);
        Assert.Equal(HttpVersion.Version20, rydClient.DefaultRequestVersion);
        Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, rydClient.DefaultVersionPolicy);

        using var sponsorBlockClient = factory.CreateClient(HttpClientNames.SponsorBlock);
        Assert.Equal(SponsorBlockService.DefaultTimeout, sponsorBlockClient.Timeout);
        Assert.Equal(HttpVersion.Version20, sponsorBlockClient.DefaultRequestVersion);
        Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, sponsorBlockClient.DefaultVersionPolicy);
    }

    [Fact]
    public void ApplicationComposition_ResolvesHttpBackedSingletons()
    {
        using var provider = ApplicationComposition.CreateServiceProvider(new ApplicationConfiguration());

        var thumbnailService = provider.GetRequiredService<IThumbnailService>();
        var engagementService = provider.GetRequiredService<IVideoEngagementService>();
        var sponsorBlockService = provider.GetRequiredService<ISponsorBlockService>();

        Assert.IsType<ThumbnailCacheService>(thumbnailService);
        Assert.IsType<ReturnYouTubeDislikeService>(engagementService);
        Assert.IsType<SponsorBlockService>(sponsorBlockService);

        Assert.Same(thumbnailService, provider.GetRequiredService<IThumbnailService>());
        Assert.Same(engagementService, provider.GetRequiredService<IVideoEngagementService>());
        Assert.Same(sponsorBlockService, provider.GetRequiredService<ISponsorBlockService>());
    }
}
