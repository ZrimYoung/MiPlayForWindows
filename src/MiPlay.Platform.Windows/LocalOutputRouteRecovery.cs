using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace MiPlay.Platform.Windows;

public sealed record RecoverableLocalAudioRoute(Guid Id, string VirtualOutputName,
    string? PreviousConsoleOutputName, string? PreviousMultimediaOutputName);

public static class LocalOutputRouteRecovery
{
    public static RecoverableLocalAudioRoute? GetPendingRoute()
    {
        var route = WindowsDefaultRouteCoordinator.Shared.GetAbandonedRoute();
        if (route is null) return null;

        using var enumerator = new MMDeviceEnumerator();
        return new(route.Id, GetName(enumerator, route.VirtualEndpointId)!,
            GetName(enumerator, route.PreviousConsoleEndpointId), GetName(enumerator, route.PreviousMultimediaEndpointId));
    }

    public static void Resolve(RecoverableLocalAudioRoute route, bool restoreOutput) =>
        WindowsDefaultRouteCoordinator.Shared.ResolveAbandonedRoute(route.Id, restoreOutput);

    private static string? GetName(MMDeviceEnumerator enumerator, string? endpointId)
    {
        if (endpointId is null) return null;
        try
        {
            using var device = enumerator.GetDevice(endpointId);
            return device.FriendlyName;
        }
        catch (COMException) { return "未连接的音频输出"; }
    }
}
