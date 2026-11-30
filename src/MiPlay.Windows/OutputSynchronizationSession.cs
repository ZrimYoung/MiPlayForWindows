using System.Runtime.CompilerServices;
using MiPlay.Core.Audio;
using MiPlay.Desktop;
using MiPlay.Desktop.Services;
using MiPlay.Platform.Windows;

namespace MiPlay.Windows;

internal sealed record SynchronizationOutput(string Id, string Name, string[] SpeakerIds, string? LocalEndpoint = null, bool Available = true)
{
    public string[] Keys => LocalEndpoint is { } endpoint ? [OutputSynchronization.LocalKey(endpoint)]
        : SpeakerIds.Select(OutputSynchronization.SpeakerKey).ToArray();
}

/// <summary>One PCM clock for two independently gated outputs. No capture or theater mix.</summary>
internal sealed class OutputSynchronizationSignal
{
    private int mask;
    internal void Select(int value) => Volatile.Write(ref mask, value);
    internal TheaterAudioBlock Block(long first)
    {
        const int rate = TheaterAudioBlock.SampleRate;
        const int frames = rate / 50;
        var selected = Volatile.Read(ref mask);
        var data = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            var cursor = (first + i) % (rate * 3);
            if (cursor >= rate / 30) continue;
            var envelope = Math.Min(1, Math.Min(cursor, rate / 30 - cursor) / 96f);
            var value = .045f * envelope * (float)Math.Sin(cursor * Math.Tau * 900 / rate);
            if ((selected & 1) != 0) data[i * 2] = value;
            if ((selected & 2) != 0) data[i * 2 + 1] = value;
        }
        return new(first, [TheaterChannel.FrontLeft, TheaterChannel.FrontRight], data);
    }
    internal async IAsyncEnumerable<TheaterAudioBlock> ReadAsync([EnumeratorCancellation] CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (long first = 0; await timer.WaitForNextTickAsync(token).ConfigureAwait(false); first += TheaterAudioBlock.SampleRate / 50)
            yield return Block(first);
    }
}

internal sealed class OutputSynchronizationSession(DesktopController controller) : IAsyncDisposable
{
    private readonly TheaterCastGroup transport = controller.CreateTheaterCastGroup();
    private readonly OutputSynchronizationSignal signal = new();
    private readonly List<(SynchronizationOutput Target, WindowsTheaterLocalOutput Output)> locals = [];
    private SynchronizationOutput[] targets = [];
    private CancellationTokenSource? lifetime;
    private IDisposable? lease;
    private Task? localDrain;
    internal bool Running => lifetime is not null;
    internal CancellationToken Token => lifetime?.Token ?? CancellationToken.None;
    internal void Cancel() => lifetime?.Cancel();

    internal void Select(int mask) => signal.Select(mask);

    internal async Task StartAsync(SynchronizationOutput reference, SynchronizationOutput target, OutputSynchronization profile)
    {
        if (Running) throw new InvalidOperationException("请先停止当前对比。");
        if (!reference.Available || !target.Available || reference.Id == target.Id || reference.Keys.Intersect(target.Keys).Any())
            throw new InvalidOperationException("请选择两组不同且完整在线的音响。");
        profile.Validate();
        lease = controller.BeginTheaterPlayback(suppressMedia: true);
        lifetime = new();
        signal.Select(0);
        targets = [reference, target];
        try
        {
            var assignments = new List<TheaterSpeakerAssignment>();
            for (var i = 0; i < targets.Length; i++)
            {
                var output = targets[i];
                var channel = i == 0 ? TheaterChannel.FrontLeft : TheaterChannel.FrontRight;
                var mix = new TheaterStereoMix([channel], [channel]);
                if (output.LocalEndpoint is { } endpoint)
                    locals.Add((output, new(endpoint, mix, profile.Resolve(output.Keys[0], profile.BufferMilliseconds), 50)));
                else
                    foreach (var id in output.SpeakerIds)
                        assignments.Add(new(id, TheaterSpeakerRole.FrontLeft,
                            profile.Resolve(OutputSynchronization.SpeakerKey(id), profile.BufferMilliseconds), null, mix));
            }
            var source = FeedAsync(lifetime.Token);
            if (assignments.Count == 0) localDrain = DrainAsync(source, lifetime.Token);
            else
            {
                await transport.StartAsync(source, assignments, controller.GetOnlineTheaterSpeakers(), controller.Snapshot.AudioBitRate, lifetime.Token);
                EnsureHealthy();
            }
        }
        catch { await StopAsync(); throw; }
    }

    internal void EnsureHealthy()
    {
        var missing = transport.Members.Where(member => member.Status.State != DesktopCastState.Casting).ToArray();
        if (missing.Length > 0)
            throw new InvalidOperationException("对比音响尚未全部就绪：" + string.Join("；", missing.Select(m => $"{m.Name}：{m.Status.Message}")));
        if (localDrain?.IsFaulted == true) localDrain.GetAwaiter().GetResult();
    }

    internal async Task ApplyAsync(OutputSynchronization profile)
    {
        profile.Validate();
        EnsureHealthy();
        foreach (var (target, output) in locals) output.SetDelay(profile.Resolve(target.Keys[0], profile.BufferMilliseconds));
        foreach (var target in targets.Where(t => t.LocalEndpoint is null))
            foreach (var id in target.SpeakerIds)
                await transport.SetDelayAsync(id, profile.Resolve(OutputSynchronization.SpeakerKey(id), profile.BufferMilliseconds), lifetime!.Token);
    }

    private async IAsyncEnumerable<TheaterAudioBlock> FeedAsync([EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var block in signal.ReadAsync(token).ConfigureAwait(false))
        {
            foreach (var (_, output) in locals) output.Push(block);
            yield return block;
        }
    }
    private static async Task DrainAsync(IAsyncEnumerable<TheaterAudioBlock> source, CancellationToken token)
    {
        try { await foreach (var _ in source.WithCancellation(token).ConfigureAwait(false)) { } }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal async Task StopAsync()
    {
        signal.Select(0);
        lifetime?.Cancel();
        try
        {
            await transport.StopAsync();
            if (localDrain is not null) await localDrain;
        }
        finally
        {
            foreach (var (_, output) in locals) output.Dispose();
            locals.Clear();
            localDrain = null;
            lifetime?.Dispose(); lifetime = null;
            lease?.Dispose(); lease = null;
        }
    }
    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(); }
        finally { await transport.DisposeAsync(); }
    }
}
