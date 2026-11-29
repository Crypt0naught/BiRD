using System.Runtime.InteropServices;
using System.Text;

namespace BetterRemoteDesktop.Endpoint;

// Nest owns one serialized connection. SQL values always use bound parameters.
// Windows supplies this library; restrict loading to System32, never the cwd.
internal sealed class NestSqlite : IDisposable
{
    private static readonly byte[] EmptyUtf8 = [0];
    private nint database;
    internal NestSqlite(string path)
    {
        int status = Native.sqlite3_open_v2(path, out database, 2 | 4 | 0x10000, null);
        if (status != 0) { Dispose(); throw new IOException($"Cannot open Nest collaboration database ({status})."); }
        try
        {
            Check(Native.sqlite3_busy_timeout(database, 5000));
            Query("PRAGMA trusted_schema=OFF");
            Query("PRAGMA foreign_keys=ON");
            Query("PRAGMA secure_delete=ON");
        }
        catch { Dispose(); throw; }
    }

    internal List<string?[]> Query(string sql, params object?[] values)
    {
        Check(Native.sqlite3_prepare_v2(database, sql, -1, out var statement, 0));
        try
        {
            for (int i = 0; i < values.Length; i++)
            {
                int rc;
                switch (values[i])
                {
                    case null:
                        rc = Native.sqlite3_bind_null(statement, i + 1);
                        break;
                    case long number:
                        rc = Native.sqlite3_bind_int64(statement, i + 1, number);
                        break;
                    case int number:
                        rc = Native.sqlite3_bind_int64(statement, i + 1, number);
                        break;
                    default:
                        string text = Convert.ToString(values[i], System.Globalization.CultureInfo.InvariantCulture)!;
                        byte[] utf8 = Encoding.UTF8.GetBytes(text);
                        // SQLite treats a NULL pointer to sqlite3_bind_text as SQL NULL; supply a non-empty buffer with length 0 for "".
                        rc = Native.sqlite3_bind_text(statement, i + 1, utf8.Length == 0 ? EmptyUtf8 : utf8, utf8.Length, new nint(-1));
                        break;
                }
                Check(rc);
            }
            List<string?[]> rows = [];
            int step;
            while ((step = Native.sqlite3_step(statement)) == 100)
            {
                var row = new string?[Native.sqlite3_column_count(statement)];
                for (int i = 0; i < row.Length; i++) row[i] = Marshal.PtrToStringUTF8(Native.sqlite3_column_text(statement, i));
                rows.Add(row);
            }
            if (step != 101) Check(step);
            return rows;
        }
        finally { Native.sqlite3_finalize(statement); }
    }

    internal long Number(string sql, params object?[] values) => long.Parse(Query(sql, values)[0][0]!, System.Globalization.CultureInfo.InvariantCulture);
    internal T Transaction<T>(Func<T> action)
    {
        Query("BEGIN IMMEDIATE");
        try { T result = action(); Query("COMMIT"); return result; }
        catch
        {
            try { Query("ROLLBACK"); } catch { }
            throw;
        }
    }

    internal void Snapshot(string destination)
    {
        using var copy = new NestSqlite(destination);
        nint backup = Native.sqlite3_backup_init(copy.database, "main", database, "main");
        if (backup == 0) throw new IOException("Cannot snapshot Nest collaboration database.");
        int step;
        try { step = Native.sqlite3_backup_step(backup, -1); }
        finally { Native.sqlite3_backup_finish(backup); }
        if (step != 101) throw new IOException($"Cannot snapshot Nest collaboration database ({step}).");
    }

    private static void Check(int status)
    {
        // Do not include SQL, paths or message contents in service errors.
        if (status != 0) throw new IOException($"Nest collaboration database operation failed ({status}).");
    }
    public void Dispose()
    {
        if (database != 0) { Native.sqlite3_close_v2(database); database = 0; }
    }

    private static class Native
    {
        private const string Library = "winsqlite3.dll";
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint db, int flags, [MarshalAs(UnmanagedType.LPUTF8Str)] string? vfs);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_close_v2(nint db);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_busy_timeout(nint db, int milliseconds);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_prepare_v2(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out nint statement, nint tail);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_bind_text(nint statement, int index, byte[] value, int length, nint destructor);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_bind_int64(nint statement, int index, long value);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_bind_null(nint statement, int index);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_step(nint statement);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_column_count(nint statement);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern nint sqlite3_column_text(nint statement, int index);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_finalize(nint statement);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern nint sqlite3_backup_init(nint destination, [MarshalAs(UnmanagedType.LPUTF8Str)] string destinationName, nint source, [MarshalAs(UnmanagedType.LPUTF8Str)] string sourceName);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_backup_step(nint backup, int pages);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_backup_finish(nint backup);
    }
}
