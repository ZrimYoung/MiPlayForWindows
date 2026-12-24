using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using MiPlay.Core.Audio;
using MiPlay.Desktop;
using System.Diagnostics;
using System.Threading.Channels;

namespace MiPlay.Desktop.Services;

/// <summary>Runs a fixed speaker layout on one processed audio timeline.</summary>
public sealed class TheaterCastGroup(IDesktopAudioPlatform platform, ISpeakerDiscovery discovery,
    Func<ICastSession>? sessionFactory = null, Func<string>? encoderPath = null,
    IAacEncoderFactory? encoderFactory = null, DesktopStore? diagnosticsStore = null) : IAsyncDisposable
{
    private readonly Lock gate = new();
    private readonly SemaphoreSlim membershipGate = new(1, 1);
    private Run? current;
    private bool disposed;
    private readonly TheaterStreamingDiagnosticWriter? streamingDiagnostics = diagnosticsStore is null
        ? null : new((category, message, status) => diagnosticsStore!.Log(category, message, status));

    public event EventHandler? MembersChanged;

    public void ReportLocalPlaybackTiming(string message) =>
        streamingDiagnostics?.Enqueue("theater-local-clock", message, null);

    public void ReportCaptureTiming(string message) =>
        streamingDiagnostics?.Enqueue("theater-capture-timing", message, null);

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
        int audioBitRate = MiPlayProtocolConstants.AacBitRate, CancellationToken cancellationToken = default,
        IReadOnlyList<TheaterStereoMix>? preparedMixes = null,
        MiPlayTheaterPlaybackReference? playbackReference = null)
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
            var mixes = new Dictionary<AudioChannelRoute, TheaterStereoMix>();
            foreach (var mix in layout.Select(a => a.Mix).Concat(preparedMixes ?? []).OfType<TheaterStereoMix>())
            {
                var frozen = FreezeMix(new("prepared", TheaterSpeakerRole.FrontLeft, Mix: mix)).Mix!;
                if (!mixes.Values.Any(existing => existing.Matches(frozen)))
                    mixes.Add(AudioChannelRoutes.TheaterMixRoute(mixes.Count), frozen);
            }
            var members = layout.Select((assignment, index) => new Member(assignment, receivers[index],
                assignment.Mix is null ? assignment.Role.ToAudioRoute() : mixes.First(pair => pair.Value.Matches(assignment.Mix)).Key,
                new CastService(platform, discovery, sessionFactory, () => path))).ToArray();
            foreach (var member in members) member.Service.StatusChanged += OnMemberStatusChanged;
            var run = new Run(members, mixes, path, audioBitRate, cancellationToken);
            current = run;
            run.Startup = Task.Run(() => StartRunAsync(run, audio, path, playbackReference));
            return run.Startup;
        }
    }

    /// <summary>Joins an existing encoded route without restarting the other receivers.</summary>
    public async Task AddMemberAsync(TheaterSpeakerAssignment assignment, Speaker speaker,
        CancellationToken cancellationToken = default)
    {
        assignment = FreezeMix(assignment);
        if (!string.Equals(assignment.SpeakerId, speaker.Id, StringComparison.OrdinalIgnoreCase) ||
            assignment.DelayMilliseconds is < 0 or > 2000 || assignment.Volume is < 0 or > 100)
            throw new ArgumentException("无效的播放设备设置。", nameof(assignment));
        await membershipGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Run run;
            Member member;
            lock (gate)
            {
                run = current ?? throw new InvalidOperationException("请先开始投放。");
                if (!run.Startup.IsCompletedSuccessfully || run.Stop is not null || run.Shared?.IsAvailable != true)
                    throw new InvalidOperationException("请等待当前投放准备完成。");
                if (run.Members.Any(m => string.Equals(m.Assignment.SpeakerId, speaker.Id, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("音响已经在当前投放中。");
                if (run.Members.Length >= AudioChannelRoutes.MaximumSharedRoutes ||
                    run.Members.Any(m => m.Speaker.Renderer.Address.Equals(speaker.Renderer.Address)))
                    throw new InvalidOperationException("音响地址重复或超出输出数量限制。");
                AudioChannelRoute route;
                if (assignment.Mix is { } mix)
                {
                    var pair = run.Mixes.FirstOrDefault(pair => pair.Value.Matches(mix));
                    if (pair.Value is null) throw new InvalidOperationException("声道配置已变化，请应用设置后重新投放。");
                    route = pair.Key;
                }
                else route = assignment.Role.ToAudioRoute();
                if (!run.Shared.HasTheaterRoute(route))
                    throw new InvalidOperationException("声道配置已变化，请应用设置后重新投放。");
                member = new(assignment, speaker, route, new(platform, discovery, sessionFactory, () => run.Path));
                member.Service.StatusChanged += OnMemberStatusChanged;
                run.Members = [.. run.Members, member];
            }
            PublishMembers();
            var joining = member.JoiningLifetime = CancellationTokenSource.CreateLinkedTokenSource(run.Token, cancellationToken);
            try { await StartMemberAsync(run, member, joining.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (joining.IsCancellationRequested)
            {
                lock (gate) run.Members = run.Members.Where(m => !ReferenceEquals(m, member)).ToArray();
                member.Service.StatusChanged -= OnMemberStatusChanged;
                await member.Service.DisposeAsync().ConfigureAwait(false);
                joining.Dispose();
                PublishMembers();
                throw;
            }
        }
        finally { membershipGate.Release(); }
    }

    public async Task RemoveMemberAsync(string speakerId, CancellationToken cancellationToken = default)
    {
        await membershipGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Member? member;
            lock (gate)
            {
                if (current is not { } run) return;
                member = run.Members.FirstOrDefault(m => string.Equals(m.Assignment.SpeakerId, speakerId, StringComparison.OrdinalIgnoreCase));
                if (member is null) return;
                run.Members = run.Members.Where(m => !ReferenceEquals(m, member)).ToArray();
                member.Service.StatusChanged -= OnMemberStatusChanged;
            }
            await member.Service.DisposeAsync().ConfigureAwait(false);
            member.JoiningLifetime?.Dispose();
            PublishMembers();
        }
        finally { membershipGate.Release(); }
    }

    private static TheaterSpeakerAssignment FreezeMix(TheaterSpeakerAssignment assignment)
    {
        if (assignment.Mix is not { } mix) return assignment;
        return assignment with { Mix = mix.Snapshot() };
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
        await membershipGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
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
                member.JoiningLifetime?.Dispose();
                var joining = member.JoiningLifetime = CancellationTokenSource.CreateLinkedTokenSource(run.Token, cancellationToken);
                await StartMemberAsync(run, member, joining.Token).ConfigureAwait(false);
            }
            finally { member.RetryGate.Release(); }
        }
        finally { membershipGate.Release(); }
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
        try { await StopAsync().ConfigureAwait(false); }
        finally
        {
            if (streamingDiagnostics is not null)
                await streamingDiagnostics.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task StartRunAsync(Run run, IAsyncEnumerable<TheaterAudioBlock> audio, string path,
        MiPlayTheaterPlaybackReference? playbackReference)
    {
        try
        {
            PublishMembers();
            var mixes = run.Mixes;
            var routes = run.Members.Select(member => member.Route).Concat(mixes.Keys).Distinct().ToArray();
            for (var index = 0; index < run.Members.Length; index++)
            {
                var member = run.Members[index];
                var shared = await MiPlaySharedAudioSession.StartTheaterAsync(audio, routes, path,
                    run.Token, encoderFactory, run.AudioBitRate, mixes, playbackReference).ConfigureAwait(false);
                run.Shared = shared;
                try { await StartMemberAsync(run, member).ConfigureAwait(false); }
                catch (InvalidOperationException) when (!run.Token.IsCancellationRequested &&
                    index + 1 < run.Members.Length && member.Service.Status.Failure is not (DesktopFailure.Capture or DesktopFailure.Encoder))
                {
                    run.Shared = null;
                    await shared.DisposeAsync().ConfigureAwait(false);
                    continue;
                }

                await Task.WhenAll(run.Members.Skip(index + 1).Select(JoinInitialMemberAsync)).ConfigureAwait(false);
                return;
            }
        }
        catch
        {
            run.Lifetime.Cancel();
            await CleanupRunAsync(run).ConfigureAwait(false);
            throw;
        }

        async Task JoinInitialMemberAsync(Member member)
        {
            try { await StartMemberAsync(run, member).ConfigureAwait(false); }
            catch (InvalidOperationException) when (!run.Token.IsCancellationRequested && member.Service.Status.State == DesktopCastState.Error)
            {
                // Keep the running receivers on the shared clock. This member can be retried.
            }
        }
    }

    private async Task StartMemberAsync(Run run, Member member, CancellationToken? cancellationToken = null)
    {
        var token = cancellationToken ?? run.Token;
        TheaterSpeakerAssignment assignment;
        Speaker speaker;
        lock (gate) { assignment = member.Assignment; speaker = member.Speaker; }
        try
        {
            if (assignment.Volume is { } volume)
                await member.Service.SetVolumeAsync(volume, token).ConfigureAwait(false);
            await member.Service.StartTheaterAsync(speaker, token,
                assignment.DelayMilliseconds, run.AudioBitRate, run.Shared!, member.Route).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var message = $"「{speaker.Name}」启动投放失败。{exception.Message}";
            diagnosticsStore?.Log("theater-start", message, member.Service.Status);
            throw new InvalidOperationException(message, exception);
        }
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
        await membershipGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(run.Members.Select(async member =>
            {
                member.Service.StatusChanged -= OnMemberStatusChanged;
                try { await member.Service.DisposeAsync().ConfigureAwait(false); }
                finally { member.JoiningLifetime?.Dispose(); }
            })).ConfigureAwait(false);
        }
        finally
        {
            try { if (run.Shared is not null) await run.Shared.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                run.Lifetime.Dispose();
                lock (gate) { if (ReferenceEquals(current, run)) current = null; }
                membershipGate.Release();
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

    private void OnMemberStatusChanged(object? sender, CastStatus status)
    {
        if (diagnosticsStore is not null)
        {
            Member? member;
            string? name;
            string? id;
            int delay;
            bool startupComplete;
            lock (gate)
            {
                member = current?.Members.FirstOrDefault(member => ReferenceEquals(member.Service, sender));
                name = member?.Speaker.Name;
                id = member?.Assignment.SpeakerId;
                delay = member?.Assignment.DelayMilliseconds ?? 0;
                startupComplete = current?.Startup.IsCompletedSuccessfully == true;
            }
            // Select under the membership lock, then do all logging outside it.
            // Streaming writes also run off the audio/status callback thread.
            var sampledAt = Stopwatch.GetTimestamp();
            if (member is not null && member.Diagnostics.TrySample(status, sampledAt,
                Stopwatch.Frequency, delay, out var epoch, out var sample, out var latency))
            {
                streamingDiagnostics!.Enqueue("theater-audio",
                    $"speaker={id};name={name};epoch={epoch};route={member.Route};delayMs={delay};sampleTicks={sampledAt};tickFrequency={Stopwatch.Frequency}{latency}", sample);
            }
            if (name is not null && startupComplete && status.State == DesktopCastState.Error)
                diagnosticsStore.Log("theater", $"「{name}」{status.Diagnostics?.LastError ?? status.Message}", status);
        }
        PublishMembers();
    }
    private void PublishMembers() => MembersChanged?.Invoke(this, EventArgs.Empty);

    private sealed class Member(TheaterSpeakerAssignment assignment, Speaker speaker, AudioChannelRoute route, CastService service)
    {
        internal TheaterSpeakerAssignment Assignment = assignment;
        internal Speaker Speaker = speaker;
        internal AudioChannelRoute Route { get; } = route;
        internal CastService Service { get; } = service;
        internal TheaterStreamingDiagnosticThrottle Diagnostics { get; } = new();
        internal SemaphoreSlim RetryGate { get; } = new(1, 1);
        internal CancellationTokenSource? JoiningLifetime;
    }

    private sealed class Run
    {
        internal Run(Member[] members, IReadOnlyDictionary<AudioChannelRoute, TheaterStereoMix> mixes, string path,
            int audioBitRate, CancellationToken cancellationToken)
        {
            Members = members;
            Mixes = mixes;
            Path = path;
            AudioBitRate = audioBitRate;
            Lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Token = Lifetime.Token;
        }

        internal Member[] Members { get; set; }
        internal IReadOnlyDictionary<AudioChannelRoute, TheaterStereoMix> Mixes { get; }
        internal string Path { get; }
        internal int AudioBitRate { get; }
        internal CancellationTokenSource Lifetime { get; }
        internal CancellationToken Token { get; }
        internal Task Startup = Task.CompletedTask;
        internal Task? Stop;
        internal MiPlaySharedAudioSession? Shared;
    }
}

/// <summary>One sample per receiver per second, with explicit counter/reconnect epochs.</summary>
internal sealed class TheaterStreamingDiagnosticThrottle
{
    private readonly Lock gate = new();
    private readonly ReceiverLatencyMonitor receiverLatency = new();
    private long? lastSample;
    private MiPlayCastDiagnostics? lastReading;
    private long epoch;
    private double maximumSendGap;
    private double maximumWrite;
    private double maximumSendSkew;

    internal bool TrySample(CastStatus status, long timestamp, long timestampFrequency, out long connectionEpoch) =>
        TrySample(status, timestamp, timestampFrequency, out connectionEpoch, out _);

    internal bool TrySample(CastStatus status, long timestamp, long timestampFrequency,
        out long connectionEpoch, out CastStatus sample) =>
        TrySample(status, timestamp, timestampFrequency, 0, out connectionEpoch, out sample, out _);

    internal bool TrySample(CastStatus status, long timestamp, long timestampFrequency, int delayMilliseconds,
        out long connectionEpoch, out CastStatus sample, out ReceiverLatencyObservation latency)
    {
        lock (gate)
        {
            latency = default;
            sample = status;
            connectionEpoch = epoch;
            if (status.State != DesktopCastState.Casting)
            {
                lastReading = null;
                return false;
            }
            if (status.Diagnostics is not { State: MiPlayCastState.Streaming } diagnostic)
                return false;
            // Volume changes can republish the exact same reading.
            if (ReferenceEquals(lastReading, diagnostic)) return false;
            if (lastReading is null || diagnostic.AccessUnits < lastReading.AccessUnits)
            {
                epoch++;
                maximumSendGap = maximumSendSkew = maximumWrite = 0;
            }
            lastReading = diagnostic;
            connectionEpoch = epoch;
            // The sender resets these peaks every 25 access units, faster than we log.
            maximumWrite = Math.Max(maximumWrite, diagnostic.MaximumMediaWriteMilliseconds);
            maximumSendGap = Math.Max(maximumSendGap, diagnostic.MaximumMediaSendGapMilliseconds);
            maximumSendSkew = Math.Max(maximumSendSkew, diagnostic.MaximumInterReceiverSendSkewMilliseconds);
            // Preserve the rate limit across a reconnect/counter reset too.
            if (lastSample is { } previous && timestamp - previous < timestampFrequency)
                return false;
            lastSample = timestamp;
            latency = receiverLatency.Observe(diagnostic, epoch, delayMilliseconds, timestamp, timestampFrequency);
            if (maximumWrite > diagnostic.MaximumMediaWriteMilliseconds ||
                maximumSendGap > diagnostic.MaximumMediaSendGapMilliseconds ||
                maximumSendSkew > diagnostic.MaximumInterReceiverSendSkewMilliseconds)
            {
                var peaks = diagnostic with
                {
                    MaximumMediaSendGapMilliseconds = maximumSendGap,
                    MaximumMediaWriteMilliseconds = maximumWrite,
                    MaximumInterReceiverSendSkewMilliseconds = maximumSendSkew,
                };
                sample = status with { Diagnostics = peaks };
            }
            maximumSendGap = maximumSendSkew = maximumWrite = 0;
            return true;
        }
    }
}

/// <summary>Bounded, lossy diagnostic sampling must never backpressure audio.</summary>
internal sealed class TheaterStreamingDiagnosticWriter : IAsyncDisposable
{
    internal const int Capacity = 128;
    private readonly Channel<(string Category, string Message, CastStatus? Status)> samples =
        Channel.CreateBounded<(string, string, CastStatus?)>(new BoundedChannelOptions(Capacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false,
        });
    private readonly Task writer;

    internal TheaterStreamingDiagnosticWriter(Action<string, string, CastStatus?> log)
    {
        writer = Task.Run(async () =>
        {
            await foreach (var sample in samples.Reader.ReadAllAsync().ConfigureAwait(false))
                log(sample.Category, sample.Message, sample.Status);
        });
    }

    internal void Enqueue(string category, string message, CastStatus? status) =>
        samples.Writer.TryWrite((category, message, status));

    public async ValueTask DisposeAsync()
    {
        samples.Writer.TryComplete();
        await writer.ConfigureAwait(false);
    }
}
