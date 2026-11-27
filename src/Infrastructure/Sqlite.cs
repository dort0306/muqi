using System.Runtime.InteropServices;

namespace Muqi.Infrastructure;

internal sealed class Sqlite : IDisposable
{
    private const string Dll = "winsqlite3.dll";
    private readonly nint handle;

    public Sqlite(string path)
    {
        int result = Open(path, out handle, 2 | 4 | 0x10000, 0);
        if (result != 0)
        {
            var error = Error();
            Close(handle);
            throw error;
        }
    }

    public void Execute(string sql, params object?[] args) => Query(sql, _ => 0, args);

    public List<T> Query<T>(string sql, Func<Row, T> convert, params object?[] args)
    {
        Check(Prepare(handle, sql, -1, out var statement, 0));
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                int index = i + 1;
                Check(args[i] switch
                {
                    null => BindNull(statement, index),
                    string value => BindText(statement, index, value, -1, -1),
                    bool value => BindInt(statement, index, value ? 1 : 0),
                    int value => BindInt(statement, index, value),
                    long value => BindInt(statement, index, value),
                    _ => throw new ArgumentException("Unsupported SQLite parameter.")
                });
            }
            List<T> results = [];
            var row = new Row(statement);
            int code;
            while ((code = Step(statement)) == 100) results.Add(convert(row));
            if (code != 101) Check(code);
            return results;
        }
        finally { Finalize(statement); }
    }

    public void Transaction(Action action)
    {
        Execute("BEGIN IMMEDIATE");
        try { action(); Execute("COMMIT"); }
        catch { Execute("ROLLBACK"); throw; }
    }

    public void BackupTo(string path)
    {
        using var destination = new Sqlite(path);
        nint backup = BackupInit(destination.handle, "main", handle, "main");
        if (backup == 0) throw destination.Error();
        int result;
        try { result = BackupStep(backup, -1); }
        finally { BackupFinish(backup); }
        if (result != 101) throw destination.Error();
    }

    private IOException Error() => new("SQLite " + Marshal.PtrToStringUTF8(ErrorMessage(handle)));
    private void Check(int code) { if (code != 0) throw Error(); }
    public void Dispose() => Close(handle);

    internal readonly struct Row(nint statement)
    {
        public long Number(int index) => ColumnInt(statement, index);
        public string? Text(int index) => Marshal.PtrToStringUTF8(ColumnText(statement, index));
    }

    [DllImport(Dll, EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint db, int flags, nint vfs);
    [DllImport(Dll, EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Close(nint db);
    [DllImport(Dll, EntryPoint = "sqlite3_errmsg", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint ErrorMessage(nint db);
    [DllImport(Dll, EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Prepare(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int size, out nint stmt, nint tail);
    [DllImport(Dll, EntryPoint = "sqlite3_bind_text", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindText(nint stmt, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int bytes, nint cleanup);
    [DllImport(Dll, EntryPoint = "sqlite3_bind_int64", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindInt(nint stmt, int index, long value);
    [DllImport(Dll, EntryPoint = "sqlite3_bind_null", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindNull(nint stmt, int index);
    [DllImport(Dll, EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Step(nint stmt);
    [DllImport(Dll, EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Finalize(nint stmt);
    [DllImport(Dll, EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint ColumnText(nint stmt, int index);
    [DllImport(Dll, EntryPoint = "sqlite3_column_int64", CallingConvention = CallingConvention.Cdecl)]
    private static extern long ColumnInt(nint stmt, int index);
    [DllImport(Dll, EntryPoint = "sqlite3_backup_init", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint BackupInit(nint destination, string destName, nint source, string srcName);
    [DllImport(Dll, EntryPoint = "sqlite3_backup_step", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BackupStep(nint backup, int pages);
    [DllImport(Dll, EntryPoint = "sqlite3_backup_finish", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BackupFinish(nint backup);
}

