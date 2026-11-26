using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using MiPlay.Desktop.Services;

namespace MiPlay.Windows;

internal static class Program
{
    internal static string? ValidationReport { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Contains("--self-check")) { DesktopSelfCheck.Run(); return; }
        var validation = Array.IndexOf(args, "--validation-report");
        if (validation >= 0)
        {
            if (validation + 1 >= args.Length) { Environment.ExitCode = 2; return; }
            ValidationReport = Path.GetFullPath(args[validation + 1]);
        }
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(parameters =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
    }
}
