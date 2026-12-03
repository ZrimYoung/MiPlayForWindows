using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using MiPlay.Windows.Media.Lyrics.ThirdParty;

namespace MiPlay.Windows.Media.Lyrics;

/// <summary>Bounded QQ lyric format adapter; no files, network, account material, or playback operations.</summary>
internal static class QqLyricsDecoder
{
    public const int MaximumInputBytes = 512 * 1024;
    public const int MaximumDecodedBytes = 2 * 1024 * 1024;
    public const int MaximumTimestampMilliseconds = 24 * 60 * 60 * 1000;
    private const int MaximumLines = 4096, MaximumWords = 65536;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly byte[] Key = Encoding.ASCII.GetBytes("!@#)(*$%123ZXC!@!@#)(NHL");
    private static readonly byte[] PcHeader = [0x98, 0x25, 0xb0, 0xac, 0xe3, 0x02, 0x83, 0x68, 0xe8, 0xfc, 0x6c];
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex Metadata = new(@"^\[(ti|ar|al|offset):([^\r\n]*)\]$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex QrcLine = new(@"^\[(\d+),(\d+)\](.*)$", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex QrcWord = new(@"(.*?)\((\d+),(\d+)\)", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex LrcTime = new(@"\[(\d{1,4}):(\d{2})(?:[.:](\d{1,3}))?\]", RegexOptions.CultureInvariant, RegexTimeout);

    public static QqDecodedLyrics Decode(ReadOnlyMemory<byte> data)
    {
        if (data.Length is < 1 or > MaximumInputBytes) throw new InvalidDataException("歌词文件为空或超过读取限制。");
        var bytes = data.Span;
        // The PC wrapper is not ordinary TripleDES: QMC masking, an 11-byte header,
        // QQ's custom DES tables, then zlib. Cloud QRC omits the PC wrapper.
        if (bytes.StartsWith(PcHeader))
        {
            if (bytes.Length <= 11 || (bytes.Length - 11) % 8 != 0) throw new FormatException("QRC 缓存加密块不完整。");
            var unmasked = QqQmcMask.Transform(bytes);
            if (unmasked.AsSpan(0, 11).SequenceEqual("[offset:0]\n"u8))
                return Parse(DecryptAndInflate(unmasked.AsSpan(11)));
        }
        try
        {
            var text = StrictUtf8.GetString(bytes).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (text.StartsWith('[') || text.StartsWith('<')) return Parse(text);
            if (text.Length % 2 == 0 && text.All(Uri.IsHexDigit))
                return Parse(DecryptAndInflate(Convert.FromHexString(text)));
        }
        catch (DecoderFallbackException) { /* Expected for the encrypted binary variant. */ }
        return Parse(DecryptAndInflate(bytes));
    }

    public static QqDecodedLyrics Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (StrictUtf8.GetByteCount(text) > MaximumDecodedBytes) throw new InvalidDataException("解码后的歌词超过大小限制。");
        ValidateCharacters(text);
        if (text.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) || text.Contains("<!ENTITY", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("歌词不能包含外部实体或文档类型。");
        text = text.TrimStart('\uFEFF');
        var isQrcXml = text.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal);
        if (isQrcXml) text = ExtractQrcContent(text);
        ValidateCharacters(text);
        var title = ""; var artist = ""; var album = ""; var offset = 0; var hasOffset = false;
        var rows = new List<string>();
        using var source = new StringReader(text);
        string? physicalLine;
        var physicalLines = 0;
        while ((physicalLine = source.ReadLine()) is not null)
        {
            if (++physicalLines > MaximumLines * 2) throw new InvalidDataException("歌词文件行数过多。");
            var value = physicalLine.TrimEnd('\r');
            var match = Metadata.Match(value);
            if (!match.Success) { if (value.Length > 0) rows.Add(value); continue; }
            var metadataValue = match.Groups[2].Value;
            if (metadataValue.Length > 1024) throw new FormatException("歌词元数据过长。");
            switch (match.Groups[1].Value.ToLowerInvariant())
            {
                case "ti": title = AssignMetadata(title, metadataValue); break;
                case "ar": artist = AssignMetadata(artist, metadataValue); break;
                case "al": album = AssignMetadata(album, metadataValue); break;
                case "offset":
                    if (!int.TryParse(metadataValue, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed) ||
                        parsed is < -MaximumTimestampMilliseconds or > MaximumTimestampMilliseconds || (hasOffset && offset != parsed))
                        throw new FormatException("歌词时间偏移无效。");
                    offset = parsed; hasOffset = true; break;
            }
        }
        var lines = new List<QqLyricLine>(); var words = 0;
        foreach (var row in rows)
        {
            var qrc = QrcLine.Match(row);
            if (qrc.Success)
            {
                var start = Number(qrc.Groups[1].Value); var duration = Number(qrc.Groups[2].Value);
                var end = AddTime(start, duration);
                var body = qrc.Groups[3].Value;
                var pieces = new List<QqLyricWord>(); var visible = new StringBuilder(); var consumed = 0; var previousWordStart = -1;
                foreach (Match word in QrcWord.Matches(body))
                {
                    if (++words > MaximumWords) throw new InvalidDataException("歌词时间片段过多。");
                    var wordStart = Number(word.Groups[2].Value); var wordEnd = AddTime(wordStart, Number(word.Groups[3].Value));
                    // Real QQ QRC can let the final syllable continue beyond the
                    // nominal line end (the verified sample has a 300 ms overlap).
                    // Preserve both original times; the provider checks the whole
                    // document against the actual song duration.
                    if (wordStart < start || wordStart > end || wordStart < previousWordStart)
                        throw new FormatException("歌词逐字时间不在有效行范围内。");
                    previousWordStart = wordStart;
                    var content = word.Groups[1].Value;
                    visible.Append(content);
                    pieces.Add(new(Adjust(wordStart, offset), Adjust(wordEnd, offset), content));
                    consumed = word.Index + word.Length;
                }
                if (pieces.Count > 0)
                {
                    // Punctuation or spaces after the final timed word must not disappear.
                    var tail = body[consumed..];
                    if (Regex.IsMatch(tail, @"\(\d+,", RegexOptions.CultureInvariant, RegexTimeout))
                        throw new FormatException("歌词逐字时间格式无效。");
                    visible.Append(tail);
                }
                else visible.Append(body);
                if (lines.Count >= MaximumLines) throw new InvalidDataException("歌词行数过多。");
                lines.Add(new(Adjust(start, offset), Adjust(end, offset), visible.ToString(), pieces));
            }
            else
            {
                // Only leading tags denote timing. A literal [01:23] in the lyric
                // text is not a second schedule entry and must remain visible.
                var markers = new List<Match>(); var prefixLength = 0;
                foreach (Match marker in LrcTime.Matches(row))
                {
                    if (marker.Index != prefixLength) break;
                    markers.Add(marker); prefixLength += marker.Length;
                }
                if (markers.Count == 0)
                {
                    if (row.Length > 1 && row[0] == '[' && char.IsAsciiDigit(row[1]))
                        throw new FormatException("歌词行时间格式无效。");
                    continue; // Known metadata tags and comments are not timed lyric lines.
                }
                var last = markers[^1];
                var content = row[(last.Index + last.Length)..];
                foreach (Match marker in markers)
                {
                    var seconds = Number(marker.Groups[2].Value);
                    if (seconds >= 60) throw new FormatException("歌词秒数无效。");
                    var fraction = marker.Groups[3].Value;
                    var milliseconds = fraction.Length == 0 ? 0 : Number(fraction.PadRight(3, '0'));
                    var time = AddTime(checked((long)Number(marker.Groups[1].Value) * 60000), checked(seconds * 1000 + milliseconds));
                    if (lines.Count >= MaximumLines) throw new InvalidDataException("歌词行数过多。");
                    lines.Add(new(Adjust(time, offset), null, content, []));
                }
            }
            if (lines.Count > MaximumLines) throw new InvalidDataException("歌词行数过多。");
        }
        if (lines.Count == 0 || !lines.Any(line => !string.IsNullOrWhiteSpace(line.Text))) throw new FormatException("歌词没有有效时间轴。");
        // LRC permits repeated timing tags and lines written in verse/chorus order.
        var ordered = lines.OrderBy(line => line.StartMilliseconds).ToArray();
        return new(title, artist, album, offset, ordered);
    }

