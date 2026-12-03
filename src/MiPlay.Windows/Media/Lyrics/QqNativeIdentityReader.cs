using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MiPlay.Windows.Media.Lyrics;

/// <summary>
/// Optional external read-only compatibility probe for the native x86 QQ client.
/// Never injects code, writes memory, follows account structures, or searches the
/// process address space. The only remote reads are one disk-verified code pattern
/// and the known current-song structure plus its three bounded UTF-8 fields.
/// </summary>
internal sealed class QqNativeIdentityReader : IQqCurrentSongIdentitySource
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly QqNativeIdentityLayoutCache layouts = new();
    internal QqNativeIdentityDiagnostics Diagnostics { get; private set; } = new();

    public async Task<QqIdentityReadResult> ReadAsync(QqLyricsTrack track, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!track.IsQq) return new(Status: "当前音源不是 QQ 音乐");
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await Task.Run(() => Read(track, cancellationToken), cancellationToken).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private QqIdentityReadResult Read(QqLyricsTrack track, CancellationToken token)
    {
        Diagnostics = new();
        try
        {
            token.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
                return new(Status: "当前系统不支持 QQ 只读播放状态");
            using var currentIdentity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            if (currentIdentity.User is not { } user) return new(Status: "无法核对 QQ 进程所属用户");
            var sid = new byte[user.BinaryLength];
            user.GetBinaryForm(sid, 0);
            var processes = Process.GetProcessesByName("QQMusic");
            ProcessIdentity? selected = null;
            int[] originalPids;
            try
            {
                originalPids = processes.Select(process => process.Id).Order().ToArray();
                if (processes.Length == 0) return new(Status: "未发现 QQ 音乐进程");
                if (processes.Length > 16) return new(Status: "QQ 音乐实例状态不明确，未读取歌曲编号");
                foreach (var process in processes)
                {
                    token.ThrowIfCancellationRequested();
                    using var handle = Native.OpenProcess(Native.QueryLimited, false, (uint)process.Id);
                    if (handle.IsInvalid || !Native.TryUser(handle, sid, out var sameUser))
                        return new(Status: "无法核对 QQ 进程所属用户，未读取歌曲编号");
                    if (!sameUser) continue;
                    if (selected is not null) return new(Status: "检测到多个 QQ 音乐实例，未读取歌曲编号");
                    if (!Native.TryIdentity(handle, process.Id, out selected))
                        return new(Status: "QQ 进程状态正在变化，未读取歌曲编号");
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
            if (selected is null) return new(Status: "未发现当前用户的 QQ 音乐进程");
            Diagnostics = Diagnostics with { ProcessId = selected.Pid, ProcessStartUtcTicks = selected.StartTicks };
            // Only VM_READ and QUERY_LIMITED_INFORMATION. No ALL_ACCESS, write,
            // operation, thread creation, debugging, or privilege adjustment.
            using var reader = Native.OpenProcess(Native.VmRead | Native.QueryLimited, false, (uint)selected.Pid);
            if (reader.IsInvalid || !Native.TryIdentity(reader, selected.Pid, out var before) || selected != before ||
                !Native.TryUser(reader, sid, out var same) || !same)
                return new(Status: "QQ 进程状态正在变化，未读取歌曲编号");
            if (!Native.TryModule(selected.Pid, out var module) || module is null)
                return new(Status: "无法核对 QQ 播放模块，未读取歌曲编号");
            var directory = Path.GetDirectoryName(selected.Executable)!;
            var dll = Path.GetFullPath(Path.Combine(directory, "QQMusic.dll"));
            if (!string.Equals(dll, Path.GetFullPath(module.Path), StringComparison.OrdinalIgnoreCase))
                return new(Status: "QQ 播放模块不属于当前安装目录，未读取歌曲编号");
            var file = new FileInfo(dll);
            if (file.Length is <= 0 or > QqNativeIdentityLayout.MaximumImageBytes || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return new(Status: "QQ 播放模块格式尚不支持");
            var version = FileVersionInfo.GetVersionInfo(dll).FileVersion ?? "";
            var key = new QqNativeIdentityLayoutKey(selected.Pid, selected.StartTicks, dll, file.Length, file.LastWriteTimeUtc.Ticks, version);
            Diagnostics = Diagnostics with { DllVersion = version, DllBytes = file.Length };
            var active = layouts.Get(key, () =>
            {
                var bytes = ReadImage(dll, file.Length, token);
                Diagnostics = Diagnostics with { LayoutImageBytesRead = bytes.LongLength };
                return bytes;
            });
            var after = new FileInfo(dll);
            if (after.Length != key.Length || after.LastWriteTimeUtc.Ticks != key.ModifiedTicks)
            {
                layouts.Clear();
                return new(Status: "QQ 播放模块正在更新，未读取歌曲编号");
            }
            Diagnostics = Diagnostics with { DllSha256 = active.Sha256, DiskLayoutSupported = active.Layout is not null };
            // Cache unsupported disk layouts too. Repeating metadata refreshes
            // must not re-read/re-scan the same DLL until the process or file
            // revision changes; runtime bytes are never negatively inferred.
            if (active.Layout is null) return new(Status: "当前 QQ 版本的播放结构尚未支持");
            if (module.Bytes != active.Layout.ImageSize || module.Base < 0x10000 ||
                module.Base + module.Bytes > (ulong)uint.MaxValue + 1)
                return new(Status: "QQ 播放模块布局不一致，未读取歌曲编号");
            byte[]? ReadMemory(ulong address, int count)
            {
                token.ThrowIfCancellationRequested();
                if (count is <= 0 or > QqNativeIdentitySnapshot.MaximumTextBytes + 1 || address < 0x10000 ||
                    address + (ulong)count > (ulong)uint.MaxValue + 1) return null;
                var buffer = new byte[count];
                if (!Native.ReadProcessMemory(reader, (nint)address, buffer, (nuint)count, out var read) || read != (nuint)count) return null;
                Diagnostics = Diagnostics with { MemoryBytesRead = Diagnostics.MemoryBytesRead + count };
                return buffer;
            }
            var codeAddress = module.Base + active.Layout.CodeRva;
            var code = ReadMemory(codeAddress, active.Layout.Code.Length);
            if (code is null || !active.Layout.ValidateRuntimeCode(code, module.Base))
                return new(Status: "QQ 运行模块与磁盘版本不一致，未读取歌曲编号");
            Diagnostics = Diagnostics with { RuntimeCodeMatched = true };
            if (!QqNativeIdentitySnapshot.TryReadStable(ReadMemory, module.Base + active.Layout.StructureRva, out var snapshot,
                (id, duration, progress, state) => Diagnostics = Diagnostics with
                { NativeSongId = id, NativeDurationMilliseconds = duration, NativeProgressMilliseconds = progress, NativePlaybackState = state }) || snapshot is null)
                return new(Status: Diagnostics.NativeSongId is > 0 && Diagnostics.NativeDurationMilliseconds == 0
                    ? "QQ 当前曲目尚未提供时长，等待播放信息"
                    : "QQ 当前播放状态不完整或正在切歌，未读取歌曲编号");
            Diagnostics = Diagnostics with { StableSnapshot = true };
            var candidate = VerifySnapshot(snapshot, track, selected.Pid, selected.StartTicks);
            if (candidate.Identity is null) return candidate;
            Diagnostics = Diagnostics with { MetadataMatched = true };
            code = ReadMemory(codeAddress, active.Layout.Code.Length);
            if (code is null || !active.Layout.ValidateRuntimeCode(code, module.Base) ||
                !Native.TryIdentity(reader, selected.Pid, out var final) || selected != final ||
                !SameProcesses(originalPids)) return new(Status: "QQ 进程状态正在变化，未读取歌曲编号");
            token.ThrowIfCancellationRequested();
            return candidate;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or
            InvalidOperationException or ArgumentException or OverflowException or System.Security.SecurityException)
        {
            layouts.Clear();
            return new(Status: "QQ 当前歌曲编号暂不可读取");
        }
    }

    internal static QqIdentityReadResult VerifySnapshot(QqNativeIdentitySnapshot snapshot,
        QqLyricsTrack track, int processId, long processStartUtcTicks) => !snapshot.Matches(track)
        ? new(Status: "QQ 原生曲目信息与系统媒体信息不一致，未读取歌曲编号", CurrentTrackMismatch: true)
        : new(new(snapshot.SongId.ToString(CultureInfo.InvariantCulture), snapshot.Title, snapshot.Artist,
            snapshot.Album, snapshot.DurationMilliseconds / 1000.0, processId, processStartUtcTicks),
            "已只读获取并核对 QQ 当前歌曲编号");

    private static byte[] ReadImage(string path, long expectedLength, CancellationToken token)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        if (stream.Length != expectedLength || stream.Length > QqNativeIdentityLayout.MaximumImageBytes)
            throw new InvalidDataException();
        var bytes = new byte[(int)stream.Length];
        var offset = 0;
        while (offset < bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            var count = stream.Read(bytes, offset, Math.Min(64 * 1024, bytes.Length - offset));
            if (count == 0) throw new EndOfStreamException();
            offset += count;
        }
        return bytes;
    }

    private static bool SameProcesses(int[] expected)
    {
        var current = Process.GetProcessesByName("QQMusic");
        try { return expected.SequenceEqual(current.Select(process => process.Id).Order()); }
        finally { foreach (var process in current) process.Dispose(); }
    }

    private sealed record ProcessIdentity(int Pid, long StartTicks, string Executable);
    private sealed record ModuleIdentity(string Path, ulong Base, uint Bytes);

    private static class Native
    {
        internal const uint QueryLimited = 0x1000, VmRead = 0x0010;
        internal static bool TryIdentity(SafeProcessHandle handle, int pid, out ProcessIdentity? result)
        {
            result = null;
            var path = new StringBuilder(32768); var size = (uint)path.Capacity;
            if (!QueryFullProcessImageName(handle, 0, path, ref size) ||
                !GetProcessTimes(handle, out var creation, out _, out _, out _)) return false;
            var executable = Path.GetFullPath(path.ToString());
            if (!Path.GetFileName(executable).Equals("QQMusic.exe", StringComparison.OrdinalIgnoreCase)) return false;
            result = new(pid, DateTime.FromFileTimeUtc(creation).Ticks, executable);
            return true;
        }

        internal static bool TryUser(SafeProcessHandle process, byte[] expectedSid, out bool same)
        {
            same = false;
            if (!OpenProcessToken(process, 8, out var token)) return false;
            using (token)
            {
                _ = GetTokenInformation(token, 1, 0, 0, out var required);
                if (required is <= 0 or > 4096) return false;
                var buffer = Marshal.AllocHGlobal(required);
                try
                {
                    if (!GetTokenInformation(token, 1, buffer, required, out _)) return false;
                    var sid = Marshal.ReadIntPtr(buffer);
                    if (sid < buffer || sid >= buffer + required || !IsValidSid(sid)) return false;
                    var length = GetLengthSid(sid);
                    if (length is 0 or > 68 || (ulong)(sid - buffer) + length > (ulong)required) return false;
                    var bytes = new byte[length];
                    Marshal.Copy(sid, bytes, 0, (int)length);
                    same = bytes.AsSpan().SequenceEqual(expectedSid);
                    return true;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }

        internal static bool TryModule(int pid, out ModuleIdentity? result)
        {
            result = null;
            using var snapshot = CreateToolhelp32Snapshot(0x18, (uint)pid); // MODULE | MODULE32
            if (snapshot.IsInvalid) return false;
            var entry = new ModuleEntry { Size = (uint)Marshal.SizeOf<ModuleEntry>() };
            if (!Module32First(snapshot, ref entry)) return false;
            var count = 0;
            do
            {
                if (++count > 1024) return false;
                if (entry.Module.Equals("QQMusic.dll", StringComparison.OrdinalIgnoreCase))
                {
                    if (result is not null) return false;
                    result = new(entry.Path, (ulong)entry.Base, entry.Bytes);
                }
                entry.Size = (uint)Marshal.SizeOf<ModuleEntry>();
            } while (Module32Next(snapshot, ref entry));
            return Marshal.GetLastWin32Error() == 18 && result is not null; // NO_MORE_FILES
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ModuleEntry
        {
            internal uint Size, ModuleId, ProcessId, GlobalUsage, ProcessUsage;
            internal nint Base;
            internal uint Bytes;
            internal nint ModuleHandle;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Module;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Path;
        }
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool ReadProcessMemory(SafeProcessHandle process, nint address, [Out] byte[] data, nuint size, out nuint read);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref uint size);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
        [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeFileHandle token);
        [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetTokenInformation(SafeFileHandle token, int information, nint buffer, int length, out int required);
        [DllImport("advapi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsValidSid(nint sid);
        [DllImport("advapi32.dll")] private static extern uint GetLengthSid(nint sid);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", EntryPoint = "Module32FirstW", SetLastError = true, CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Module32First(SafeFileHandle snapshot, ref ModuleEntry entry);
        [DllImport("kernel32.dll", EntryPoint = "Module32NextW", SetLastError = true, CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Module32Next(SafeFileHandle snapshot, ref ModuleEntry entry);
    }
}

internal sealed record QqNativeIdentityDiagnostics(int ProcessId = 0, long ProcessStartUtcTicks = 0,
    string DllVersion = "", long DllBytes = 0, string DllSha256 = "", bool DiskLayoutSupported = false,
    bool RuntimeCodeMatched = false, bool StableSnapshot = false, bool MetadataMatched = false,
    int MemoryBytesRead = 0, long LayoutImageBytesRead = 0, uint? NativeSongId = null,
    uint? NativeDurationMilliseconds = null, uint? NativeProgressMilliseconds = null, uint? NativePlaybackState = null);
