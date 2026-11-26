using NAudio.CoreAudioApi;

namespace MiPlay.Platform.Windows;

internal sealed record EndpointMuteNotification(bool Muted, Guid EventContext);

internal interface IEndpointMuteControl : IDisposable
{
    bool Muted { get; }
    event Action<EndpointMuteNotification>? Changed;
    void SetMute(bool muted, Guid eventContext);
}

/// <summary>
/// Shares ownership during overlapping capture replacements on the same endpoint.
/// Only the last lease restores a mute change, and an external mute change relinquishes ownership.
/// </summary>
internal sealed class EndpointMuteCoordinator(
    Func<string, IEndpointMuteControl> openEndpoint, EndpointMuteRecoveryJournal? journal = null)
{
    internal static EndpointMuteCoordinator Shared { get; } = new(WasapiEndpointMuteControl.Open,
        new EndpointMuteRecoveryJournal(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiPlayDesktop", "endpoint-mute")));
    private readonly object gate = new();
    private readonly Dictionary<string, State> endpoints = new(StringComparer.OrdinalIgnoreCase);

    internal IDisposable Acquire(string endpointId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointId);
        lock (gate)
        {
            if (endpoints.TryGetValue(endpointId, out var existing))
            {
                existing.Leases++;
                return new Lease(this, endpointId, existing);
            }
            var record = journal?.Open(endpointId);
            State state;
            try { state = new State(openEndpoint(endpointId), record); }
            catch { record?.Dispose(); throw; }
            try { state.Mute(); }
            catch (Exception exception)
            {
                try { state.RestoreAndDispose(); }
                catch (Exception cleanup) { throw new AggregateException("无法静音本机，恢复原静音状态时也发生错误。", exception, cleanup); }
                throw;
            }
            endpoints.Add(endpointId, state);
            return new Lease(this, endpointId, state);
        }
    }

    internal string[] GetAbandonedEndpoints() => journal?.GetAbandonedEndpoints() ?? [];

    internal void ResolveAbandonedMute(string endpointId, bool restoreSound)
    {
        lock (gate)
        {
            if (journal is null || endpoints.ContainsKey(endpointId)) return;
            using var record = journal.Open(endpointId);
            if (!record.Exists) return;
            if (restoreSound)
            {
                using var control = openEndpoint(endpointId);
                if (control.Muted) control.SetMute(false, Guid.NewGuid());
                if (control.Muted) throw new InvalidOperationException("Windows 未确认已解除该设备的静音。");
            }
            record.Disarm();
        }
    }

    private void Release(string endpointId, State state)
    {
        lock (gate)
        {
            if (--state.Leases > 0) return;
            // Keep acquisition serialized with restoration: a replacement must not
            // observe our old mute as the user's original mute.
            endpoints.Remove(endpointId);
            state.RestoreAndDispose();
        }
    }

    private sealed class State
    {
        private readonly IEndpointMuteControl control;
        private readonly EndpointMuteRecoveryJournal.Record? record;
        private readonly Guid context = Guid.NewGuid();
        private bool originalMute, attemptedMute;
        private int observedMute, externalMuteChange;
        internal int Leases = 1;

        internal State(IEndpointMuteControl control, EndpointMuteRecoveryJournal.Record? record)
        {
            this.control = control;
            this.record = record;
        }

        internal void Mute()
        {
            control.Changed += OnChanged;
            originalMute = control.Muted;
            Volatile.Write(ref observedMute, originalMute ? 1 : 0);
            if (originalMute) return;
            record?.Arm();
            attemptedMute = true;
            if (Volatile.Read(ref externalMuteChange) != 0)
            {
                record?.Disarm();
                return;
            }
            control.SetMute(true, context);
            if (!control.Muted) throw new InvalidOperationException("Windows 未确认本机输出已静音。");
        }

        private void OnChanged(EndpointMuteNotification notification)
        {
            var current = notification.Muted ? 1 : 0;
            var previous = Interlocked.Exchange(ref observedMute, current);
            // Volume-only notifications also contain Muted. Do not confuse a
            // volume adjustment at the same mute state with a mute override.
            if (notification.EventContext != context && previous != current)
            {
                Interlocked.Exchange(ref externalMuteChange, 1);
                try { record?.Disarm(); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // In-memory ownership is still relinquished. Normal stop retries journal cleanup.
                }
            }
        }

        internal void RestoreAndDispose()
        {
            try
            {
                // If another client unmuted/remuted the endpoint, leave its choice
                // alone. The final read also protects against a late notification.
                if (attemptedMute && !originalMute && Volatile.Read(ref externalMuteChange) == 0 && control.Muted)
                {
                    control.SetMute(false, context);
                    if (control.Muted) throw new InvalidOperationException("Windows 未确认已恢复原静音状态。");
                }
                if (attemptedMute) record?.Disarm();
            }
            finally
            {
                control.Changed -= OnChanged;
                try { control.Dispose(); }
                finally { record?.Dispose(); }
            }
        }
    }

    private sealed class Lease(EndpointMuteCoordinator owner, string endpointId, State state) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) owner.Release(endpointId, state);
        }
    }
}

internal sealed class WasapiEndpointMuteControl : IEndpointMuteControl
{
    private readonly MMDevice device;
    private readonly AudioEndpointVolume volume;
    private bool disposed;
    public event Action<EndpointMuteNotification>? Changed;
    public bool Muted => volume.Mute;

    private WasapiEndpointMuteControl(MMDevice device)
    {
        this.device = device;
        volume = device.AudioEndpointVolume;
        volume.OnVolumeNotification += OnVolumeNotification;
    }

    internal static IEndpointMuteControl Open(string endpointId)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = enumerator.GetDevice(endpointId);
        try { return new WasapiEndpointMuteControl(device); }
        catch { device.Dispose(); throw; }
    }

    private void OnVolumeNotification(AudioVolumeNotificationData notification) =>
        Changed?.Invoke(new(notification.Muted, notification.EventContext));

    public void SetMute(bool muted, Guid eventContext)
    {
        // NAudio passes NotificationGuid through to IAudioEndpointVolume::SetMute.
        // This wrapper owns a separate MMDevice/AudioEndpointVolume instance.
        volume.NotificationGuid = eventContext;
        volume.Mute = muted;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        volume.OnVolumeNotification -= OnVolumeNotification;
        device.Dispose();
    }
}
