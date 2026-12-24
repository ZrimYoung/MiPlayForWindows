using Microsoft.UI.Xaml;

namespace MiPlay.Windows;

public sealed partial class SettingsWindow
{
    private readonly DispatcherTimer standardGainSave = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private bool updatingStandardGain;

    private void InitializeStandardGain()
    {
        RefreshStandardGain();
        StandardGainError.Message = App.StandardGainWarning;
        StandardGainError.IsOpen = application.StandardGainPending;
        StandardGainToggle.Toggled += (_, _) => ChangeStandardGain(
            application.StandardGain with { Enabled = StandardGainToggle.IsOn });
        StandardGainSlider.ValueChanged += (_, args) => ChangeStandardGain(
            application.StandardGain with { Decibels = StandardGainPreferences.Normalize(args.NewValue) });
        ResetStandardGain.Click += (_, _) => ChangeStandardGain(new());
        standardGainSave.Tick += (_, _) =>
        {
            standardGainSave.Stop();
            application.SaveStandardGain(closing: false);
            StandardGainError.IsOpen = application.StandardGainPending;
        };
        Closed += (_, _) =>
        {
            standardGainSave.Stop();
            application.SaveStandardGain(closing: true);
        };
    }

    private void ChangeStandardGain(StandardGainPreferences next)
    {
        if (updatingStandardGain) return;
        application.ApplyStandardGain(next);
        RefreshStandardGain();
        standardGainSave.Stop();
        if (application.StandardGainPending) standardGainSave.Start();
    }

    private void RefreshStandardGain()
    {
        updatingStandardGain = true;
        try
        {
            var settings = application.StandardGain;
            StandardGainToggle.IsOn = settings.Enabled;
            StandardGainSlider.IsEnabled = settings.Enabled;
            StandardGainSlider.Value = settings.Decibels;
            StandardGainValue.Text = $"{settings.EffectiveDecibels:0.#} dB";
        }
        finally { updatingStandardGain = false; }
    }
}
