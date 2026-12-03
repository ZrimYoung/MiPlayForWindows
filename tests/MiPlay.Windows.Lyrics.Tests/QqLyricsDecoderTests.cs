using System.IO.Compression;
using System.Text;
using MiPlay.Windows.Media.Lyrics;
using MiPlay.Windows.Media.Lyrics.ThirdParty;

namespace MiPlay.Windows.Lyrics.Tests;

public sealed class QqLyricsDecoderTests
{
    private const string Timed = "[ti:Synthetic]\n[ar:Test Artist]\n[al:Test Album]\n[offset:0]\n[1000,3000]First (1000,1000)line(2000,2000)\n[5000,1000]End(5000,1000)";
    private static string Xml(string content) => $"<?xml version=\"1.0\" encoding=\"utf-8\"?><QrcInfos><LyricInfo LyricCount=\"1\"><Lyric_1 LyricType=\"1\" LyricContent=\"{content}\"/></LyricInfo></QrcInfos>";

    [Fact]
    public void PcCacheDecryptsRealFormatAndRetainsMetadataAndWordTimes()
    {
        var result = QqLyricsDecoder.Decode(PcCache(Xml(Timed)));
        Assert.Equal("Synthetic", result.Title);
        Assert.Equal("Test Artist", result.Artist);
        Assert.Equal("Test Album", result.Album);
        Assert.Equal(2, result.LineCount);
        Assert.Equal(3, result.WordCount);
        Assert.Equal(6000, result.LastTimestampMilliseconds);
        Assert.Equal("First line", result.Lines[0].Text);
        Assert.Equal(1000, result.Lines[0].Words[0].StartMilliseconds);
        Assert.Equal(2000, result.Lines[0].Words[0].EndMilliseconds);
        Assert.Equal("[00:01.000]First line\n[00:05.000]End\n", result.ToLrc());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CloudQrcHasNoPcWrapper(bool hex)
    {
        var cipher = Encrypt(Xml(Timed));
        var bytes = hex ? Encoding.ASCII.GetBytes(Convert.ToHexString(cipher)) : cipher;
        Assert.Equal(3, QqLyricsDecoder.Decode(bytes).WordCount);
    }

    [Fact]
    public void BareQuotesInsideQrcAttributeDoNotTruncateLaterLines()
    {
        var body = "[ti:Quotes]\n[1000,500]He said \"hi\"(1000,500)\n[100000,1000]Final(100000,1000)";
        var result = QqLyricsDecoder.Decode(PcCache(Xml(body)));
        Assert.Equal(2, result.LineCount);
        Assert.Equal("He said \"hi\"", result.Lines[0].Text);
        Assert.Equal(101000, result.LastTimestampMilliseconds);
    }

    [Fact]
    public void PlainTranslationCacheRetainsTimedLrcAndUtf8()
    {
        var text = "[ti:翻译]\n[ar:歌手]\n[al:专辑]\n[00:01.005]第一行\n[00:50.010]第二行";
        var result = QqLyricsDecoder.Decode(PcCache(text));
        Assert.Equal("翻译", result.Title);
        Assert.Equal(2, result.LineCount);
        Assert.Equal(0, result.WordCount);
        Assert.Equal(50010, result.LastTimestampMilliseconds);
        Assert.Contains("[00:01.005]第一行", result.ToLrc());
    }

    [Theory]
    [InlineData(100, 900)]
    [InlineData(-250, 1250)]
    public void OffsetIsAppliedToLineAndWordsExactlyOnce(int offset, int expected)
    {
        var result = QqLyricsDecoder.Parse(Xml(Timed.Replace("[offset:0]", $"[offset:{offset}]")));
        Assert.Equal(expected, result.Lines[0].StartMilliseconds);
        Assert.Equal(expected, result.Lines[0].Words[0].StartMilliseconds);
        Assert.DoesNotContain("offset", result.ToLrc());
        Assert.Equal(expected, QqLyricsDecoder.Parse(result.ToLrc()).Lines[0].StartMilliseconds);
    }

    [Fact]
    public void PreZeroWordTimesClampedWithoutIntroducingFalseOrderingErrors()
    {
        var result = QqLyricsDecoder.Parse("[offset:500]\n[0,1000]a(0,100)b(100,100)");
        Assert.All(result.Lines[0].Words, word => Assert.Equal(0, word.StartMilliseconds));
    }

    [Fact]
    public void FinalWordMayContinuePastNominalLineEndWithoutClampingItsOriginalTiming()
    {
        var result = QqLyricsDecoder.Parse("[1000,1000]tail(1900,400)");
        Assert.Equal(2000, result.Lines[0].EndMilliseconds);
        Assert.Equal(2300, result.Lines[0].Words[0].EndMilliseconds);
        Assert.Equal(2300, result.LastTimestampMilliseconds);
    }

    [Fact]
    public void RepeatedLrcTagsAreScheduledAndLiteralTextTimesRemainText()
    {
        var result = QqLyricsDecoder.Parse("[00:12][00:02.34]Meet at [01:23] tomorrow\n[01:02.123]Last");
        Assert.Equal(3, result.LineCount);
        Assert.Equal(2340, result.Lines[0].StartMilliseconds);
        Assert.Equal(12000, result.Lines[1].StartMilliseconds);
        Assert.Equal(62123, result.Lines[2].StartMilliseconds);
        Assert.Equal("Meet at [01:23] tomorrow", result.Lines[0].Text);
    }

    [Fact]
    public void EmptyEndMarkerAndUntimedCreditsArePreservedAppropriately()
    {
        var result = QqLyricsDecoder.Parse("[by:synthetic author]\n[00:01.00]Verse\n[00:02.00]");
        Assert.Equal(2, result.LineCount);
        Assert.EndsWith("[00:02.000]\n", result.ToLrc());
        Assert.DoesNotContain("synthetic author", result.ToLrc());
    }

    [Fact]
    public void XmlEntitiesDecodeOnceAndPunctuationAfterFinalWordIsKept()
    {
        var result = QqLyricsDecoder.Parse(Xml("[1000,1000]A&amp;B(1000,1000)! (end)"));
        Assert.Equal("A&B! (end)", result.Lines[0].Text);
        var encoded = QqLyricsDecoder.Parse(Xml("[1000,1000]&amp;quot;(1000,1000)"));
        Assert.Equal("&quot;", encoded.Lines[0].Text);
    }

    [Fact]
    public void NumericXmlReferencesPreserveUnicodeAndRejectControlCharacters()
    {
        var result = QqLyricsDecoder.Parse(Xml("[1000,1000]&#x1F3B5;&#65;(1000,1000)"));
        Assert.Equal("\U0001F3B5A", result.Lines[0].Text);
        Assert.Throws<FormatException>(() => QqLyricsDecoder.Parse(Xml("[1000,1000]&#0;(1000,1000)")));
        Assert.Throws<FormatException>(() => QqLyricsDecoder.Parse(Xml("[1000,1000]&#xD800;(1000,1000)")));
    }

    [Fact]
    public void IncompleteOrAmbiguousCacheContainersAreRejected()
    {
        var xml = Xml(Timed);
        Assert.Throws<FormatException>(() => QqLyricsDecoder.Parse(xml.Replace("</LyricInfo></QrcInfos>", "")));
        Assert.Throws<FormatException>(() => QqLyricsDecoder.Parse(xml.Replace("</LyricInfo>", "<Extra v=\"x\"/></LyricInfo>")));
        Assert.Throws<FormatException>(() => QqLyricsDecoder.Decode(PcCache(Timed)[..^1]));
    }

    [Fact]
    public void OneLongLineCannotBypassTheTimedLineCountLimit()
    {
        var tooManyTags = string.Concat(Enumerable.Repeat("[00:01]", 4097)) + "text";
        Assert.Throws<InvalidDataException>(() => QqLyricsDecoder.Parse(tooManyTags));
        Assert.Throws<InvalidDataException>(() => QqLyricsDecoder.Parse(string.Concat(Enumerable.Repeat("comment\n", 8193)) + "[00:01]text"));
    }

    [Fact]
    public void CanonicalHashIncludesTimingAndWordsButNotAlbumAlias()
    {
        var one = QqLyricsDecoder.Parse(Timed);
        var alias = QqLyricsDecoder.Parse(Timed.Replace("Test Album", "Another edition"));
        Assert.Equal(one.ContentHash, alias.ContentHash);
        var different = QqLyricsDecoder.Parse(Timed.Replace("(1000,1000)", "(1001,999)"));
        Assert.NotEqual(one.ContentHash, different.ContentHash);
        Assert.Equal(one.LineContentHash, different.LineContentHash);
    }

    [Fact]
    public void DocumentOwnsReadOnlyWordAndLineLists()
    {
        var result = QqLyricsDecoder.Parse(Timed);
        Assert.Throws<NotSupportedException>(() => ((IList<QqLyricLine>)result.Lines).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<QqLyricWord>)result.Lines[0].Words).Clear());
    }

    [Theory]
    [InlineData("[00:75.00]Bad")]
    [InlineData("[9999999999999,100]Bad")]
    [InlineData("[1000,1000]Outside(999,1)")]
    [InlineData("[1000,1000]Outside(2001,1)")]
    [InlineData("[1000,1000]Reverse(1500,100)Bad(1000,100)")]
    [InlineData("[offset:2]\n[offset:3]\n[00:01]Bad")]
    [InlineData("[ti:A]\n[ti:B]\n[00:01]Bad")]
    [InlineData("[00:1]Bad")]
    [InlineData("[offset:not-a-number]\n[00:01]Bad")]
    [InlineData("no timestamps")]
    [InlineData("[00:01]\n[00:02]")]
    [InlineData("[00:01]bad\0data")]
    public void InvalidDocumentsAreRejected(string text) => Assert.Throws<FormatException>(() => QqLyricsDecoder.Parse(text));

    [Theory]
    [InlineData("<!DOCTYPE x><Lyric_1 LyricType=\"1\" LyricContent=\"[100,200]x(100,200)\"/>")]
    [InlineData("<!ENTITY x SYSTEM \"file:///secret\"><Lyric_1 LyricType=\"1\" LyricContent=\"[100,200]x(100,200)\"/>")]
    [InlineData("<QrcInfos><Lyric_1 LyricType=\"1\" LyricContent=\"[100,200]x(100,200)")]
    public void ExternalEntitiesAndIncompleteXmlAreRejected(string text) => Assert.Throws<FormatException>(() => QqLyricsDecoder.Parse(text));

    [Fact]
    public void OversizeInputAndInflatedPayloadAreBounded()
    {
        Assert.Throws<InvalidDataException>(() => QqLyricsDecoder.Decode(new byte[QqLyricsDecoder.MaximumInputBytes + 1]));
        Assert.Throws<InvalidDataException>(() => QqLyricsDecoder.Decode(PcCache(new string('x', QqLyricsDecoder.MaximumDecodedBytes + 1))));
    }

    [Fact]
    public void ProtocolBudgetFailsWithoutReturningATruncatedSong()
    {
        var result = QqLyricsDecoder.Parse("[00:01]完整第一行\n[00:02]完整第二行");
        Assert.Throws<InvalidDataException>(() => result.ToLrc(15));
        Assert.Equal(2, QqLyricsDecoder.Parse(result.ToLrc()).LineCount);
    }

    [Fact]
    public void LargeLocalMaskCrossesThe32KiBBoundary()
    {
        var random = new Random(191);
        var rows = Enumerable.Range(0, 1000).Select(index =>
        {
            var data = new byte[96]; random.NextBytes(data);
            return $"[{index * 1000},900]{Convert.ToBase64String(data)}({index * 1000},900)";
        });
        var bytes = PcCache(Xml(string.Join('\n', rows)));
        Assert.True(bytes.Length > 0x8000);
        Assert.Equal(1000, QqLyricsDecoder.Decode(bytes).LineCount);
    }

    // Entirely synthetic QQ-format data; no song text or cached user content is stored in tests.
    private static byte[] PcCache(string text)
    {
        var encrypted = Encrypt(text);
        var unmasked = Encoding.UTF8.GetBytes("[offset:0]\n").Concat(encrypted).ToArray();
        return QqQmcMask.Transform(unmasked);
    }

    private static byte[] Encrypt(string text)
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        { zlib.Write(Encoding.UTF8.GetBytes(text)); }
        var bytes = compressed.ToArray(); Array.Resize(ref bytes, (bytes.Length + 7) / 8 * 8);
        var schedule = new byte[3][][];
        for (var index = 0; index < 3; index++) schedule[index] = Enumerable.Range(0, 16).Select(_ => new byte[6]).ToArray();
        QqDesHelper.TripleDESKeySetup(Encoding.ASCII.GetBytes("!@#)(*$%123ZXC!@!@#)(NHL"), schedule, QqDesHelper.ENCRYPT);
        var encrypted = new byte[bytes.Length]; var block = new byte[8];
        for (var offset = 0; offset < bytes.Length; offset += 8)
        {
            QqDesHelper.TripleDESCrypt(bytes[offset..(offset + 8)], block, schedule);
            block.CopyTo(encrypted, offset);
        }
        return encrypted;
    }
}
