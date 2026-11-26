using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace MiPlay.Platform.Windows;

public sealed record RecoverableLocalOutput(string EndpointId, string DisplayName);

public static class LocalOutputMuteRecovery
{
    public static IReadOnlyList<RecoverableLocalOutput> GetPendingOutputs()
    {
        var endpoints = EndpointMuteCoordinator.Shared.GetAbandonedEndpoints();
        if (endpoints.Length == 0) return [];

        using var enumerator = new MMDeviceEnumerator();
        return endpoints.Select(endpointId => new RecoverableLocalOutput(endpointId, GetName(enumerator, endpointId))).ToArray();
    }

    public static void Resolve(RecoverableLocalOutput output, bool restoreSound) =>
        EndpointMuteCoordinator.Shared.ResolveAbandonedMute(output.EndpointId, restoreSound);

    private static string GetName(MMDeviceEnumerator enumerator, string endpointId)
    {
        try
        {
            using var device = enumerator.GetDevice(endpointId);
            return device.FriendlyName;
        }
        catch (COMException) { return "未连接的音频输出"; }
    }
}
