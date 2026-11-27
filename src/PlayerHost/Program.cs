using System.Windows;
using Muqi.Application;
using Muqi.Infrastructure;

namespace Muqi.PlayerHost;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        HostChannel? channel = null;
        try
        {
            channel = HostChannel.ConnectChildAsync("PlayerHost", timeout.Token).GetAwaiter().GetResult();
            var frame = channel.ReadAsync(timeout.Token).GetAwaiter().GetResult();
            if (frame.Type == "thumbnail")
            {
                var request = HostChannel.Payload<ThumbnailRequest>(frame);
                var image = ThumbnailCapture.Take(request, timeout.Token);
                channel.SendAsync(image == null ? "thumbnail-unavailable" : "thumbnail", image, timeout.Token)
                    .GetAwaiter().GetResult();
                return 0;
            }
            if (frame.Type != "play") return 2;
            var app = new System.Windows.Application();
            app.Run(new PlayerWindow(channel, HostChannel.Payload<PlayerRequest>(frame)));
            return 0;
        }
        catch { return 1; }
        finally { channel?.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }
}

