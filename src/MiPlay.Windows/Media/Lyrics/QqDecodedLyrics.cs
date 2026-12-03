using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MiPlay.Windows.Media.Lyrics;

internal sealed record QqLyricWord(int StartMilliseconds, int EndMilliseconds, string Text);
internal sealed record QqLyricLine(int StartMilliseconds, int? EndMilliseconds, string Text,
    IReadOnlyList<QqLyricWord> Words);

/// <summary>One bounded decoded lyric document. All exposed times already include its offset.</summary>
internal sealed class QqDecodedLyrics
{
    public string Title { get; }
    public string Artist { get; }
    public string Album { get; }
    public int OffsetMilliseconds { get; }
    public IReadOnlyList<QqLyricLine> Lines { get; }
    public int LineCount => Lines.Count;
    public int WordCount { get; }
    public int LastTimestampMilliseconds { get; }
    // Includes word times and line ends; metadata is excluded so aliases cannot hide content conflicts.
    public string ContentHash { get; }
    // Useful only for comparing formats that do not preserve QRC's word/end times.
    public string LineContentHash { get; }

    internal QqDecodedLyrics(string title, string artist, string album, int offset,
        IEnumerable<QqLyricLine> lines)
    {
        Title = title; Artist = artist; Album = album; OffsetMilliseconds = offset;
        Lines = Array.AsReadOnly(lines.Select(line => line with
        { Words = Array.AsReadOnly(line.Words.ToArray()) }).ToArray());
        WordCount = Lines.Sum(line => line.Words.Count);
        LastTimestampMilliseconds = Lines.Count == 0 ? 0 : Lines.Max(line => Math.Max(
            line.EndMilliseconds ?? line.StartMilliseconds,
            line.Words.Count == 0 ? 0 : line.Words.Max(word => word.EndMilliseconds)));
        ContentHash = Hash(includeWords: true);
        LineContentHash = Hash(includeWords: false);
    }

    /// <summary>Preserves complete lines and millisecond timing. Never truncates a song to fit the protocol.</summary>
    public string ToLrc(int maxUtf8Bytes = 16 * 1024)
    {
        if (maxUtf8Bytes is < 1 or > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maxUtf8Bytes));
        var result = new StringBuilder();
        var bytes = 0;
        foreach (var line in Lines)
        {
            var milliseconds = line.StartMilliseconds;
            var row = string.Create(CultureInfo.InvariantCulture,
                $"[{milliseconds / 60000:00}:{milliseconds / 1000 % 60:00}.{milliseconds % 1000:000}]{line.Text}\n");
            bytes = checked(bytes + Encoding.UTF8.GetByteCount(row));
            if (bytes > maxUtf8Bytes) throw new InvalidDataException("歌词超过投送大小限制。");
            result.Append(row);
        }
        return result.ToString();
    }

    private string Hash(bool includeWords)
    {
        using var data = new MemoryStream();
        using (var writer = new BinaryWriter(data, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Lines.Count);
            foreach (var line in Lines)
            {
                writer.Write(line.StartMilliseconds); writer.Write(line.Text);
                if (!includeWords) continue;
                writer.Write(line.EndMilliseconds ?? -1); writer.Write(line.Words.Count);
                foreach (var word in line.Words)
                { writer.Write(word.StartMilliseconds); writer.Write(word.EndMilliseconds); writer.Write(word.Text); }
            }
        }
        return Convert.ToHexString(SHA256.HashData(data.ToArray()));
    }
}
