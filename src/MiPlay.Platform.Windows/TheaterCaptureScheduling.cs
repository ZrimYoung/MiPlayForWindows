using System.Runtime.InteropServices;

namespace MiPlay.Platform.Windows;

/// <summary>Enter and dispose on the same synchronous capture thread. MMCSS is optional.</summary>
internal static class TheaterCaptureScheduling
{
    internal delegate nint Register(string taskName, ref uint taskIndex);

    internal static IDisposable Enter() => Enter(AvSetMmThreadCharacteristicsW, AvRevertMmThreadCharacteristics);

    internal static IDisposable Enter(Register register, Func<nint, bool> revert)
    {
        uint taskIndex = 0;
        nint handle = 0;
        try { handle = register("Audio", ref taskIndex); }
        catch (Exception error) when (Unavailable(error)) { }
        return new Registration(handle, revert);
    }

    private static bool Unavailable(Exception error) =>
        error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    private sealed class Registration(nint handle, Func<nint, bool> revert) : IDisposable
    {
        private nint current = handle;

        public void Dispose()
        {
            var task = Interlocked.Exchange(ref current, 0);
            if (task == 0) return;
            try { _ = revert(task); }
            catch (Exception error) when (Unavailable(error)) { }
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("avrt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("avrt.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(nint handle);
}
