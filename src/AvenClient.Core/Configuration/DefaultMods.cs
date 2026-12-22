using AvenClient.Core.Configuration;

namespace AvenClient.Core.Configuration;

public static class DefaultMods
{
    public static RequiredModConfig AvenRpc() => new()
    {
        ProjectId = "Vrrass/AvenRPC",
        Source = "github",
        ModId = "avenrpc",
        IsEnabled = true
    };
}