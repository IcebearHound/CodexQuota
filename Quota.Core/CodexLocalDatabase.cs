using System.Runtime.InteropServices;

namespace Quota.Core;

internal sealed class CodexDatabaseException(int code) : IOException($"Codex local database returned SQLite status {code}.")
{
    public int Code { get; } = code;
}

internal sealed class CodexLocalDatabase : IDisposable
{
    private nint db;

    public CodexLocalDatabase(string path, bool readOnly)
    {
        var result = sqlite3_open_v2(path, out db, readOnly ? 1 : 2, 0); // Never create a Codex store.
        if (result != 0) { Dispose(); throw Error(result); }
        if ((result = sqlite3_busy_timeout(db, 500)) != 0) { Dispose(); throw Error(result); }
    }

    public List<(string Key, string Value)> Read(string sql, params string[] parameters)
    {
        var statement = Prepare(sql, parameters);
        try
        {
            var rows = new List<(string, string)>();
            int status;
            while ((status = sqlite3_step(statement)) == 100)
                rows.Add((Marshal.PtrToStringUTF8(sqlite3_column_text(statement, 0)) ?? throw Error(20),
                    Marshal.PtrToStringUTF8(sqlite3_column_text(statement, 1)) ?? throw Error(20)));
            if (status != 101) throw Error(status);
            return rows;
        }
        finally { sqlite3_finalize(statement); }
    }

    public void Execute(string sql, params string[] parameters)
    {
        var statement = Prepare(sql, parameters);
        try { var status = sqlite3_step(statement); if (status != 101) throw Error(status); }
        finally { sqlite3_finalize(statement); }
    }

    private nint Prepare(string sql, string[] parameters)
    {
        var status = sqlite3_prepare_v2(db, sql, -1, out var statement, 0);
        if (status != 0) throw Error(status);
        for (var index = 0; index < parameters.Length; index++)
        {
            status = sqlite3_bind_text(statement, index + 1, parameters[index], -1, -1);
            if (status != 0) { sqlite3_finalize(statement); throw Error(status); }
        }
        return statement;
    }

    private static CodexDatabaseException Error(int code) => new(code);
    public void Dispose() { if (db != 0) { sqlite3_close(db); db = 0; } }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint db, int flags, nint vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_busy_timeout(nint db, int milliseconds);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out nint statement, nint tail);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_text(nint statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int bytes, nint destructor);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_step(nint statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern nint sqlite3_column_text(nint statement, int index);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_finalize(nint statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close(nint db);
}
