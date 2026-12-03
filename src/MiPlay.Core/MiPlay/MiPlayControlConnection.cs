using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace DLNACast.Core.MiPlay;

/// <summary>
/// Presents canonical command frames to the existing state machines. Legacy
/// speakers retain byte-for-byte clear framing. The verified FusionPlay profile
/// is selected only by its version and a valid first encrypted device-info reply.
/// </summary>
internal sealed class MiPlayControlConnection : IAsyncDisposable
{
    private const string FusionPlayVersion = "2.1.5071614";
    private readonly Stream stream;
    private readonly MiPlaySafetyDataSessionCipher cipher;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly Lock acknowledgementGate = new();
    private readonly HashSet<(ushort Command, ushort Sequence)> expectedAcknowledgements = [];
    private string? receiverVersion;
    private int encrypted;
    private int disposed;

    internal MiPlayControlConnection(Stream stream, IPEndPoint source, IPEndPoint receiver)
    {
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));
        // genAuthKey uses the receiver socket endpoint first, source second.
        var authKey = MiPlaySafetyKeyDerivation.DeriveType1(receiver.Address.ToString(),
            checked((ushort)receiver.Port), source.Address.ToString(), checked((ushort)source.Port));
        var key = Encoding.ASCII.GetBytes(authKey[..16]);
        cipher = new(key, key);
    }

    internal bool IsEncrypted => Volatile.Read(ref encrypted) != 0;
    internal string Profile => IsEncrypted ? "FusionPlayEncrypted" : "LegacyClear";

    internal async Task<byte[]> ReadAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        while (true)
        {
            var bytes = await ReadWireFrameAsync(token).ConfigureAwait(false);
            if (!MiPlayCommandFrameCodec.TryDecode(bytes, out var frame, out var consumed) ||
                frame is null || consumed != bytes.Length)
                throw new InvalidDataException("MiPlay 控制帧格式无效。");
            if (frame.Command == MiPlayProtocolConstants.NativeSourceVersionAcknowledgementCommand &&
                MiPlayNativeVersionCodec.TryDecodeAcknowledgement(bytes, out var versionSequence, out var version) &&
                versionSequence == 0)
                receiverVersion = version;

            var hasEnvelope = frame.Payload.AsSpan().StartsWith(new byte[] { 0, 7, 1, 0xe0 });
            if (!hasEnvelope)
            {
                if (IsEncrypted) throw new InvalidDataException("加密控制连接意外返回了明文回复。");
                return bytes;
            }
            if (!IsEncrypted && (receiverVersion != FusionPlayVersion ||
                frame.Command != MiPlayProtocolConstants.GetDeviceInfoAcknowledgementCommand || frame.Sequence != 1))
                throw new InvalidDataException("接收端使用了尚未适配的加密控制流程。");
            if (!cipher.TryDecryptVersion1(frame.Payload, out var result) || result is null)
                throw new InvalidDataException("MiPlay 加密回复的完整性或解密校验失败。");

            var payload = result.Plaintext;
            if (frame.Command == MiPlayProtocolConstants.GetDeviceInfoAcknowledgementCommand)
                payload = NormalizeDeviceInfo(payload);
            Volatile.Write(ref encrypted, 1);

            // The legacy playback ledger sends SetPlaySource without awaiting
            // an ACK. FusionPlay returns one; consume only its registered reply.
            if (frame.Command is MiPlayProtocolConstants.SetPlaySourceAcknowledgementCommand or
                MiPlayProtocolConstants.OpenDeviceAcknowledgementCommand)
            {
                lock (acknowledgementGate)
                    if (!expectedAcknowledgements.Remove((frame.Command, frame.Sequence)))
                        throw new InvalidDataException($"MiPlay 播放确认序号不匹配或重复（0x{frame.Command:X4}，{frame.Sequence}）。");
                if (frame.Command == MiPlayProtocolConstants.SetPlaySourceAcknowledgementCommand)
                {
                    if (payload.Length != 0) throw new InvalidDataException("MiPlay 播放来源确认正文无效。");
                    continue;
                }
                if (payload.Length != 5 || payload.Any(value => value != 0))
                    throw new InvalidDataException("接收端拒绝了 MiPlay 播放请求。");
            }
            return MiPlayCommandFrameCodec.Encode(frame.Command, frame.Sequence, payload);
        }
    }

    internal async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        await writeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            var useEncryption = IsEncrypted;
            if (!useEncryption)
            {
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
            }
            else
            {
                using var output = new MemoryStream();
                var offset = 0;
                while (offset < bytes.Length)
                {
                    if (!MiPlayCommandFrameCodec.TryDecode(bytes.Span[offset..], out var frame, out var consumed) ||
                        frame is null || consumed <= 0)
                        throw new InvalidDataException("MiPlay 发送命令帧不完整。");
                    if (frame.Command is MiPlayProtocolConstants.SetPlaySourceCommand or MiPlayProtocolConstants.OpenDeviceCommand)
                    {
                        lock (acknowledgementGate)
                            expectedAcknowledgements.Add((checked((ushort)(frame.Command + 1)), frame.Sequence));
                    }
                    var encoded = MiPlayCommandFrameCodec.Encode(frame.Command, frame.Sequence,
                        cipher.EncryptVersion1(frame.Payload));
                    output.Write(encoded);
                    offset += consumed;
                }
                await stream.WriteAsync(output.GetBuffer().AsMemory(0, checked((int)output.Length)), token).ConfigureAwait(false);
            }
            await stream.FlushAsync(token).ConfigureAwait(false);
        }
        finally { writeGate.Release(); }
    }

    private static byte[] NormalizeDeviceInfo(byte[] payload)
    {
        if (MiPlayLegacyDeviceInfoPayloadCodec.TryDecode(payload, out var decoded, out var consumed) &&
            decoded is { Fields.Count: > 0 } && consumed == payload.Length) return payload;
        // FusionPlay's verified 3-byte value envelope is not the legacy
        // length prefix. Normalize only that exact dialect, after AES/CRC.
        if (payload.Length <= 3 || !payload.AsSpan(0, 3).SequenceEqual(new byte[] { 0, 1, 0x55 }))
            throw new InvalidDataException("加密设备信息的头部格式尚未适配。");
        var normalized = payload.ToArray();
        var length = payload.Length - 3;
        normalized[0] = (byte)(length >> 16);
        normalized[1] = (byte)(length >> 8);
        normalized[2] = (byte)length;
        if (!MiPlayLegacyDeviceInfoPayloadCodec.TryDecode(normalized, out decoded, out consumed) ||
            decoded is not { Fields.Count: > 0 } || consumed != normalized.Length)
            throw new InvalidDataException("加密设备信息的字段格式或长度无效。");
        return normalized;
    }

    private async Task<byte[]> ReadWireFrameAsync(CancellationToken token)
    {
        var header = new byte[MiPlayProtocolConstants.CommandHeaderLength];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        if (header[0] != MiPlayProtocolConstants.CommandFrameMagic)
            throw new InvalidDataException("MiPlay 控制帧起始标记无效。");
        var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5));
        if (length > MiPlayCommandFrameCodec.MaximumPayloadLength)
            throw new InvalidDataException("MiPlay 控制帧超过长度上限。");
        var frame = new byte[header.Length + checked((int)length)];
        header.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(header.Length), token).ConfigureAwait(false);
        return frame;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
            await stream.DisposeAsync().ConfigureAwait(false);
        // No semaphore wait handle is allocated; an in-flight writer may still
        // release its gate while cancellation/socket disposal unwinds.
    }
}
