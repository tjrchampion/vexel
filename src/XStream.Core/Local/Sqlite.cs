using System.Runtime.InteropServices;
using System.Text;

namespace XStream.Core.Local;

/// <summary>
/// Reads other launchers' SQLite files with the SQLite the system already has (Windows' winsqlite3, macOS's, the
/// distribution's). Always read-only; no file of theirs is ever changed.
/// </summary>
public sealed unsafe class Sqlite : IDisposable
{
    private const string Lib = "vexel-sqlite";
    [DllImport(Lib)] private static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Lib)] private static extern int sqlite3_close(IntPtr db);
    [DllImport(Lib)] private static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Lib)] private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int length, out IntPtr stmt, IntPtr tail);
    [DllImport(Lib)] private static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Lib)] private static extern int sqlite3_column_count(IntPtr stmt);
    [DllImport(Lib)] private static extern byte* sqlite3_column_text(IntPtr stmt, int column);
    [DllImport(Lib)] private static extern int sqlite3_column_bytes(IntPtr stmt, int column);
    [DllImport(Lib)] private static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport(Lib)] private static extern byte* sqlite3_errmsg(IntPtr db);

    /// <summary>Which library that is, here (the assembly's one resolver asks: see NativeLibs).</summary>
    internal static IntPtr Resolve(string name)
    {
        if (name != Lib) return IntPtr.Zero;
        string[] names = OperatingSystem.IsWindows() ? ["winsqlite3.dll"] : OperatingSystem.IsMacOS() ? ["/usr/lib/libsqlite3.dylib"] : ["libsqlite3.so.0", "libsqlite3.so"];
        foreach (var n in names) if (NativeLibrary.TryLoad(n, out var h)) return h;
        return IntPtr.Zero;
    }

    static Sqlite() => Native.NativeLibs.Ensure();

    private IntPtr _db;

    public Sqlite(string file)
    {
        if (sqlite3_open_v2(Z(file), out _db, 1, IntPtr.Zero) != 0) // SQLITE_OPEN_READONLY
        {
            string why = Error();
            Dispose();
            throw new IOException(why);
        }
        sqlite3_busy_timeout(_db, 1500);
    }

    /// <summary>Each row's columns as text (null: NULL).</summary>
    public List<string?[]> Query(string sql)
    {
        if (sqlite3_prepare_v2(_db, Z(sql), -1, out var st, IntPtr.Zero) != 0) throw new IOException(Error());
        var rows = new List<string?[]>();
        try
        {
            int rc;
            while ((rc = sqlite3_step(st)) == 100) // SQLITE_ROW
            {
                var row = new string?[sqlite3_column_count(st)];
                for (int i = 0; i < row.Length; i++)
                    if (sqlite3_column_text(st, i) is var p && p != null) row[i] = Encoding.UTF8.GetString(p, sqlite3_column_bytes(st, i));
                rows.Add(row);
            }
            if (rc != 101) throw new IOException(Error()); // SQLITE_DONE
        }
        finally { sqlite3_finalize(st); }
        return rows;
    }

    private string Error() => _db == IntPtr.Zero ? "no database" : Marshal.PtrToStringUTF8((IntPtr)sqlite3_errmsg(_db)) ?? "error";
    private static byte[] Z(string s) => Encoding.UTF8.GetBytes(s + "\0");
    public void Dispose() { if (_db != IntPtr.Zero) sqlite3_close(_db); _db = IntPtr.Zero; }
}