    private static string AssignMetadata(string existing, string incoming) =>
        existing.Length != 0 && !string.Equals(existing, incoming, StringComparison.Ordinal)
            ? throw new FormatException("歌词元数据互相冲突。") : incoming;

    private static void ValidateCharacters(string text)
    {
        if (text.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t')))
            throw new FormatException("歌词包含无效控制字符。");
    }

    private static int Number(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number <= MaximumTimestampMilliseconds
            ? number : throw new FormatException("歌词时间无效。");

    private static int AddTime(long start, long duration) => start + duration <= MaximumTimestampMilliseconds
        ? checked((int)(start + duration)) : throw new FormatException("歌词时间超出范围。");

    private static int Adjust(int time, int offset)
    {
        var adjusted = (long)time - offset;
        if (adjusted > MaximumTimestampMilliseconds) throw new FormatException("偏移后的歌词时间超出范围。");
        return (int)Math.Max(0, adjusted);
    }

    private static string ExtractQrcContent(string xml)
    {
        // QQ's own cache may contain unescaped quotes inside this attribute. End
        // at the Lyric_1 node's closing delimiter, not at its first embedded quote.
        var node = xml.IndexOf("<Lyric_1 ", StringComparison.Ordinal);
        if (node < 0 || xml.IndexOf("<Lyric_", node + 1, StringComparison.Ordinal) >= 0) throw new FormatException("不支持的 QRC 文档结构。");
        const string prefix = "LyricContent=\"";
        var start = xml.IndexOf(prefix, node, StringComparison.Ordinal);
        var end = xml.LastIndexOf("\"/>", StringComparison.Ordinal);
        if (start < 0 || end < start + prefix.Length) throw new FormatException("QRC 歌词正文不完整。");
        if (!Regex.IsMatch(xml[(end + 3)..], @"\A\s*</LyricInfo>\s*</QrcInfos>\s*\z", RegexOptions.CultureInvariant, RegexTimeout))
            throw new FormatException("QRC 文档结束标记无效。");
        var content = xml[(start + prefix.Length)..end];
        if (content.Contains("\"/>", StringComparison.Ordinal)) throw new FormatException("QRC 歌词结束标记有歧义。");
        // Decode built-in and numeric entities once; external entity processing is never invoked.
        return Regex.Replace(content, @"&(quot|apos|lt|gt|amp|#\d{1,7}|#x[\da-fA-F]{1,6});", match =>
        {
            var entity = match.Groups[1].Value;
            if (entity[0] != '#') return entity switch
            { "quot" => "\"", "apos" => "'", "lt" => "<", "gt" => ">", _ => "&" };
            var numeric = entity.StartsWith("#x", StringComparison.Ordinal);
            var digits = entity[(numeric ? 2 : 1)..];
            if (!int.TryParse(digits, numeric ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                    CultureInfo.InvariantCulture, out var codepoint) || !Rune.IsValid(codepoint))
                throw new FormatException("QRC 字符引用无效。");
            return char.ConvertFromUtf32(codepoint);
        }, RegexOptions.CultureInvariant, RegexTimeout);
    }

    private static string DecryptAndInflate(ReadOnlySpan<byte> encrypted)
    {
        if (encrypted.Length == 0 || encrypted.Length % 8 != 0) throw new FormatException("QRC 加密块长度无效。");
        var schedule = new byte[3][][];
        for (var i = 0; i < 3; i++) schedule[i] = Enumerable.Range(0, 16).Select(_ => new byte[6]).ToArray();
        QqDesHelper.TripleDESKeySetup(Key, schedule, QqDesHelper.DECRYPT);
        var decrypted = new byte[encrypted.Length]; var input = new byte[8]; var output = new byte[8];
        for (var i = 0; i < encrypted.Length; i += 8)
        {
            encrypted.Slice(i, 8).CopyTo(input);
            QqDesHelper.TripleDESCrypt(input, output, schedule);
            output.CopyTo(decrypted, i);
        }
        using var compressed = new MemoryStream(decrypted, writable: false);
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = zlib.Read(buffer)) != 0)
        {
            if (decoded.Length + read > MaximumDecodedBytes) throw new InvalidDataException("QRC 解压超过大小限制。");
            decoded.Write(buffer, 0, read);
        }
        return StrictUtf8.GetString(decoded.GetBuffer(), 0, checked((int)decoded.Length));
    }
}

