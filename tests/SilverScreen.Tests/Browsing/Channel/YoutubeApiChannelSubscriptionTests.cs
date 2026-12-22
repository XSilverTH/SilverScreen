using System.Reflection;
using SilverScreen.Infrastructure.Browsing.Channel;
using YoutubeAPI.Clients;
using YoutubeAPI.Models.ValueTypes;
using ApiChannel = YoutubeAPI.Models.Channels.Channel;

namespace SilverScreen.Tests.Browsing.Channel;

public sealed class YoutubeApiChannelSubscriptionTests
{
    private const string ChannelIdValue = "UC1234567890123456789012";
    private const string Handle = "@example";

    [Theory]
    [InlineData(true, "SubscribeAsync")]
    [InlineData(false, "UnsubscribeAsync")]
    public async Task MutateSubscriptionAsync_ResolvesHandleBeforeMutating(bool subscribe, string mutation)
    {
        var channels = DispatchProxy.Create<IChannelsClient, ChannelsProxy>();
        var proxy = (ChannelsProxy)channels;
        var resolvedId = new ChannelId(ChannelIdValue);
        proxy.GetChannel = (_, _) => Task.FromResult(new ApiChannel(
            resolvedId, "Example", Handle, new Uri("https://www.youtube.com/@example"),
            [], false, null, "", []));

        var actualId =
            await YoutubeApiChannelService.MutateSubscriptionAsync(channels, Handle, subscribe, CancellationToken.None);

        Assert.Equal(resolvedId, actualId);
        Assert.Equal(["GetAsync", mutation], proxy.Calls.Select(call => call.Method).ToArray());
        Assert.Equal(ChannelReference.FromHandle(Handle), proxy.Calls[0].Reference);
        Assert.Equal(ChannelReference.FromId(resolvedId), proxy.Calls[1].Reference);
    }

    [Fact]
    public async Task MutateSubscriptionAsync_DoesNotMutateWhenResolutionFails()
    {
        var channels = DispatchProxy.Create<IChannelsClient, ChannelsProxy>();
        var proxy = (ChannelsProxy)channels;
        proxy.GetChannel = (_, _) => throw new InvalidOperationException("resolution failed");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            YoutubeApiChannelService.MutateSubscriptionAsync(channels, Handle, true, CancellationToken.None));

        Assert.Equal(["GetAsync"], proxy.Calls.Select(call => call.Method).ToArray());
    }

    public class ChannelsProxy : DispatchProxy
    {
        public List<(string Method, ChannelReference Reference)> Calls { get; } = [];
        public Func<ChannelReference, CancellationToken, Task<ApiChannel>>? GetChannel { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var reference = (ChannelReference)args![0]!;
            Calls.Add((targetMethod!.Name, reference));
            return targetMethod.Name switch
            {
                "GetAsync" when targetMethod.GetParameters()[0].ParameterType == typeof(ChannelReference) =>
                    GetChannel!(reference, (CancellationToken)args[1]!),
                "SubscribeAsync" or "UnsubscribeAsync" => Task.CompletedTask,
                _ => throw new NotSupportedException(targetMethod.Name)
            };
        }
    }
}