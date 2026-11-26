using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using MiPlay.Core.Audio;

namespace MiPlay.Desktop.Services;

/// <summary>Runs a fixed speaker layout on one processed audio timeline.</summary>
public sealed class TheaterCastGroup(IDesktopAudioPlatform platform, ISpeakerDiscovery discovery,
    Func<ICastSession>? sessionFactory = null, Func<string>? encoderPath = null,
    IAacEncoderFactory? encoderFactory = null) : IAsyncDisposable
{
    private readonly Lock gate = new();
    private Run? current;
    private bool disposed;

    public event EventHandler? MembersChanged;

    public IReadOnlyList<TheaterMemberStatus> Members
    {
        get
        {
            lock (gate)
                return current?.Members.Select(member => new TheaterMemberStatus(
                    member.Assignment, member.Speaker.Name, member.Service.Status)).ToArray() ?? [];
        }
    }

    public Task StartAsync(IAsyncEnumerable<TheaterAudioBlock> audio,
        IReadOnlyList<TheaterSpeakerAssignment> assignments, IReadOnlyList<Speaker> onlineSpeakers,
        int audioBitRate = MiPlayProtocolConstants.AacBitRate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(assignments);
        ArgumentNullException.ThrowIfNull(onlineSpeakers);
        MiPlayAudioQuality.Validate(audioBitRate);
        cancellationToken.ThrowIfCancellationRequested();
        var layout = assignments.Select(FreezeMix).ToArray();
        if (layout.Length is < 1 or > AudioChannelRoutes.MaximumSharedRoutes ||
            layout.Any(target => string.IsNullOrWhiteSpace(target.SpeakerId) ||
            !Enum.IsDefined(target.Role) || target.DelayMilliseconds is < 0 or > 2000 || target.Volume is < 0 or > 100))
            throw new ArgumentException("影院布局包含无效的音箱角色、延迟或音量。", nameof(assignments));
        if (layout.Select(target => target.SpeakerId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != layout.Length)
            throw new ArgumentException("每台音箱只能分配一次。", nameof(assignments));
        if (layout.Where(target => target.Mix is null).GroupBy(target => target.Role).Any(group => group.Count() > 1))
            throw new ArgumentException("每个固定声道角色只能分配一次。", nameof(assignments));

        var speakers = onlineSpeakers.ToLookup(speaker => speaker.Id, StringComparer.OrdinalIgnoreCase);
        var missing = layout.Where(target => !speakers.Contains(target.SpeakerId)).ToArray();
        if (missing.Length > 0)
            throw new InvalidOperationException($"等待影院音箱上线：{string.Join(", ", missing.Select(target => target.Role))}。");
        var receivers = layout.Select(assignment => speakers[assignment.SpeakerId].First()).ToArray();
        if (receivers.Select(speaker => speaker.Renderer.Address).Distinct().Count() != receivers.Length)
            throw new InvalidOperationException("影院角色需要分别连接到独立的音箱地址。");

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (current is not null) throw new InvalidOperationException("请先停止当前影院播放。");
            var path = (encoderPath ?? MiPlayFfmpegLocator.RequireExecutable)();
            var members = layout.Select((assignment, index) => new Member(assignment, receivers[index],
                assignment.Mix is null ? assignment.Role.ToAudioRoute() : AudioChannelRoutes.TheaterMixRoute(index),
                new CastService(platform, discovery, sessionFactory, () => path))).ToArray();
            foreach (var member in members) member.Service.StatusChanged += OnMemberStatusChanged;
            var run = new Run(members, audioBitRate, cancellationToken);
            current = run;
            run.Startup = Task.Run(() => StartRunAsync(run, audio, path));
            return run.Startup;
        }
    }

    private static TheaterSpeakerAssignment FreezeMix(TheaterSpeakerAssignment assignment)
    {
        if (assignment.Mix is not { } mix) return assignment;
        if (mix.Left is null || mix.Right is null || mix.Left.Concat(mix.Right).Any(channel => !Enum.IsDefined(channel)))
            throw new ArgumentException("影院立体声混音包含无效声道。", nameof(assignment));
        return assignment with { Mix = new(Array.AsReadOnly(mix.Left.ToArray()), Array.AsReadOnly(mix.Right.ToArray())) };
    }

    public Task StopAsync()
    {
        lock (gate)
        {
            if (current is not { } run) return Task.CompletedTask;
            return run.Stop ??= Task.Run(() => StopRunAsync(run));
        }
    }

    public async Task RetryMemberAsync(string speakerId, CancellationToken cancellationToken = default)
    {
        var (run, member) = FindMember(speakerId);
        if (!run.Startup.IsCompletedSuccessfully || run.Stop is not null || run.Shared?.IsAvailable != true)
            throw new InvalidOperationException("请重新开启影院播放后再连接音箱。");
        using var retry = CancellationTokenSource.CreateLinkedTokenSource(run.Token, cancellationToken);
        await member.RetryGate.WaitAsync(retry.Token).ConfigureAwait(false);
        try
        {
            if (member.Service.Status.State is not (DesktopCastState.Error or DesktopCastState.Idle)) return;
            var online = await discovery.SearchAsync(retry.Token).ConfigureAwait(false);
            var speaker = online.FirstOrDefault(speaker => string.Equals(speaker.Id, speakerId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"音箱「{member.Speaker.Name}」尚未上线。");
            retry.Token.ThrowIfCancellationRequested();
            lock (gate) member.Speaker = speaker;
            await StartMemberAsync(run, member).WaitAsync(retry.Token).ConfigureAwait(false);
        }
        finally { member.RetryGate.Release(); }
    }

    public Task SetDelayAsync(string speakerId, int delayMilliseconds, CancellationToken cancellationToken = default)
    {
        if (delayMilliseconds is < 0 or > 2000) throw new ArgumentOutOfRangeException(nameof(delayMilliseconds));
        var (_, member) = FindMember(speakerId);
        lock (gate) member.Assignment = member.Assignment with { DelayMilliseconds = delayMilliseconds };
        PublishMembers();
        return member.Service.SetDelayAsync(delayMilliseconds, cancellationToken);
    }

    public Task SetVolumeAsync(string speakerId, int volume, CancellationToken cancellationToken = default)
    {
        if (volume is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(volume));
        var (_, member) = FindMember(speakerId);
        lock (gate) member.Assignment = member.Assignment with { Volume = volume };
        PublishMembers();
        return member.Service.SetVolumeAsync(volume, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate) disposed = true;
        await StopAsync().ConfigureAwait(false);
    }

    private async Task StartRunAsync(Run run, IAsyncEnumerable<TheaterAudioBlock> audio, string path)
    {
        try
        {
            PublishMembers();
            var mixes = run.Members.Where(member => member.Assignment.Mix is not null)
                .ToDictionary(member => member.Route, member => member.Assignment.Mix!);
            run.Shared = await MiPlaySharedAudioSession.StartTheaterAsync(audio,
                run.Members.Select(member => member.Route).ToArray(), path,
                run.Token, encoderFactory, run.AudioBitRate, mixes).ConfigureAwait(false);
            await Task.WhenAll(run.Members.Select(StartInitialMemberAsync)).ConfigureAwait(false);
        }
        catch
        {
            run.Lifetime.Cancel();
            await CleanupRunAsync(run).ConfigureAwait(false);
            throw;
        }

        async Task StartInitialMemberAsync(Member member)
        {
            try { await StartMemberAsync(run, member).ConfigureAwait(false); }
            catch { run.Lifetime.Cancel(); throw; }
        }
    }

    private async Task StartMemberAsync(Run run, Member member)
    {
        TheaterSpeakerAssignment assignment;
        Speaker speaker;
        lock (gate) { assignment = member.Assignment; speaker = member.Speaker; }
        if (assignment.Volume is { } volume)
            await member.Service.SetVolumeAsync(volume, run.Token).ConfigureAwait(false);
        await member.Service.StartTheaterAsync(speaker, run.Token,
            assignment.DelayMilliseconds, run.AudioBitRate, run.Shared!, member.Route).ConfigureAwait(false);
    }

    private async Task StopRunAsync(Run run)
    {
        try { run.Lifetime.Cancel(); }
        catch (ObjectDisposedException) { /* Failed startup already cleaned up. */ }
        try { await run.Startup.ConfigureAwait(false); }
        catch { return; /* Startup did its own cleanup. */ }
        await CleanupRunAsync(run).ConfigureAwait(false);
    }

    private async Task CleanupRunAsync(Run run)
    {
        try
        {
            await Task.WhenAll(run.Members.Select(async member =>
            {
                member.Service.StatusChanged -= OnMemberStatusChanged;
                await member.Service.DisposeAsync().ConfigureAwait(false);
            })).ConfigureAwait(false);
        }
        finally
        {
            try { if (run.Shared is not null) await run.Shared.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                run.Lifetime.Dispose();
                lock (gate) { if (ReferenceEquals(current, run)) current = null; }
                PublishMembers();
            }
        }
    }

    private (Run Run, Member Member) FindMember(string speakerId)
    {
        lock (gate)
        {
            var run = current ?? throw new InvalidOperationException("影院模式未运行。");
            var member = run.Members.FirstOrDefault(member =>
                string.Equals(member.Assignment.SpeakerId, speakerId, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException("这台音箱未分配影院角色。", nameof(speakerId));
            return (run, member);
        }
    }

    private void OnMemberStatusChanged(object? sender, CastStatus status) => PublishMembers();
    private void PublishMembers() => MembersChanged?.Invoke(this, EventArgs.Empty);

    private sealed class Member(TheaterSpeakerAssignment assignment, Speaker speaker, AudioChannelRoute route, CastService service)
    {
        internal TheaterSpeakerAssignment Assignment = assignment;
        internal Speaker Speaker = speaker;
        internal AudioChannelRoute Route { get; } = route;
        internal CastService Service { get; } = service;
        internal SemaphoreSlim RetryGate { get; } = new(1, 1);
    }

    private sealed class Run
    {
        internal Run(Member[] members, int audioBitRate, CancellationToken cancellationToken)
        {
            Members = members;
            AudioBitRate = audioBitRate;
            Lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Token = Lifetime.Token;
        }

        internal Member[] Members { get; }
        internal int AudioBitRate { get; }
        internal CancellationTokenSource Lifetime { get; }
        internal CancellationToken Token { get; }
        internal Task Startup = Task.CompletedTask;
        internal Task? Stop;
        internal MiPlaySharedAudioSession? Shared;
    }
}
