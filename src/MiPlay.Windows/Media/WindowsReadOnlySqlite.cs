using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MiPlay.Windows.Media;

/// <summary>Windows' SQLite, read-only/query-only. No request objects, headers or account tables are queried.</summary>
internal sealed class WindowsReadOnlySqlite : IDisposable
{
    private const string Library = "winsqlite3.dll";
    private nint database;
    private readonly ProgressCallback progress;
    private readonly Stopwatch deadline = Stopwatch.StartNew();
    internal WindowsReadOnlySqlite(string path, CancellationToken token)
    {
        progress = _ => token.IsCancellationRequested || deadline.ElapsedMilliseconds > 250 ? 1 : 0;
        if (sqlite3_open_v2(path, out database, 1 | 0x8000, 0) != 0)
        { Dispose(); throw new IOException("The artwork cache could not be opened read-only."); }
        sqlite3_busy_timeout(database, 50);
        sqlite3_progress_handler(database, 1000, progress, 0);
        var code = sqlite3_exec(database, "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF;", 0, 0, out var error);
        if (error != 0) sqlite3_free(error);
        if (code != 0) { Dispose(); throw new IOException("The artwork cache does not support read-only queries."); }
    }

    internal IReadOnlyList<ArtworkCacheRow> ArtworkRows(int maximumRows, CancellationToken token)
    {
        if (maximumRows < 0) throw new InvalidDataException("Artwork candidate limit reached.");
        if (maximumRows == 0) return [];
        using var query = Prepare("""
            SELECT c.artwork_id,c.size_kind,c.extension,c.width,c.height,c.status,s.location_type,s.location
            FROM cache_items c JOIN artwork_source s ON c.artwork_id=s.artwork_id
            WHERE c.status=1 ORDER BY c.rowid DESC LIMIT
            """ + " " + Math.Min(maximumRows, 128).ToString(System.Globalization.CultureInfo.InvariantCulture));
        var result = new List<ArtworkCacheRow>();
        while (query.Step())
        {
            token.ThrowIfCancellationRequested();
            if (result.Count == maximumRows) throw new InvalidDataException("Too many artwork candidates.");
            result.Add(new(query.Text(0, 64), query.Int64(1), query.Text(2, 16), query.Int64(3),
                query.Int64(4), query.Int64(5), query.Int64(6), query.Text(7, 4096)));
        }
        return result;
    }

    private Statement Prepare(string sql)
    {
        if (sqlite3_prepare_v2(database, sql, -1, out var statement, 0) != 0)
        {
            if (statement != 0) sqlite3_finalize(statement);
            throw new InvalidDataException("Unrecognized or unavailable artwork-cache schema.");
        }
        return new(statement);
    }

    public void Dispose()
    {
        if (database == 0) return;
        sqlite3_progress_handler(database, 0, null, 0);
        sqlite3_close_v2(database); database = 0;
        GC.KeepAlive(progress);
    }

    private sealed class Statement(nint value) : IDisposable
    {
        internal bool Step() => sqlite3_step(value) switch
        {
            100 => true, 101 => false,
            _ => throw new IOException("The artwork cache is busy, changed, or unavailable.")
        };
        internal long Int64(int column) => sqlite3_column_int64(value, column);
        internal string Text(int column, int maximumBytes)
        {
            var bytes = sqlite3_column_bytes(value, column);
            if (bytes is < 0 || bytes > maximumBytes) throw new InvalidDataException("Artwork-cache field exceeds its limit.");
            var pointer = sqlite3_column_text(value, column);
            return pointer == 0 ? "" : Marshal.PtrToStringUTF8(pointer, bytes) ?? "";
        }
        public void Dispose() => sqlite3_finalize(value);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ProgressCallback(nint context);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out nint database, int flags, nint vfs);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close_v2(nint database);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_busy_timeout(nint database, int milliseconds);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void sqlite3_progress_handler(nint database, int instructions, ProgressCallback? callback, nint context);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_exec(nint database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, nint callback, nint context, out nint error);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void sqlite3_free(nint value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(nint database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out nint statement, nint tail);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_step(nint statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_finalize(nint statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern long sqlite3_column_int64(nint statement, int column);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern nint sqlite3_column_text(nint statement, int column);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_bytes(nint statement, int column);
}

internal sealed record ArtworkCacheRow(string ArtworkId, long SizeKind, string Extension, long Width, long Height,
    long Status, long LocationType, string Location);
