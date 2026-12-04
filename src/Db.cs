using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace ClaudeBridge;

// Raised for anything the caller should be told in plain words: a bad argument, a refused
// command, a database error. A command prints the message and exits 1; the tool server returns
// it as a tool error.
internal sealed class BridgeError : Exception
{
    public BridgeError(string message) : base(message) { }
}

// Where things live. Nothing here is specific to one machine or one user.
internal static class Paths
{
    // Claude Code's own folder, %USERPROFILE%\.claude.
    public static readonly string ClaudeHome =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    // The bridge's folder: the program, the peer registry, the database and the thread folders.
    // --home on the command line or CLAUDE_BRIDGE_HOME in the environment moves it, which is how
    // a test run is kept away from the real one.
    public static string Home =
        Environment.GetEnvironmentVariable("CLAUDE_BRIDGE_HOME") is { Length: > 0 } h ? h : Path.Combine(ClaudeHome, "bridge");

    public static string Database => Path.Combine(Home, "bridge.db");
    public static string Registry => Path.Combine(Home, "agents.json");

    // The record of one discussion: the brainstorm, each prompt, each post, each tool's raw
    // output and each final proposal. It is where the peers are told to read, so a text is put
    // here only once the step it belongs to is complete. Kept outside any project so that
    // discussion files never land in an SVN or git working copy.
    public static string Thread(long id) => Path.Combine(Home, "threads", id.ToString(CultureInfo.InvariantCulture));

    // What is still being written: each launched peer's output for the step in progress, and the
    // event feed the watcher follows. No peer is pointed at this folder. Keeping these out of the
    // thread folder is what stops a peer that is still writing, or one being run again after a
    // failure, from being handed another peer's text for the same step. It is not a lock: a peer
    // that can read any file could still look here.
    public static string Live(long id) => Path.Combine(Home, "live", id.ToString(CultureInfo.InvariantCulture));
    public static string Events(long id) => Path.Combine(Live(id), "events.jsonl");

    // A step is one thing the launched peers are asked to do: write a proposal, post in round n,
    // or check final proposal n.
    public static string Step(long id, string kind, int round) => Path.Combine(Thread(id), StepName(kind, round));
    public static string LiveStep(long id, string kind, int round) => Path.Combine(Live(id), StepName(kind, round));

    private static string StepName(string kind, int round) => kind switch
    {
        "proposal" => "proposals",
        "post" => Path.Combine("rounds", round.ToString(CultureInfo.InvariantCulture)),
        _ => Path.Combine("ratify", round.ToString(CultureInfo.InvariantCulture)),
    };
}

// SQLite through Windows' own winsqlite3.dll (ships with Windows 10+ in System32; no package).
// Every call opens its own short-lived connection, so nothing stays open or locked between
// calls and several processes (commands, the round runner, the watcher) can share one file.
// Text goes in and out as UTF-16 through bound parameters, so no escaping is needed.
internal static class Db
{
    private const int BusyTimeoutMs = 30000;

    // Timestamps are written by the program, as local time, in the form SQLite sorts correctly.
    public static string Now() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    // create: false fails loudly on a wrong path instead of making an empty file.
    public static T With<T>(string path, bool create, Func<IntPtr, T> work)
    {
        int flags = create ? SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE : SQLITE_OPEN_READWRITE;
        int rc = sqlite3_open_v2(path, out IntPtr db, flags, IntPtr.Zero);
        try
        {
            if (rc != SQLITE_OK)
                throw new BridgeError($"database error: cannot open {path}: " + (db != IntPtr.Zero ? Error(db) : $"code {rc}"));
            sqlite3_busy_timeout(db, BusyTimeoutMs);
            Run(db, "PRAGMA foreign_keys = ON;");
            return work(db);
        }
        finally
        {
            if (db != IntPtr.Zero) sqlite3_close_v2(db);
        }
    }

    public static void Run(IntPtr db, string sql, object?[]? args = null, Action<IntPtr>? onRow = null)
    {
        if (sqlite3_prepare16_v2(db, sql, -1, out IntPtr stmt, IntPtr.Zero) != SQLITE_OK)
            throw new BridgeError("database error: " + Error(db));
        try
        {
            for (int i = 0; args != null && i < args.Length; i++)
            {
                int rc = args[i] switch
                {
                    null => sqlite3_bind_null(stmt, i + 1),
                    long l => sqlite3_bind_int64(stmt, i + 1, l),
                    int n => sqlite3_bind_int64(stmt, i + 1, n),
                    string s => sqlite3_bind_text16(stmt, i + 1, s, s.Length * 2, SQLITE_TRANSIENT),
                    _ => throw new ArgumentException($"unsupported parameter type {args[i]!.GetType().Name}"),
                };
                if (rc != SQLITE_OK) throw new BridgeError("database error: " + Error(db));
            }

            int step;
            while ((step = sqlite3_step(stmt)) == SQLITE_ROW) onRow?.Invoke(stmt);
            if (step != SQLITE_DONE) throw new BridgeError("database error: " + Error(db));
        }
        finally
        {
            sqlite3_finalize(stmt);
        }
    }

    // Runs a statement and ignores its result: for ROLLBACK in a catch block, where a second
    // failure must not hide the first.
    public static void Exec(IntPtr db, string sql) => sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

    // text16 before bytes16, as SQLite requires; the explicit length keeps embedded NULs intact.
    public static string? Text(IntPtr stmt, int col)
        => sqlite3_column_type(stmt, col) == SQLITE_NULL
            ? null
            : Marshal.PtrToStringUni(sqlite3_column_text16(stmt, col), sqlite3_column_bytes16(stmt, col) / 2);

    public static long Long(IntPtr stmt, int col) => sqlite3_column_int64(stmt, col);

    public static bool IsNull(IntPtr stmt, int col) => sqlite3_column_type(stmt, col) == SQLITE_NULL;

    public static long LastId(IntPtr db) => sqlite3_last_insert_rowid(db);

    private static string Error(IntPtr db) => Marshal.PtrToStringUni(sqlite3_errmsg16(db)) ?? "unknown error";

    private const string Sqlite = "winsqlite3.dll";
    private const int SQLITE_OK = 0, SQLITE_ROW = 100, SQLITE_DONE = 101, SQLITE_NULL = 5;
    private const int SQLITE_OPEN_READWRITE = 0x00000002, SQLITE_OPEN_CREATE = 0x00000004;
    private static readonly IntPtr SQLITE_TRANSIENT = new(-1);   // SQLite copies the bound text

    // winsqlite3 exports are __stdcall (WINAPI) on x86; the attribute is ignored on x64.
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_close_v2(IntPtr db);
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr arg, IntPtr errmsg);
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_prepare16_v2(IntPtr db, [MarshalAs(UnmanagedType.LPWStr)] string sql, int nByte, out IntPtr stmt, IntPtr tail);
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_bind_text16(IntPtr stmt, int index, [MarshalAs(UnmanagedType.LPWStr)] string value, int nBytes, IntPtr destructor);
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_bind_int64(IntPtr stmt, int index, long value);
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_bind_null(IntPtr stmt, int index);
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_column_type(IntPtr stmt, int col);
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern long sqlite3_column_int64(IntPtr stmt, int col);
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern IntPtr sqlite3_column_text16(IntPtr stmt, int col);
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern int sqlite3_column_bytes16(IntPtr stmt, int col);
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern long sqlite3_last_insert_rowid(IntPtr db);
    [DllImport(Sqlite, CallingConvention = CallingConvention.StdCall)]
    private static extern IntPtr sqlite3_errmsg16(IntPtr db);
}
