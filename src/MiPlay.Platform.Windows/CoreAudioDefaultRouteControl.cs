using System.Runtime.InteropServices;
using DLNACast.Core.Audio;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace MiPlay.Platform.Windows;

internal sealed class CoreAudioDefaultRouteControl : IWindowsDefaultRouteControl
{
    private const int EndpointNotFound = unchecked((int)0x80070490);

    public string? GetDefault(Role role)
    {
        using var enumerator = new MMDeviceEnumerator();
        try
        {
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, role);
            return device.ID;
        }
        catch (COMException exception) when (exception.HResult == EndpointNotFound) { return null; }
    }

    public bool IsActiveRenderEndpoint(string endpointId)
    {
        using var enumerator = new MMDeviceEnumerator();
        try
        {
            using var device = enumerator.GetDevice(endpointId);
            return device.DataFlow == DataFlow.Render && device.State == DeviceState.Active;
        }
        catch (COMException exception) when (exception.HResult == EndpointNotFound) { return false; }
    }

    public void SetDefault(string endpointId, Role role) => WindowsAudioPolicy.SetDefaultEndpoint(endpointId, role);

    public IDisposable Watch(Action<Role, string?> onChanged) => new DefaultRouteWatch(onChanged);

    private sealed class DefaultRouteWatch : IMMNotificationClient, IDisposable
    {
        private readonly MMDeviceEnumerator enumerator = new();
        private readonly Action<Role, string?> onChanged;

        internal DefaultRouteWatch(Action<Role, string?> onChanged)
        {
            this.onChanged = onChanged;
            try { Marshal.ThrowExceptionForHR(enumerator.RegisterEndpointNotificationCallback(this)); }
            catch { enumerator.Dispose(); throw; }
        }

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string? endpointId)
        {
            if (flow == DataFlow.Render && role is Role.Console or Role.Multimedia) onChanged(role, endpointId);
        }

        public void OnDeviceStateChanged(string endpointId, DeviceState state) { }
        public void OnDeviceAdded(string endpointId) { }
        public void OnDeviceRemoved(string endpointId) { }
        public void OnPropertyValueChanged(string endpointId, PropertyKey key) { }

        public void Dispose()
        {
            try { Marshal.ThrowExceptionForHR(enumerator.UnregisterEndpointNotificationCallback(this)); }
            finally { enumerator.Dispose(); }
        }
    }
}
