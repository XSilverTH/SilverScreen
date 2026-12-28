using Adw;
using Giral;
using GObject;
using Gtk;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SilverScreen.Browsing.Components;
using SilverScreen.Core.Browsing.Channel;
using SilverScreen.Core.Common;

namespace SilverScreen.Browsing.Channel;

[View(Composable = true)]
public sealed partial class ChannelLiveView : View<Bin>, IFeatureScope, IChannelSectionView
{
    private static readonly ILogger Logger = Log.ForContext<ChannelLiveView>();
    private string? _channel;
    private string _channelName = string.Empty;
    private ChannelLiveFeed _feed = null!;
    private VideoListView _list = null!;
    private double? _pendingScroll;
    private string? _preRefreshContinuation;

    public ScrolledWindow ScrolledWindow => _list.ScrolledWindow;
    public bool IsLoading => _list.IsLoading;
    public event EventHandler<bool>? RefreshLoadingChanged;

    public void SetChannel(string channel, string name)
    {
        if (string.Equals(channel, _channel, StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                _channelName = name;
                _feed.UpdateChannelName(name);
            }

            return;
        }

        ConfigureChannel(channel, name);
        _feed.RefreshAsync(_list.GetBatchSize()).FireAndForget(Logger);
    }

    public Task RefreshAsync()
    {
        if (_channel is null)
            return Task.CompletedTask;

        if (!_feed.IsLoading)
            _preRefreshContinuation = _feed.ContinuationToken;
        _pendingScroll = null;
        return _list.RefreshAsync();
    }

    public object? CaptureState()
    {
        if (_channel is null)
            return null;

        var feed = _feed.CaptureSnapshot();
        if (_feed.IsLoading && feed.Videos.Count == 0)
            return null;

        if (feed.HasMore && feed.ContinuationToken is null)
            feed = feed with { ContinuationToken = _preRefreshContinuation };

        return new Snapshot(_channel, _channelName, feed, _pendingScroll ?? _list.Vadjustment?.Value ?? 0);
    }

    public void RestoreState(object? state)
    {
        if (state is not Snapshot saved)
            return;

        if (!string.Equals(saved.Channel, _channel, StringComparison.Ordinal))
            ConfigureChannel(saved.Channel, saved.ChannelName);
        _feed.RestoreSnapshot(saved.Feed);
        _pendingScroll = saved.Scroll;
        if (ScrolledWindow.GetMapped())
            ApplyPendingScroll();
    }

    public static void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<IVideoListSource>(static sp =>
            new ChannelLiveFeed(sp.GetRequiredService<IChannelLiveService>()));
    }

    protected override void OnInitialized()
    {
        _feed = (ChannelLiveFeed)Context.Services.GetRequiredService<IVideoListSource>();
        _list = (VideoListView)VideoListHost.MountedView!;
        _list.RefreshLoadingChanged += OnLoadingChanged;
        SignalHandler<Widget> onMap = (_, _) => ApplyPendingScroll();
        ScrolledWindow.OnMap += onMap;
        Lifetime.OnRetire(() =>
        {
            ScrolledWindow.OnMap -= onMap;
            _list.RefreshLoadingChanged -= OnLoadingChanged;
            _feed.Dispose();
        });
    }

    private void ConfigureChannel(string channel, string name)
    {
        _channel = channel;
        _channelName = name;
        _preRefreshContinuation = null;
        _pendingScroll = null;
        _feed.SetChannel(channel, name);
    }

    private void ApplyPendingScroll()
    {
        if (_pendingScroll is not { } scroll)
            return;
        _pendingScroll = null;
        _list.RestoreScrollValue(scroll);
    }

    private void OnLoadingChanged(object? sender, bool loading)
    {
        RefreshLoadingChanged?.Invoke(this, loading);
    }

    private sealed record Snapshot(string Channel, string ChannelName, FeedEngineSnapshot Feed, double Scroll);
}