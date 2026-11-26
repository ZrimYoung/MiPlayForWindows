using System.Globalization;
using System.Net;

namespace MiPlay.Windows.Browser;

internal sealed record BrowserAudioOffer(string Sdp, string Mid, byte PayloadType)
{
    public static BrowserAudioOffer Parse(string sdp, IPAddress client)
    {
        var fields = sdp.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Any(line => line.Any(char.IsControl))) throw new FormatException("浏览器 SDP 格式无效。");
        var media = fields.Where(line => line.StartsWith("m=", StringComparison.Ordinal)).ToArray();
        if (media.Length != 1 || !media[0].StartsWith("m=audio ", StringComparison.Ordinal) ||
            !fields.Contains("a=recvonly", StringComparer.Ordinal))
            throw new FormatException("浏览器未提供接收音频轨道。");

        var mids = fields.Where(line => line.StartsWith("a=mid:", StringComparison.Ordinal)).ToArray();
        var mid = mids.Length == 1 ? mids[0][6..] : "";
        if (mid.Length is 0 or > 32 || mid.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new FormatException("浏览器音频轨道标识无效。");

        var codec = fields.FirstOrDefault(line => line.StartsWith("a=rtpmap:", StringComparison.Ordinal) &&
            line.EndsWith(" opus/48000/2", StringComparison.OrdinalIgnoreCase));
        if (codec is null || !byte.TryParse(codec.AsSpan(9, codec.IndexOf(' ') - 9), NumberStyles.None,
                CultureInfo.InvariantCulture, out var payload) || payload is < 96 or > 127)
            throw new FormatException("浏览器不支持立体声 Opus。");

        var sanitized = new List<string>(fields.Length);
        foreach (var field in fields)
        {
            if (!field.StartsWith("a=candidate:", StringComparison.Ordinal)) sanitized.Add(field);
            else if (LocalCandidate(field, client) is { } candidate) sanitized.Add(candidate);
        }
        return new(string.Join("\r\n", sanitized) + "\r\n", mid, payload);
    }

    private static string? LocalCandidate(string line, IPAddress client)
    {
        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 8 || tokens[1] != "1" || !tokens[2].Equals("udp", StringComparison.OrdinalIgnoreCase) ||
            !tokens[6].Equals("typ", StringComparison.Ordinal) || !tokens[7].Equals("host", StringComparison.Ordinal)) return null;

        // Privacy-preserving browser host candidates have ephemeral .local names. Use the
        // authenticated signal socket's address and let ICE confirm reachability and credentials.
        if (tokens[4].EndsWith(".local", StringComparison.OrdinalIgnoreCase)) tokens[4] = client.ToString();
        else if (!IPAddress.TryParse(tokens[4], out var address) || !address.Equals(client)) return null;
        return string.Join(' ', tokens);
    }
}
