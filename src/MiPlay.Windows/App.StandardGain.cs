using System.Text.Json;

namespace MiPlay.Windows;

internal sealed record StandardGainPreferences(bool Enabled = true, double Decibels = -4)
{
    private const string FileName = "windows-standard-gain.json";
    internal double EffectiveDecibels => Enabled ? Decibels : 0;

    internal static double Normalize(double value) => double.IsFinite(value)
        ? Math.Round(Math.Clamp(value, -12d, 0d) * 2, MidpointRounding.AwayFromZero) / 2
        : -4;

    internal static StandardGainPreferences Load(string directory)
    {
        try
        {
            var value = JsonSerializer.Deserialize<StandardGainPreferences>(
                File.ReadAllText(Path.Combine(directory, FileName)));
            if (value is not null) return value with { Decibels = Normalize(value.Decibels) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    internal void Save(string directory)
    {
        var path = Path.Combine(directory, FileName);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}

public partial class App
{
    internal StandardGainPreferences StandardGain { get; private set; } = new();
    internal bool StandardGainPending { get; private set; }
    internal const string StandardGainWarning = "普通投放音量补偿已在本次运行生效，但未能保存。请检查设置目录的写入权限后重试。";

    internal void ApplyStandardGain(StandardGainPreferences next)
    {
        if (StandardGain == next) return;
        var previous = StandardGain.EffectiveDecibels;
        StandardGain = next;
        StandardGainPending = true;
        if (previous != next.EffectiveDecibels)
            theaterWindow?.SetStandardGain(next.EffectiveDecibels);
    }

    internal void SaveStandardGain(bool closing)
    {
        if (!StandardGainPending) return;
        try
        {
            StandardGain.Save(store!.DirectoryPath);
            StandardGainPending = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            store?.Log("standard-gain", ex.Message);
            if (closing && !IsExiting) window?.ShowNotice(StandardGainWarning);
        }
    }
}
