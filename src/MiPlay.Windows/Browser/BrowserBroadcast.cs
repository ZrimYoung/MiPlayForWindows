using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Concentus;
using Concentus.Enums;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MiPlay.Desktop.Services;

namespace MiPlay.Windows.Browser;

internal sealed class BrowserBroadcast : IAsyncDisposable
{
    internal const int SampleRate = 48_000;
    private const int SamplesPerFrame = SampleRate / 50;
    private readonly IDesktopAudioPlatform platform;
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private BroadcastSession? session;
    private string? failure;
    private bool disposed;

    public BrowserBroadcast(IDesktopAudioPlatform platform)
    {
        this.platform = platform;
        platform.Suspending += OnSuspending;
    }

    public Uri? JoinUrl => Volatile.Read(ref session)?.JoinUrl;
    public string? Failure => Volatile.Read(ref failure);
    public BrowserBroadcastStats Stats => Volatile.Read(ref session)?.Stats ?? new(0, 0, 0);

    public async Task StartAsync(BrowserNetwork network, CancellationToken token = default)
    {
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (session is not null) return;
            Volatile.Write(ref failure, null);
            var device = platform.GetDefaultOutputDevice();
            var capture = platform.CreateCapture(new CaptureSelection.SystemMix(device.Id, device.DisplayName));
            var next = new BroadcastSession(network, capture, CaptureFailed);
            try
            {
                await next.StartAsync(token).ConfigureAwait(false);
                Volatile.Write(ref session, next);
                if (next.Error is not null) _ = Task.Run(() => StopFailedSessionAsync(next));
            }
            catch
            {
                await next.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { lifecycle.Release(); }
    }

    public async Task StopAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StopCurrentAsync().ConfigureAwait(false); }
        finally { lifecycle.Release(); }
    }

    private void OnSuspending(object? sender, EventArgs e) => _ = Task.Run(async () =>
    {
        try { await StopAsync().ConfigureAwait(false); }
        catch (Exception error) { Volatile.Write(ref failure, error.Message); }
    });

    private void CaptureFailed(BroadcastSession failed) => _ = Task.Run(() => StopFailedSessionAsync(failed));

    private async Task StopFailedSessionAsync(BroadcastSession failed)
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(session, failed)) return;
            Volatile.Write(ref failure, failed.Error?.Message);
            await StopCurrentAsync().ConfigureAwait(false);
        }
        catch (Exception ex) { Volatile.Write(ref failure, ex.Message); }
        finally { lifecycle.Release(); }
    }

    private async Task StopCurrentAsync()
    {
        var stopping = Interlocked.Exchange(ref session, null);
        if (stopping is not null) await stopping.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            platform.Suspending -= OnSuspending;
            await StopCurrentAsync().ConfigureAwait(false);
        }
        finally { lifecycle.Release(); }
    }

    private sealed class BroadcastSession(BrowserNetwork network, IAudioCaptureSource capture,
        Action<BroadcastSession> captureFailed) : IAsyncDisposable
    {
        private const int MaximumListeners = 8;
        private const int MaximumOfferBytes = 16_384;
        private static readonly byte[] Html = ReadAsset("index.html");
        private static readonly byte[] JavaScript = ReadAsset("receiver.js");
        private static readonly byte[] Css = ReadAsset("receiver.css");
        private readonly string secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        private readonly CancellationTokenSource lifetime = new();
        private readonly PcmFrameBuffer buffer = new(AudioChannelRoute.Stereo, new(SampleRate, SamplesPerFrame), 120);
        private readonly ConcurrentDictionary<Guid, BrowserPeer> peers = new();
        private readonly SemaphoreSlim listenerSlots = new(MaximumListeners, MaximumListeners);
        private WebApplication? app;
        private Task? pump, reaper;
        private Exception? error;

        public Uri? JoinUrl { get; private set; }
        public Exception? Error => Volatile.Read(ref error);
        public BrowserBroadcastStats Stats => new(peers.Values.Count(peer => peer.IsConnected),
            buffer.BufferedMilliseconds, peers.Values.Sum(peer => (long)peer.Dropped));

        public async Task StartAsync(CancellationToken token)
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Listen(network.Address, 0);
                options.AddServerHeader = false;
                options.Limits.MaxRequestBodySize = MaximumOfferBytes;
                options.Limits.MaxConcurrentConnections = 32;
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            });
            app = builder.Build();
            app.Use((context, next) => LocalRequestAsync(context, next));
            app.MapGet("/", () => Results.Bytes(Html, "text/html; charset=utf-8"));
            app.MapGet("/receiver.js", () => Results.Bytes(JavaScript, "text/javascript; charset=utf-8"));
            app.MapGet("/receiver.css", () => Results.Bytes(Css, "text/css; charset=utf-8"));
            app.MapPost("/session", (Delegate)CreatePeerAsync);
            app.MapDelete("/session/{id:guid}", RemovePeerAsync);
            await app.StartAsync(token).ConfigureAwait(false);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            JoinUrl = new UriBuilder(address) { Fragment = secret }.Uri;
            capture.CaptureFailed += OnCaptureFailed;
            await capture.StartAsync(buffer, lifetime.Token).ConfigureAwait(false);
            pump = PumpAsync();
            reaper = ReapAsync();
        }

        private async Task LocalRequestAsync(HttpContext context, Func<Task> next)
        {
            // Checking Host also keeps external origin names from reaching a rebinding listener.
            if (JoinUrl is not { } url || !network.Contains(context.Connection.RemoteIpAddress) ||
                context.Request.Host.Host != url.Host || context.Request.Host.Port != url.Port)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
            await next().ConfigureAwait(false);
        }

        private bool IsAuthorized(HttpRequest request)
        {
            var value = request.Headers.Authorization.ToString();
            return value.Length == secret.Length + 7 && value.StartsWith("Bearer ", StringComparison.Ordinal) &&
                CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(value.AsSpan(7).ToString()), Encoding.ASCII.GetBytes(secret));
        }

        private async Task<IResult> CreatePeerAsync(HttpContext context)
        {
            if (!IsAuthorized(context.Request)) return Results.Unauthorized();
            if (!IPAddress.IsLoopback(network.Address) && network.Address.Equals(context.Connection.RemoteIpAddress))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!listenerSlots.Wait(0)) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            BrowserPeer? pending = null;
            var registered = false;
            try
            {
                using var token = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.Token);
                token.CancelAfter(TimeSpan.FromSeconds(8));
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                var sdp = await reader.ReadToEndAsync(token.Token).ConfigureAwait(false);
                var origin = context.Connection.RemoteIpAddress!;
                var offer = BrowserAudioOffer.Parse(sdp, origin);
                pending = new BrowserPeer(network, offer, origin);
                var answer = await pending.GetAnswerAsync(token.Token).ConfigureAwait(false);
                var id = Guid.NewGuid();
                registered = peers.TryAdd(id, pending);
                if (!registered) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                return Results.Json(new { id, sdp = answer });
            }
            catch (FormatException) { return Results.BadRequest(); }
            catch (OperationCanceledException) { return Results.StatusCode(StatusCodes.Status408RequestTimeout); }
            catch (TimeoutException) { return Results.StatusCode(StatusCodes.Status408RequestTimeout); }
            catch (BadHttpRequestException) { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
            catch (Exception) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
            finally
            {
                if (!registered)
                {
                    try { if (pending is not null) await pending.DisposeAsync().ConfigureAwait(false); }
                    finally { listenerSlots.Release(); }
                }
            }
        }

        private async Task<IResult> RemovePeerAsync(HttpContext context, Guid id)
        {
            if (!IsAuthorized(context.Request)) return Results.Unauthorized();
            if (peers.TryGetValue(id, out var peer) && peer.Origin.Equals(context.Connection.RemoteIpAddress))
                await ReleasePeerAsync(new(id, peer)).ConfigureAwait(false);
            return Results.NoContent();
        }

        private async Task ReapAsync()
        {
            try
            {
                using var check = new PeriodicTimer(TimeSpan.FromSeconds(2));
                while (await check.WaitForNextTickAsync(lifetime.Token).ConfigureAwait(false))
                    foreach (var peer in peers)
                        if (peer.Value.IsExpired) await ReleasePeerAsync(peer).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }

        private async Task ReleasePeerAsync(KeyValuePair<Guid, BrowserPeer> peer)
        {
            if (!peers.TryRemove(peer)) return;
            try { await peer.Value.DisposeAsync().ConfigureAwait(false); }
            finally { listenerSlots.Release(); }
        }

        private async Task PumpAsync()
        {
            try
            {
                using var encoder = OpusCodecFactory.CreateEncoder(SampleRate, 2, OpusApplication.OPUS_APPLICATION_AUDIO);
                encoder.Bitrate = 192_000;
                encoder.SignalType = OpusSignal.OPUS_SIGNAL_MUSIC;
                encoder.UseVBR = true;
                encoder.UseConstrainedVBR = true;
                encoder.UseInbandFEC = true;
                encoder.PacketLossPercent = 5;
                var encoded = new byte[1200];
                await buffer.PrepareForPlaybackAsync(targetMilliseconds: 20, maximumWaitMilliseconds: 60,
                    cancellationToken: lifetime.Token).ConfigureAwait(false);
                uint timestamp = 0;
                while (!lifetime.IsCancellationRequested)
                {
                    var pcm = await buffer.ReadFrameOrSilenceAsync(lifetime.Token).ConfigureAwait(false);
                    timestamp += SamplesPerFrame;
                    if (peers.IsEmpty) continue;
                    var count = encoder.Encode(MemoryMarshal.Cast<byte, short>(pcm), SamplesPerFrame, encoded, encoded.Length);
                    var packet = new AudioPacket(encoded.AsSpan(0, count).ToArray(), timestamp);
                    foreach (var peer in peers.Values) peer.Enqueue(packet);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception ex) { OnCaptureFailed(this, ex); }
        }

        private void OnCaptureFailed(object? sender, Exception ex)
        {
            if (Interlocked.CompareExchange(ref error, ex, null) is null) captureFailed(this);
        }

        public async ValueTask DisposeAsync()
        {
            capture.CaptureFailed -= OnCaptureFailed;
            lifetime.Cancel();
            try
            {
                if (app is not null)
                {
                    try
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        await app.StopAsync(timeout.Token).ConfigureAwait(false);
                    }
                    finally { await app.DisposeAsync().ConfigureAwait(false); }
                }
            }
            finally
            {
                try
                {
                    await Task.WhenAll(pump ?? Task.CompletedTask, reaper ?? Task.CompletedTask).ConfigureAwait(false);
                    foreach (var peer in peers) await ReleasePeerAsync(peer).ConfigureAwait(false);
                }
                finally
                {
                    try { await capture.DisposeAsync().ConfigureAwait(false); }
                    finally
                    {
                        await buffer.DisposeAsync().ConfigureAwait(false);
                        lifetime.Dispose();
                    }
                }
            }
        }

        private static byte[] ReadAsset(string name)
        {
            using var stream = typeof(BrowserBroadcast).Assembly.GetManifestResourceStream($"MiPlay.Windows.Browser.Receiver.{name}")!;
            using var destination = new MemoryStream();
            stream.CopyTo(destination);
            return destination.ToArray();
        }
    }
}

internal sealed record BrowserBroadcastStats(int ListenerCount, int BufferedMilliseconds, long DroppedPackets);