/// <summary>QQ PC lyric-cache mask. Ported from valenbine/LRC-GET (MIT); see ThirdParty notices.</summary>
internal static class QqQmcMask
{
    private static readonly byte[,] Seed =
    {
        {0x4a,0xd6,0xca,0x90,0x67,0xf7,0x52}, {0x5e,0x95,0x23,0x9f,0x13,0x11,0x7e},
        {0x47,0x74,0x3d,0x90,0xaa,0x3f,0x51}, {0xc6,0x09,0xd5,0x9f,0xfa,0x66,0xf9},
        {0xf3,0xd6,0xa1,0x90,0xa0,0xf7,0xf0}, {0x1d,0x95,0xde,0x9f,0x84,0x11,0xf4},
        {0x0e,0x74,0xbb,0x90,0xbc,0x3f,0x92}, {0x00,0x09,0x5b,0x9f,0x62,0x66,0xa1}
    };

    internal static byte[] Transform(ReadOnlySpan<byte> data)
    {
        var result = new byte[data.Length]; var x = -1; var y = 8; var dx = 1; var index = -1;
        byte Next()
        {
            while (true)
            {
                index++;
                byte mask;
                if (x < 0) { dx = 1; y = (8 - y) % 8; mask = 0xc3; }
                else if (x > 6) { dx = -1; y = 7 - y; mask = 0xd8; }
                else mask = Seed[y, x];
                x += dx;
                if (index == 0x8000 || (index > 0x8000 && (index + 1) % 0x8000 == 0)) continue;
                return mask;
            }
        }
        for (var i = 0; i < data.Length; i++) result[i] = (byte)(data[i] ^ Next());
        return result;
    }
}
