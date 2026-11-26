using NAudio.CoreAudioApi;

namespace MiPlay.Platform.Windows;

internal interface IWindowsDefaultRouteControl
{
    string? GetDefault(Role role);
    bool IsActiveRenderEndpoint(string endpointId);
    void SetDefault(string endpointId, Role role);
    IDisposable Watch(Action<Role, string?> onChanged);
}

internal sealed class WindowsDefaultRouteLease(string? previousMultimediaEndpointId, Func<bool> isCurrent, Action release)
    : IDisposable
{
    private int disposed;
    public string? PreviousMultimediaEndpointId { get; } = previousMultimediaEndpointId;
    public bool IsCurrent => Volatile.Read(ref disposed) == 0 && isCurrent();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0) release();
    }
}

/// <summary>Temporarily directs media and console playback to an existing render endpoint.</summary>
internal sealed class WindowsDefaultRouteCoordinator(
    IWindowsDefaultRouteControl control, WindowsDefaultRouteRecoveryJournal? journal = null)
{
    internal static WindowsDefaultRouteCoordinator Shared { get; } = new(new CoreAudioDefaultRouteControl(),
        new WindowsDefaultRouteRecoveryJournal(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiPlayDesktop", "default-route")));

    private static readonly Role[] Roles = [Role.Console, Role.Multimedia];
    private readonly object gate = new();
    private RouteState? active;

    internal WindowsDefaultRouteLease Acquire(string virtualEndpointId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualEndpointId);
        lock (gate)
        {
            if (active is { } existing)
            {
                if (!SameEndpoint(existing.VirtualEndpointId, virtualEndpointId) || !IsCurrent(existing))
                    throw new InvalidOperationException("当前投放的音频路由已改变。请先停止投放。");
                existing.Leases++;
                return MakeLease(existing);
            }

            if (!control.IsActiveRenderEndpoint(virtualEndpointId))
                throw new InvalidOperationException("选择的虚拟播放设备未连接或已停用。");

            var record = journal?.Open();
            var state = new RouteState(virtualEndpointId, record);
            try
            {
                if (record is not null && record.Read() is { } abandoned)
                {
                    if (HasPendingRole(abandoned))
                        throw new InvalidOperationException("请先在设置中处理上次投放留下的音频路由。");
                    record.Clear();
                }

                var previous = Roles.ToDictionary(role => role, role => control.GetDefault(role)
                    ?? throw new InvalidOperationException("Windows 没有可以在投放结束后恢复的默认播放设备。"));
                state.PreviousMultimediaEndpointId = SameEndpoint(previous[Role.Multimedia], virtualEndpointId)
                    ? null : previous[Role.Multimedia];
                state.Watch = control.Watch(state.OnDefaultChanged);
                foreach (var role in Roles)
                {
                    var original = previous[role];
                    if (state.WasRelinquished(role) || !SameEndpoint(control.GetDefault(role), original))
                        throw new InvalidOperationException("Windows 默认播放设备在准备投放时发生了变化。");
                    if (SameEndpoint(original, virtualEndpointId)) continue;

                    var snapshot = WithPrevious(state.Pending, role, original);
                    record?.Write(snapshot);
                    if (state.WasRelinquished(role) || !SameEndpoint(control.GetDefault(role), original))
                    {
                        record?.Write(state.Pending);
                        throw new InvalidOperationException("Windows 默认播放设备在准备投放时发生了变化。");
                    }
                    state.Pending = snapshot;
                    control.SetDefault(virtualEndpointId, role);
                    if (!SameEndpoint(control.GetDefault(role), virtualEndpointId))
                        throw new InvalidOperationException("Windows 未确认已切换到虚拟播放设备。");
                }
                if (!IsCurrent(state)) throw new InvalidOperationException("Windows 默认播放设备已被切换。");
                active = state;
                return MakeLease(state);
            }
            catch (Exception startError)
            {
                try { RestoreAndClose(state); }
                catch (Exception cleanupError)
                {
                    throw new AggregateException("无法建立虚拟音频路由，恢复原路由时也发生错误。", startError, cleanupError);
                }
                throw;
            }
        }
    }

    internal DefaultRouteSnapshot? GetAbandonedRoute()
    {
        lock (gate)
        {
            if (active is not null || journal is null) return null;
            WindowsDefaultRouteRecoveryJournal.Record record;
            try { record = journal.Open(); }
            catch (IOException exception) when ((exception.HResult & 0xffff) is 32 or 33)
            {
                return null; // Another process owns the route.
            }
            using (record)
            {
                var abandoned = record.Read();
                return abandoned is not null && HasPendingRole(abandoned) ? abandoned : null;
            }
        }
    }

    internal void ResolveAbandonedRoute(Guid id, bool restore)
    {
        lock (gate)
        {
            if (active is not null) throw new InvalidOperationException("请先停止正在使用虚拟设备的投放。");
            if (journal is null) return;
            using var record = journal.Open();
            if (record.Read() is not { } abandoned || abandoned.Id != id) return;
            if (restore) Restore(abandoned, record, _ => false);
            else record.Clear();
        }
    }

    private WindowsDefaultRouteLease MakeLease(RouteState state) => new(state.PreviousMultimediaEndpointId,
        () => { lock (gate) return ReferenceEquals(active, state) && IsCurrent(state); },
        () => Release(state));

    private bool IsCurrent(RouteState state)
    {
        if (!control.IsActiveRenderEndpoint(state.VirtualEndpointId)) return false;
        foreach (var role in Roles) state.OnDefaultChanged(role, control.GetDefault(role));
        return !Roles.Any(state.WasRelinquished);
    }

    private bool HasPendingRole(DefaultRouteSnapshot snapshot) => Roles.Any(role =>
        PreviousFor(snapshot, role) is not null && SameEndpoint(control.GetDefault(role), snapshot.VirtualEndpointId));

    private void Release(RouteState state)
    {
        lock (gate)
        {
            if (--state.Leases != 0) return;
            active = null;
            RestoreAndClose(state);
        }
    }

    private void RestoreAndClose(RouteState state)
    {
        try
        {
            if (state.Pending.PreviousConsoleEndpointId is not null || state.Pending.PreviousMultimediaEndpointId is not null)
                Restore(state.Pending, state.Record, state.WasRelinquished);
        }
        finally
        {
            try { state.Watch?.Dispose(); }
            finally { state.Record?.Dispose(); }
        }
    }

    private void Restore(DefaultRouteSnapshot pending, WindowsDefaultRouteRecoveryJournal.Record? record,
        Func<Role, bool> wasRelinquished)
    {
        var failures = new List<Exception>();
        foreach (var role in Roles.Reverse())
        {
            if (PreviousFor(pending, role) is not { } original) continue;
            try
            {
                if (!wasRelinquished(role) && SameEndpoint(control.GetDefault(role), pending.VirtualEndpointId))
                {
                    if (!control.IsActiveRenderEndpoint(original))
                        throw new InvalidOperationException("投放前使用的播放设备未连接。重新连接后可以在设置中恢复。");
                    if (!wasRelinquished(role) && SameEndpoint(control.GetDefault(role), pending.VirtualEndpointId))
                    {
                        control.SetDefault(original, role);
                        if (!wasRelinquished(role) && SameEndpoint(control.GetDefault(role), pending.VirtualEndpointId))
                            throw new InvalidOperationException("Windows 未确认已恢复原播放设备。");
                    }
                }
                pending = WithPrevious(pending, role, null);
            }
            catch (Exception exception) { failures.Add(exception); }
        }
        record?.Write(pending);
        if (failures.Count != 0) throw new AggregateException("无法恢复部分 Windows 音频路由。", failures);
    }

    private static bool SameEndpoint(string? first, string? second) =>
        StringComparer.OrdinalIgnoreCase.Equals(first, second);

    private static string? PreviousFor(DefaultRouteSnapshot snapshot, Role role) => role == Role.Console
        ? snapshot.PreviousConsoleEndpointId : snapshot.PreviousMultimediaEndpointId;

    private static DefaultRouteSnapshot WithPrevious(DefaultRouteSnapshot snapshot, Role role, string? endpointId) =>
        role == Role.Console ? snapshot with { PreviousConsoleEndpointId = endpointId }
            : snapshot with { PreviousMultimediaEndpointId = endpointId };

    private sealed class RouteState(string virtualEndpointId, WindowsDefaultRouteRecoveryJournal.Record? record)
    {
        private int relinquished;
        internal string VirtualEndpointId { get; } = virtualEndpointId;
        internal DefaultRouteSnapshot Pending { get; set; } = new(Guid.NewGuid(), virtualEndpointId, null, null);
        internal WindowsDefaultRouteRecoveryJournal.Record? Record { get; } = record;
        internal int Leases { get; set; } = 1;
        internal IDisposable? Watch { get; set; }
        internal string? PreviousMultimediaEndpointId { get; set; }

        internal void OnDefaultChanged(Role role, string? endpointId)
        {
            // The Core Audio notification callback must not block or call back into Core Audio.
            if (!SameEndpoint(endpointId, VirtualEndpointId)) Interlocked.Or(ref relinquished, 1 << (int)role);
        }

        internal bool WasRelinquished(Role role) => (Volatile.Read(ref relinquished) & (1 << (int)role)) != 0;
    }
}
