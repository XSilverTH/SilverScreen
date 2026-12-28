using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Serilog;
using SilverScreen.Core.Common;
using SilverScreen.Core.Player;

namespace SilverScreen.Infrastructure.Player;

internal sealed class MpvIpcPlaybackObserver : IDisposable
{
    internal const int PropertyRequestIdOffset = 100;
    private static readonly ILogger Logger = Log.ForContext<MpvIpcPlaybackObserver>();

    internal static readonly string[] ObservedProperties =
        ["time-pos", "duration", "pause", "playlist-pos", "speed"];

    private readonly CancellationTokenSource _cancellation = new();
    private readonly string _endpoint;
    private readonly DirectoryInfo _endpointDirectory;
    private readonly Task _observation;
    private readonly Process _process;
    private readonly Action<PlaybackPresenceState> _stateChanged;
    private int _disposed;

    public MpvIpcPlaybackObserver(Process process, string endpoint, DirectoryInfo endpointDirectory,
        Action<PlaybackPresenceState> stateChanged)
    {
        _process = process;
        _endpoint = endpoint;
        _endpointDirectory = endpointDirectory;
        _stateChanged = stateChanged;
        _observation = ObserveAsync();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cancellation.Cancel();
        DeleteEndpoint();
        ObserveCompletionAsync().FireAndForget(Logger);
    }

    private async Task ObserveCompletionAsync()
    {
        try
        {
            await _observation.ConfigureAwait(false);
        }
        catch
        {
            // Best-effort observer must never affect MPV process cleanup.
        }
        finally
        {
            _cancellation.Dispose();
        }
    }

    private async Task ObserveAsync()
    {
        try
        {
            using var socket = await ConnectAsync(_cancellation.Token).ConfigureAwait(false);
            if (socket is null) return;

            await using var stream = new NetworkStream(socket, false);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
            {
                AutoFlush = true
            };
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            await SubscribeAsync(writer, _cancellation.Token).ConfigureAwait(false);

            var state = PlaybackPresenceState.CreateInitial(DateTimeOffset.UtcNow);
            var hasPause = false;
            var hasTimeline = false;
            var hasPlaylistPosition = false;
            while (await reader.ReadLineAsync(_cancellation.Token).ConfigureAwait(false) is { } line)
            {
                if (!MpvIpcPlaybackProtocol.TryApply(line, ref state, out var property)) continue;
                switch (property)
                {
                    case "pause": hasPause = true; break;
                    case "time-pos" or "duration": hasTimeline = true; break;
                    case "playlist-pos": hasPlaylistPosition = true; break;
                }

                if (hasPause && hasTimeline && hasPlaylistPosition) _stateChanged(state);
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "Could not observe external MPV playback through IPC at {Endpoint}", _endpoint);
        }
        finally
        {
            DeleteEndpoint();
        }
    }

    private async Task<Socket?> ConnectAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && !_process.HasExited)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(_endpoint), cancellationToken)
                    .ConfigureAwait(false);
                return socket;
            }
            catch (SocketException)
            {
                socket.Dispose();
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
            }
        }

        return null;
    }

    private static async Task SubscribeAsync(StreamWriter writer, CancellationToken cancellationToken)
    {
        for (var index = 0; index < ObservedProperties.Length; index++)
        {
            var property = ObservedProperties[index];
            await writer.WriteLineAsync(
                $"{{\"command\":[\"get_property\",\"{property}\"],\"request_id\":{PropertyRequestIdOffset + index}}}"
                    .AsMemory(), cancellationToken).ConfigureAwait(false);
            await writer.WriteLineAsync(
                $"{{\"command\":[\"observe_property\",{index},\"{property}\"]}}".AsMemory(),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private void DeleteEndpoint()
    {
        try
        {
            File.Delete(_endpoint);
            _endpointDirectory.Delete(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

internal static class MpvIpcPlaybackProtocol
{
    public static bool TryApply(string message, ref PlaybackPresenceState state, out string? property)
    {
        property = null;
        if (string.IsNullOrWhiteSpace(message))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data))
                return false;

            if (root.TryGetProperty("event", out var eventProp) &&
                eventProp.ValueKind == JsonValueKind.String &&
                eventProp.ValueEquals("property-change"u8))
            {
                if (root.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                    property = nameProp.GetString();
            }
            else if (root.TryGetProperty("request_id", out var reqIdProp) &&
                     reqIdProp.ValueKind == JsonValueKind.Number &&
                     reqIdProp.TryGetInt32(out var requestId))
            {
                var idx = requestId - MpvIpcPlaybackObserver.PropertyRequestIdOffset;
                if ((uint)idx < (uint)MpvIpcPlaybackObserver.ObservedProperties.Length)
                    property = MpvIpcPlaybackObserver.ObservedProperties[idx];
            }

            if (property is null)
                return false;

            var observedAt = DateTimeOffset.UtcNow;
            switch (property)
            {
                case "time-pos" when TryGetNonNegativeDouble(data, out var pos):
                    state = state with { Position = TimeSpan.FromSeconds(pos), ObservedAt = observedAt };
                    return true;
                case "duration" when TryGetNonNegativeDouble(data, out var dur):
                    state = state with { Duration = TimeSpan.FromSeconds(dur), ObservedAt = observedAt };
                    return true;
                case "pause" when data.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    state = state with { IsPaused = data.ValueKind == JsonValueKind.True, ObservedAt = observedAt };
                    return true;
                case "playlist-pos"
                    when data.ValueKind == JsonValueKind.Number && data.TryGetInt32(out var playlistPos):
                    state = state with { PlaylistIndex = playlistPos, ObservedAt = observedAt };
                    return true;
                case "speed" when data.ValueKind == JsonValueKind.Number && data.TryGetDouble(out var speed) &&
                                  double.IsFinite(speed) && speed > 0:
                    state = state with { Speed = speed, ObservedAt = observedAt };
                    return true;
                default:
                    property = null;
                    return false;
            }
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetNonNegativeDouble(JsonElement element, out double value)
    {
        if (element.ValueKind == JsonValueKind.Number &&
            element.TryGetDouble(out value) &&
            double.IsFinite(value) &&
            value >= 0)
            return true;

        value = 0;
        return false;
    }
}