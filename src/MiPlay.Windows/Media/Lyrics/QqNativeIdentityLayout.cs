using System.Buffers.Binary;

namespace MiPlay.Windows.Media.Lyrics;

/// <summary>
/// The public QQ 20.43-era x86 layout is an opt-in, fail-closed compatibility
/// input, not a supported QQ API. Only executable PE32 sections are searched.
/// See ThirdParty/QQIdentity-NOTICE.txt for the pinned original reference.
/// </summary>
internal sealed record QqNativeIdentityLayout(uint ImageBase, uint ImageSize, uint CodeRva,
    uint StructureRva, byte[] Code)
{
    internal const int MaximumImageBytes = 128 * 1024 * 1024;
    internal const int StructureBytes = 0x74;
    // Original public Tencent.cs pattern. Null entries are relocated operands.
    private static readonly byte?[] PatternBytes =
    {
        0xA2,null,null,null,null, 0xA3,null,null,null,null,
        0xC7,0x05,null,null,null,null,null,null,null,null,
        0xA2,null,null,null,null, 0xA3,null,null,null,null,
        0xC7,0x05,null,null,null,null,null,null,null,null,
        0xA2,null,null,null,null,0xA3
    };
    internal static ReadOnlySpan<byte?> Pattern => PatternBytes;

    internal static bool TryParse(ReadOnlySpan<byte> file, out QqNativeIdentityLayout? layout)
    {
        layout = null;
        if (file.Length is < 0x100 or > MaximumImageBytes || U16(file, 0) != 0x5A4D) return false;
        var pe = U32(file, 0x3C);
        if (pe < 0x40 || !Contains(file.Length, pe, 24) || U32(file, (int)pe) != 0x00004550) return false;
        var coff = checked((int)pe + 4);
        if (U16(file, coff) != 0x14C) return false; // IMAGE_FILE_MACHINE_I386
        var count = U16(file, coff + 2);
        var optionalSize = U16(file, coff + 16);
        var optional = coff + 20;
        if (count is 0 or > 96 || optionalSize < 96 || !Contains(file.Length, (uint)optional, optionalSize) ||
            U16(file, optional) != 0x10B) return false; // PE32 only, never reinterpret PE32+.
        var imageBase = U32(file, optional + 28);
        var imageSize = U32(file, optional + 56);
        var headersSize = U32(file, optional + 60);
        var table = optional + optionalSize;
        if (imageBase < 0x10000 || imageSize is 0 or > MaximumImageBytes ||
            (ulong)imageBase + imageSize > (ulong)uint.MaxValue + 1 ||
            headersSize < table + count * 40 || headersSize > file.Length ||
            !Contains(file.Length, (uint)table, count * 40)) return false;

        var sections = new List<Section>(count);
        for (var index = 0; index < count; index++)
        {
            var offset = table + index * 40;
            var virtualSize = U32(file, offset + 8);
            var rva = U32(file, offset + 12);
            var rawSize = U32(file, offset + 16);
            var raw = U32(file, offset + 20);
            var flags = U32(file, offset + 36);
            var mappedSize = Math.Max(virtualSize, rawSize);
            if (mappedSize == 0) continue;
            if (rva < headersSize || (ulong)rva + mappedSize > imageSize ||
                (rawSize != 0 && (raw < headersSize || !Contains(file.Length, raw, rawSize)))) return false;
            var section = new Section(rva, mappedSize, raw, rawSize, flags);
            if (sections.Any(previous => Overlaps(previous.Rva, previous.Size, rva, mappedSize) ||
                (rawSize > 0 && previous.RawSize > 0 && Overlaps(previous.Raw, previous.RawSize, raw, rawSize)))) return false;
            sections.Add(section);
        }

        uint matchRva = 0, structureRva = 0;
        byte[]? code = null;
        var matches = 0;
        foreach (var section in sections)
        {
            if ((section.Flags & 0x20000000) == 0 || section.RawSize < Pattern.Length) continue;
            var bytes = file.Slice((int)section.Raw, (int)section.RawSize);
            for (var index = 0; index <= bytes.Length - Pattern.Length; index++)
            {
                if (bytes[index] != 0xA2) continue;
                if (!Matches(bytes.Slice(index, Pattern.Length))) continue;
                // More than one raw opcode match is ambiguous even if only one
                // would pass the later data-layout checks. Never select one.
                if (++matches != 1) return false;
                var candidate = bytes.Slice(index, Pattern.Length);
                var structureVa = U32(candidate, 1);
                if (structureVa < imageBase) return false;
                var candidateRva = structureVa - imageBase;
                if (!OperandsMatch(candidate, structureVa) || !sections.Any(data =>
                    (data.Flags & 0xC0000000) == 0xC0000000 && (data.Flags & 0x20000000) == 0 &&
                    candidateRva >= data.Rva && (ulong)candidateRva + StructureBytes <= (ulong)data.Rva + data.Size)) return false;
                matchRva = checked(section.Rva + (uint)index);
                structureRva = candidateRva;
                code = candidate.ToArray();
            }
        }
        if (matches != 1 || code is null) return false;
        layout = new(imageBase, imageSize, matchRva, structureRva, code);
        return true;
    }

    internal bool ValidateRuntimeCode(ReadOnlySpan<byte> code, ulong moduleBase)
    {
        if (moduleBase < 0x10000 || moduleBase + ImageSize > (ulong)uint.MaxValue + 1 ||
            code.Length != Code.Length || !Matches(code)) return false;
        var structureVa = moduleBase + StructureRva;
        if (structureVa > uint.MaxValue || !OperandsMatch(code, (uint)structureVa)) return false;
        // Compare every instruction byte, including wildcarded immediates. Only
        // the seven known absolute addresses may differ because of PE relocation.
        var expected = Code.ToArray();
        foreach (var offset in new[] { 1, 6, 12, 21, 26, 32, 41 })
        {
            var preferred = U32(expected, offset);
            if (preferred < ImageBase || (ulong)(preferred - ImageBase) + moduleBase > uint.MaxValue) return false;
            BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(offset, 4), (uint)(moduleBase + preferred - ImageBase));
        }
        return code.SequenceEqual(expected);
    }

    private static bool Matches(ReadOnlySpan<byte> bytes)
    {
        var pattern = Pattern;
        if (bytes.Length < pattern.Length) return false;
        for (var index = 0; index < pattern.Length; index++)
            if (pattern[index] is { } value && bytes[index] != value) return false;
        return true;
    }

    private static bool OperandsMatch(ReadOnlySpan<byte> code, uint structureVa)
    {
        // MSVC may initialize the next string's size/capacity before clearing
        // this string's inline first byte. QQ 22.71's verified disk image uses
        // this second order; both retain 24-byte strings and 15-byte SSO storage.
        var length = U32(code, 6);
        if (length != (ulong)structureVa + 0x10 && length != (ulong)structureVa + 0x28) return false;
        return (ulong)structureVa + StructureBytes <= (ulong)uint.MaxValue + 1 &&
            U32(code, 1) == structureVa && U32(code, 12) == length + 4 && U32(code, 16) == 15 &&
            U32(code, 21) == structureVa + 0x18 && U32(code, 26) == length + 0x18 &&
            U32(code, 32) == length + 0x1C && U32(code, 36) == 15 &&
            U32(code, 41) == structureVa + 0x30;
    }

    private static bool Contains(int total, uint offset, long length) => length >= 0 && (ulong)offset + (ulong)length <= (ulong)total;
    private static bool Overlaps(uint left, uint leftSize, uint right, uint rightSize) =>
        (ulong)left < (ulong)right + rightSize && (ulong)right < (ulong)left + leftSize;
    private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
    private sealed record Section(uint Rva, uint Size, uint Raw, uint RawSize, uint Flags);
}
