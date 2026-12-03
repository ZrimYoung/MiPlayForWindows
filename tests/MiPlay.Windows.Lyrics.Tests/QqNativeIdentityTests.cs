using System.Buffers.Binary;
using System.Text;
using MiPlay.Windows.Media.Lyrics;

namespace MiPlay.Windows.Lyrics.Tests;

public sealed class QqNativeIdentityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UniqueExecutablePatternIdentifiesKnownWritableStructure(bool initializeNextString)
    {
        var file = Image(initializeNextString);
        Assert.True(QqNativeIdentityLayout.TryParse(file, out var layout));
        Assert.NotNull(layout);
        Assert.Equal(0x1050U, layout.CodeRva);
        Assert.Equal(0x2080U, layout.StructureRva);
        Assert.Equal(0x4000U, layout.ImageSize);
        Assert.True(layout.ValidateRuntimeCode(file.AsSpan(0x250, QqNativeIdentityLayout.Pattern.Length), 0x10000000));
    }

    [Fact]
    public void RuntimeInstructionsMustExactlyMatchDiskAfterRebasing()
    {
        var file = Image(true);
        Assert.True(QqNativeIdentityLayout.TryParse(file, out var layout));
        var code = file.AsSpan(0x250, QqNativeIdentityLayout.Pattern.Length).ToArray();
        foreach (var offset in new[] { 1, 6, 12, 21, 26, 32, 41 }) Put(code, offset, Read(code, offset) + 0x02000000);
        Assert.True(layout!.ValidateRuntimeCode(code, 0x12000000));
        Assert.False(layout.ValidateRuntimeCode(code, 0x10000000));
        code[16] = 31; // A wildcarded immediate is not permission to ignore runtime changes.
        Assert.False(layout.ValidateRuntimeCode(code, 0x12000000));
    }

    [Fact]
    public void RuntimeCannotChangeToAnotherAcceptedInitializationOrder()
    {
        Assert.True(QqNativeIdentityLayout.TryParse(Image(false), out var layout));
        Assert.False(layout!.ValidateRuntimeCode(Image(true).AsSpan(0x250, QqNativeIdentityLayout.Pattern.Length), 0x10000000));
    }

    [Theory]
    [InlineData(0, 0)] // invalid MZ
    [InlineData(0x3C, 0xFFFFFFF0)] // overflowing PE pointer
    [InlineData(0x80, 0)] // invalid PE signature
    [InlineData(0x98, 0x20B)] // PE32+ is never interpreted as x86
    [InlineData(0x98 + 56, 129 * 1024 * 1024)] // image upper bound
    [InlineData(0x178 + 20, 0xFFFFFFF0)] // raw range overflows
    [InlineData(0x178 + 12, 0xFFFFFFF0)] // virtual range overflows
    [InlineData(0x1A0 + 12, 0x1100)] // virtual sections overlap
    [InlineData(0x1A0 + 20, 0x300)] // raw sections overlap
    [InlineData(0x1A0 + 36, 0x40000040)] // data is read-only, not a current-song global
    [InlineData(0x178 + 36, 0x40000020)] // opcode bytes outside executable sections
    [InlineData(0x250 + 1, 0x10001080)] // structure points into executable code
    [InlineData(0x250 + 6, 0x10002099)] // unknown string initialization order
    [InlineData(0x250 + 16, 31)] // unknown std::string inline capacity
    public void MalformedOrAmbiguousPeNeverReturnsALayout(int offset, uint value)
    {
        var image = Image(false); Put(image, offset, value);
        Assert.False(QqNativeIdentityLayout.TryParse(image, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(97)]
    public void InvalidSectionCountIsRejected(ushort count)
    {
        var image = Image(false); Put16(image, 0x86, count);
        Assert.False(QqNativeIdentityLayout.TryParse(image, out _));
    }

    [Fact]
    public void TwoExecutableOpcodeMatchesAreAmbiguous()
    {
        var image = Image(true);
        image.AsSpan(0x250, QqNativeIdentityLayout.Pattern.Length).CopyTo(image.AsSpan(0x350));
        Assert.False(QqNativeIdentityLayout.TryParse(image, out _));
    }

    [Fact]
    public void DuplicateBytesInDataAreNotScanned()
    {
        var image = Image(true);
        image.AsSpan(0x250, QqNativeIdentityLayout.Pattern.Length).CopyTo(image.AsSpan(0x700));
        Assert.True(QqNativeIdentityLayout.TryParse(image, out _));
    }

    [Fact]
    public void TruncationAtEveryFileBoundaryFailsWithoutExceptions()
    {
        var image = Image(true);
        for (var length = 0; length < 0xA00; length++)
            Assert.False(QqNativeIdentityLayout.TryParse(image.AsSpan(0, length), out _));
    }

    [Fact]
    public void RandomInputsDoNotThrowOrReturnLayouts()
    {
        var random = new Random(47);
        for (var iteration = 0; iteration < 1000; iteration++)
        {
            var bytes = new byte[random.Next(0, 4096)]; random.NextBytes(bytes);
            Assert.False(QqNativeIdentityLayout.TryParse(bytes, out _));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StableInlineAndHeapUtf8MetadataRetainsExactId(bool heap)
    {
        var memory = new Memory(heap ? "测试标题🎵 album long" : "Title", "Artist", "Album");
        Assert.True(QqNativeIdentitySnapshot.TryReadStable(memory.Read, Memory.Address, out var snapshot));
        Assert.NotNull(snapshot);
        Assert.Equal(728941899U, snapshot.SongId);
        Assert.Equal(memory.Title, snapshot.Title);
        Assert.True(snapshot.Matches(new("QQMusic.exe", memory.Title, "Artist", "Album", 180.25, "test")));
        Assert.All(memory.Requests, request => Assert.InRange(request.Count, 1, 1025));
        Assert.True(memory.Requests.Sum(request => request.Count) <= 4 * 116 + 6 * 1025);
    }

    [Theory]
    [InlineData(0x60, 0)] // local songs lack a service ID
    [InlineData(0x68, 86400001)]
    [InlineData(16, 1025)]
    [InlineData(20, 65536)]
    [InlineData(20, 2)]
    public void InvalidFixedStructureDoesNotFollowUnknownPointers(int offset, uint value)
    {
        var memory = new Memory("Title", "Artist", "Album"); Put(memory.Structure, offset, value);
        Assert.False(QqNativeIdentitySnapshot.TryReadStable(memory.Read, Memory.Address, out _));
        Assert.All(memory.Requests, request => Assert.Equal(Memory.Address, request.Address));
    }

    [Fact]
    public void TextLengthLimitCountsUtf8BytesAndAcceptsExactBoundary()
    {
        var memory = new Memory(new string('a', 1024), "Artist", "Album");
        Assert.True(QqNativeIdentitySnapshot.TryReadStable(memory.Read, Memory.Address, out _));
        var oversized = new Memory(new string('a', 1025), "Artist", "Album");
        Assert.False(QqNativeIdentitySnapshot.TryReadStable(oversized.Read, Memory.Address, out _));
        Assert.All(oversized.Requests, request => Assert.Equal(Memory.Address, request.Address));
    }

    [Fact]
    public void CorruptUtf8NullsAndControlsAreRejected()
    {
        foreach (var data in new[] { new byte[] { 0xFF, 0 }, new byte[] { (byte)'a', 0, (byte)'b', 0 }, new byte[] { (byte)'a', 10, 0 } })
        {
            var memory = new Memory("Title", "Artist", "Album");
            memory.Structure.AsSpan(0, 16).Clear(); data.CopyTo(memory.Structure, 0); Put(memory.Structure, 16, (uint)data.Length - 1);
            Assert.False(QqNativeIdentitySnapshot.TryReadStable(memory.Read, Memory.Address, out _));
        }
    }

    [Fact]
    public void UnterminatedOrPartialRemoteTextIsRejected()
    {
        var memory = new Memory(new string('x', 30), "Artist", "Album");
        memory.Strings[0x30000][^1] = 1;
        Assert.False(QqNativeIdentitySnapshot.TryReadStable(memory.Read, Memory.Address, out _));
        memory.Strings[0x30000] = new byte[2];
        Assert.False(QqNativeIdentitySnapshot.TryReadStable(memory.Read, Memory.Address, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0xFFFFFFF0)]
    public void RemoteStringPointersMustStayInTheX86UserRange(uint pointer)
    {
        var memory = new Memory(new string('x', 30), "Artist", "Album"); Put(memory.Structure, 0, pointer);
        Assert.False(QqNativeIdentitySnapshot.TryReadStable(memory.Read, Memory.Address, out _));
        Assert.All(memory.Requests, request => Assert.Equal(Memory.Address, request.Address));
    }

    [Fact]
    public void TrackChangeBetweenSnapshotsCannotReturnOldId()
    {
        var memory = new Memory("Title", "Artist", "Album");
        var structures = 0;
        byte[]? Read(ulong address, int count)
        {
            if (address == Memory.Address && ++structures == 3) Put(memory.Structure, 0x60, 123);
            return memory.Read(address, count);
        }
        Assert.False(QqNativeIdentitySnapshot.TryReadStable(Read, Memory.Address, out _));
    }

    [Fact]
    public void HeapContentChangeWithUnchangedDescriptorIsRejected()
    {
        var memory = new Memory(new string('x', 30), "Artist", "Album"); var reads = 0;
        byte[]? Read(ulong address, int count)
        {
            if (address == 0x30000 && ++reads == 2) memory.Strings[0x30000][0] = (byte)'y';
            return memory.Read(address, count);
        }
        Assert.False(QqNativeIdentitySnapshot.TryReadStable(Read, Memory.Address, out _));
    }

    [Theory]
    [InlineData(11999)] // seek backwards
    [InlineData(15000)] // seek forwards
    public void SeekWithinTheSameRecordingDoesNotInvalidateItsId(uint progress)
    {
        var memory = new Memory("Title", "Artist", "Album"); var structures = 0;
        byte[]? Read(ulong address, int count)
        {
            if (address == Memory.Address && ++structures == 3) Put(memory.Structure, 0x6C, progress);
            return memory.Read(address, count);
        }
        Assert.True(QqNativeIdentitySnapshot.TryReadStable(Read, Memory.Address, out _));
    }

    [Fact]
    public void NormalProgressAdvanceIsAllowed()
    {
        var memory = new Memory("Title", "Artist", "Album");
        byte[]? Read(ulong address, int count)
        {
            if (address == Memory.Address) Put(memory.Structure, 0x6C, QqNativeIdentityTests.Read(memory.Structure, 0x6C) + 1);
            return memory.Read(address, count);
        }
        Assert.True(QqNativeIdentitySnapshot.TryReadStable(Read, Memory.Address, out _));
    }

    [Fact]
    public void PauseAndUnspecifiedPlaybackStatesDoNotChangeASongIdentity()
    {
        var memory = new Memory("Title", "Artist", "Album");
        byte[]? Read(ulong address, int count)
        {
            if (address == Memory.Address) Put(memory.Structure, 0x70, QqNativeIdentityTests.Read(memory.Structure, 0x70) + 1);
            return memory.Read(address, count);
        }
        Assert.True(QqNativeIdentitySnapshot.TryReadStable(Read, Memory.Address, out _));
    }

    [Fact]
    public void NativeDurationZeroRemainsUnknownForMandatoryExactApiVerification()
    {
        var memory = new Memory("Title", "Artist", "Album");
        Put(memory.Structure, 0x68, 0); Put(memory.Structure, 0x6C, 0); Put(memory.Structure, 0x70, 2);
        Assert.True(QqNativeIdentitySnapshot.TryReadStable(memory.Read, Memory.Address, out var snapshot));
        Assert.NotNull(snapshot);
        var track = new QqLyricsTrack("QQMusic.exe", "Title", "Artist", "Album", 180.25, "test");
        var result = QqNativeIdentityReader.VerifySnapshot(snapshot, track, 5, 100);
        Assert.NotNull(result.Identity);
        Assert.Equal(0, result.Identity.DurationSeconds); // Never copied from the older SMTC duration.
        Assert.False(result.CurrentTrackMismatch);
        Assert.False(snapshot.Matches(track with { DurationSeconds = 0 }));
        Assert.False(snapshot.Matches(track with { Title = "Previous" }));
    }

    [Theory]
    [InlineData("Other.exe", "Title", "Artist", "Album", 180.25)]
    [InlineData("QQMusic.exe", "Other", "Artist", "Album", 180.25)]
    [InlineData("QQMusic.exe", "Title", "Other", "Album", 180.25)]
    [InlineData("QQMusic.exe", "Title", "Artist", "Other", 180.25)]
    [InlineData("QQMusic.exe", "Title", "Artist", "", 180.25)]
    [InlineData("QQMusic.exe", "Title", "Artist", "Album", 182.0)]
    [InlineData("QQMusic.exe", "Title", "Artist", "Album", double.NaN)]
    public void EveryNativeMetadataFieldMustMatchTheInput(string source, string title, string artist, string album, double seconds)
    {
        var native = new QqNativeIdentitySnapshot(1, "Title", "Artist", "Album", 180250, 12000, 1);
        Assert.False(native.Matches(new(source, title, artist, album, seconds, "test")));
    }

    [Fact]
    public void SafeWhitespaceAndCanonicalUnicodeDoNotCreateFalseMismatches()
    {
        var native = new QqNativeIdentitySnapshot(1, "café", "Artist / Guest", " Album ", 180250, 12000, 1);
        Assert.True(native.Matches(new("QQMusic.exe", "cafe\u0301", "Artist/Guest", "Album", 180, "test")));
    }

    [Fact]
    public void KnownNativeSongMismatchBlocksOldSmtcLyricsInsteadOfFallingBack()
    {
        var native = new QqNativeIdentitySnapshot(728941899, "Current", "Artist", "Album", 180250, 12000, 1);
        var oldTrack = new QqLyricsTrack("QQMusic.exe", "Previous", "Artist", "Album", 180.25, "test");
        var mismatch = QqNativeIdentityReader.VerifySnapshot(native, oldTrack, 5, 100);
        Assert.Null(mismatch.Identity); Assert.True(mismatch.CurrentTrackMismatch);
        var matched = QqNativeIdentityReader.VerifySnapshot(native, oldTrack with { Title = "Current" }, 5, 100);
        Assert.NotNull(matched.Identity); Assert.False(matched.CurrentTrackMismatch);
        Assert.Equal("728941899", matched.Identity.SongId);
        Assert.False(new QqIdentityReadResult(Status: "Unsupported").CurrentTrackMismatch);
    }

    [Fact]
    public async Task NonQqSourceDoesNotReadAnyProcess()
    {
        var reader = new QqNativeIdentityReader();
        var result = await reader.ReadAsync(new("Other.exe", "x", "x", "x", 1, "test"), CancellationToken.None);
        Assert.Null(result.Identity); Assert.Equal(0, reader.Diagnostics.MemoryBytesRead);
    }

    [Fact]
    public async Task CancellationBeforeReadDoesNotReadAnyProcess()
    {
        var reader = new QqNativeIdentityReader();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(
            new("QQMusic.exe", "x", "x", "x", 1, "test"), new CancellationToken(true)));
        Assert.Equal(0, reader.Diagnostics.MemoryBytesRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SupportedAndUnsupportedLayoutsAreCachedUntilTheirIdentityChanges(bool supported)
    {
        var cache = new QqNativeIdentityLayoutCache(); var image = supported ? Image(true) : new byte[20];
        var key = new QqNativeIdentityLayoutKey(5, 100, "QQMusic.dll", image.Length, 200, "22.71"); var loads = 0;
        byte[] Load() { loads++; return image; }
        var first = cache.Get(key, Load);
        Assert.Equal(supported, first.Layout is not null);
        Assert.Same(first, cache.Get(key, Load)); Assert.Equal(1, loads);
        foreach (var next in new[] { key with { ProcessId = 6 }, key with { ProcessStartUtcTicks = 101 },
            key with { Path = "other/QQMusic.dll" }, key with { ModifiedTicks = 201 }, key with { Version = "22.72" } })
        {
            _ = cache.Get(next, Load); Assert.Equal(next, cache.Get(next, Load).Key);
        }
        Assert.Equal(6, loads);
        cache.Clear(); _ = cache.Get(key, Load); Assert.Equal(7, loads);
    }

    [Fact]
    public void CacheDoesNotRememberReadFailuresOrAcceptWrongLength()
    {
        var cache = new QqNativeIdentityLayoutCache(); var image = Image(false);
        var key = new QqNativeIdentityLayoutKey(5, 100, "QQMusic.dll", image.Length, 200, "22.71");
        Assert.Throws<IOException>(() => cache.Get(key, () => throw new IOException()));
        Assert.Throws<InvalidDataException>(() => cache.Get(key, () => new byte[10]));
        Assert.NotNull(cache.Get(key, () => image).Layout);
    }

    [Fact]
    public void UpdatedDllCanRecoverFromANegativeCacheEntry()
    {
        var cache = new QqNativeIdentityLayoutCache();
        var oldKey = new QqNativeIdentityLayoutKey(5, 100, "QQMusic.dll", 20, 200, "22.70");
        Assert.Null(cache.Get(oldKey, () => new byte[20]).Layout);
        var replacement = Image(true);
        var nextKey = oldKey with { Length = replacement.Length, ModifiedTicks = 201, Version = "22.71" };
        Assert.NotNull(cache.Get(nextKey, () => replacement).Layout);
    }

    private static byte[] Image(bool next)
    {
        var bytes = new byte[0xA00]; Put16(bytes, 0, 0x5A4D); Put(bytes, 0x3C, 0x80); Put(bytes, 0x80, 0x4550);
        Put16(bytes, 0x84, 0x14C); Put16(bytes, 0x86, 2); Put16(bytes, 0x94, 224);
        Put16(bytes, 0x98, 0x10B); Put(bytes, 0x98 + 28, 0x10000000); Put(bytes, 0x98 + 56, 0x4000); Put(bytes, 0x98 + 60, 0x200);
        Section(bytes, 0x178, 0x1000, 0x200, 0x60000020); Section(bytes, 0x1A0, 0x2000, 0x600, 0xC0000040);
        var pattern = QqNativeIdentityLayout.Pattern;
        for (var index = 0; index < pattern.Length; index++) bytes[0x250 + index] = pattern[index] ?? 0;
        const uint va = 0x10002080; var length = va + (next ? 0x28U : 0x10U);
        Put(bytes, 0x251, va); Put(bytes, 0x256, length); Put(bytes, 0x25C, length + 4); Put(bytes, 0x260, 15);
        Put(bytes, 0x265, va + 0x18); Put(bytes, 0x26A, length + 0x18); Put(bytes, 0x270, length + 0x1C); Put(bytes, 0x274, 15); Put(bytes, 0x279, va + 0x30);
        return bytes;
    }

    private static void Section(byte[] bytes, int offset, uint rva, uint raw, uint flags)
    { Put(bytes, offset + 8, 0x400); Put(bytes, offset + 12, rva); Put(bytes, offset + 16, 0x400); Put(bytes, offset + 20, raw); Put(bytes, offset + 36, flags); }
    private static void Put(byte[] bytes, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), value);
    private static void Put16(byte[] bytes, int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset, 2), value);
    private static uint Read(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));

    private sealed class Memory
    {
        internal const ulong Address = 0x20000;
        internal readonly byte[] Structure = new byte[116];
        internal readonly Dictionary<ulong, byte[]> Strings = new();
        internal readonly List<(ulong Address, int Count)> Requests = new();
        internal string Title { get; }
        internal Memory(string title, string artist, string album)
        {
            Title = title;
            var fields = new[] { title, artist, album };
            for (var index = 0; index < fields.Length; index++)
            {
                var text = Encoding.UTF8.GetBytes(fields[index] + '\0'); var offset = index * 24;
                if (text.Length <= 16) { text.CopyTo(Structure, offset); Put(Structure, offset + 20, 15); }
                else { var address = 0x30000U + (uint)index * 0x1000; Put(Structure, offset, address); Put(Structure, offset + 20, (uint)text.Length - 1); Strings[address] = text; }
                Put(Structure, offset + 16, (uint)text.Length - 1);
            }
            Put(Structure, 0x60, 728941899); Put(Structure, 0x68, 180250); Put(Structure, 0x6C, 12000); Put(Structure, 0x70, 1);
        }
        internal byte[]? Read(ulong address, int count)
        {
            Requests.Add((address, count));
            var bytes = address == Address ? Structure : Strings.GetValueOrDefault(address);
            return bytes?.ToArray();
        }
    }
}
