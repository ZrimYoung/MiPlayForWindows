using System.Buffers.Binary;

namespace DLNACast.Core.MiPlay;

public enum MiPlayReceiverMediaAction { Pause, Resume, Previous, Next, Seek }

/// <summary>Explicit transport keys from a connected receiver, distinct from playback state reports.</summary>
public readonly record struct MiPlayReceiverMediaCommand(MiPlayReceiverMediaAction Action, long PositionMilliseconds = 0)
{
    internal static bool TryDecode(ReadOnlySpan<byte> payload, out MiPlayReceiverMediaCommand command)
    {
        // Match the entire length-prefixed key, type and value. A key-up, nested field,
        // state notification or trailing second command must never operate the player.
        command = default;
        if (payload.SequenceEqual("\u0009key-pause\0\u0001"u8)) command = new(MiPlayReceiverMediaAction.Pause);
        else if (payload.SequenceEqual("\u000akey-resume\0\u0001"u8)) command = new(MiPlayReceiverMediaAction.Resume);
        else if (payload.SequenceEqual("\u0008key-prev\0\u0001"u8)) command = new(MiPlayReceiverMediaAction.Previous);
        else if (payload.SequenceEqual("\u0008key-next\0\u0001"u8)) command = new(MiPlayReceiverMediaAction.Next);
        else if (payload.Length == 18 && payload.StartsWith("\u0008key-seek\u0009"u8))
        {
            var ms = BinaryPrimitives.ReadUInt64BigEndian(payload[10..]);
            if (ms > int.MaxValue) return false;
            command = new(MiPlayReceiverMediaAction.Seek, (long)ms);
        }
        else return false;
        return true;
    }
}
