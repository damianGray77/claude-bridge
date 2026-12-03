using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

// Native DLLs (kernel32, winsqlite3) load from System32 only, never from the app folder.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace ClaudeBridge;

// A single stdio MCP server that does two jobs:
//   1. Scoped file access (read_file / write_file / list_dir / make_dir), every path
//      validated against an explicit allowlist of root directories. The allowlist IS
//      the security boundary: ".." traversal and symlink/junction escape are both blocked.
//   2. A two-way message bridge (send_message / read_messages) between this process's
//      "peer" identity and the other side, backed by the bridge_messages table in the
//      claude_memory SQLite file (Windows' own winsqlite3.dll, no package).
//
// Transport is newline-delimited JSON-RPC 2.0 over stdin/stdout (the MCP stdio transport).
// stdout carries ONLY protocol messages; all diagnostics go to stderr.
internal static class Program
{
    // ----- configuration (set from argv) -----
    private static string Peer = "code";
    private static readonly List<string> Roots = new();           // canonical, symlink-resolved root paths
    private static bool FileTools = true;
    private static string LogPath = @"C:\Projects\claude-bridge\bridge-writes.log";
    private static string DbPath = @"C:\Users\you\.claude\claude_memory.db";
    private const int BusyTimeoutMs = 30000;   // same as memdb: the file is shared with hooks and memdb
    private const long MaxReadBytes = 5L * 1024 * 1024;

    private static TextWriter Out = null!;   // stdout — protocol channel
    private static TextWriter Err = null!;   // stderr — diagnostics only

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly object OutLock = new();
    private static readonly object LogLock = new();

    private static int Main(string[] args)
    {
        Err = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true };

        var rawRoots = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--peer": Peer = NextArg(args, ref i); break;
                case "--root": rawRoots.Add(NextArg(args, ref i)); break;
                case "--no-file-tools": FileTools = false; break;
                case "--log": LogPath = NextArg(args, ref i); break;
                case "--db": DbPath = NextArg(args, ref i); break;   // path to the SQLite file
                default: Err.WriteLine($"[claude-bridge] ignoring unknown arg: {args[i]}"); break;
            }
        }

        Peer = Peer.Trim().ToLowerInvariant();
        if (Peer != "code" && Peer != "chat")
            Err.WriteLine($"[claude-bridge] warning: unusual --peer '{Peer}' (expected 'code' or 'chat')");

        if (rawRoots.Count == 0)
        {
            rawRoots.Add(@"C:\Users\you\.claude");
            rawRoots.Add(@"C:\Projects");
        }
        foreach (var r in rawRoots)
        {
            try
            {
                string full = Path.GetFullPath(r);
                string real = (Directory.Exists(full) || File.Exists(full)) ? GetFinalPath(full) : full;
                Roots.Add(real.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
            catch (Exception ex)
            {
                Err.WriteLine($"[claude-bridge] could not resolve root '{r}': {ex.Message}");
            }
        }

        Err.WriteLine($"[claude-bridge] peer={Peer} fileTools={FileTools} db={DbPath} roots=[{string.Join(" | ", Roots)}]");

        Out = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));

        string? line;
        while ((line = stdin.ReadLine()) != null)
        {
            line = line.Trim();
            if (line.Length == 0) continue;
            HandleLine(line);
        }
        return 0;
    }

    private static string NextArg(string[] a, ref int i)
    {
        if (i + 1 >= a.Length) { Err.WriteLine($"[claude-bridge] missing value after {a[i]}"); return ""; }
        return a[++i];
    }

    // ----- JSON-RPC plumbing -----

    private static void HandleLine(string line)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch (Exception ex)
        {
            Err.WriteLine($"[claude-bridge] JSON parse error: {ex.Message}");
            WriteError(null, -32700, "Parse error");
            return;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { WriteError(null, -32600, "Invalid Request"); return; }

            bool hasId = root.TryGetProperty("id", out JsonElement idEl);
            string method = root.TryGetProperty("method", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String
                ? mEl.GetString()!
                : "";
            JsonElement prms = root.TryGetProperty("params", out JsonElement pEl) ? pEl : default;

            // Notifications carry no id and never get a response.
            if (!hasId)
            {
                if (method.Length == 0) Err.WriteLine("[claude-bridge] dropping message with neither id nor method");
                return;
            }
            if (method.Length == 0) { WriteError(idEl, -32600, "Invalid Request"); return; }

            try
            {
                switch (method)
                {
                    case "initialize": WriteResult(idEl, BuildInitialize(prms)); break;
                    case "ping": WriteResult(idEl, new Dictionary<string, object?>()); break;
                    case "tools/list": WriteResult(idEl, new Dictionary<string, object?> { ["tools"] = BuildToolList() }); break;
                    case "tools/call": WriteResult(idEl, CallTool(prms)); break;
                    case "resources/list": WriteResult(idEl, new Dictionary<string, object?> { ["resources"] = Array.Empty<object>() }); break;
                    case "prompts/list": WriteResult(idEl, new Dictionary<string, object?> { ["prompts"] = Array.Empty<object>() }); break;
                    default: WriteError(idEl, -32601, $"Method not found: {method}"); break;
                }
            }
            catch (Exception ex)
            {
                Err.WriteLine($"[claude-bridge] error handling {method}: {ex}");
                WriteError(idEl, -32603, "Internal error: " + ex.Message);
            }
        }
    }

    private static void WriteResult(JsonElement id, object result)
    {
        WriteJson(new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = id.Clone(), ["result"] = result });
    }

    private static void WriteError(JsonElement? id, int code, string message)
    {
        WriteJson(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.HasValue ? id.Value.Clone() : (object?)null,
            ["error"] = new Dictionary<string, object?> { ["code"] = code, ["message"] = message },
        });
    }

    private static void WriteJson(object payload)
    {
        string s = JsonSerializer.Serialize(payload, JsonOpts);
        lock (OutLock) { Out.Write(s); Out.Write('\n'); }
    }

    private static object BuildInitialize(JsonElement prms)
    {
        // Echo the client's requested protocol version for maximum compatibility.
        string protocol = "2024-11-05";
        if (prms.ValueKind == JsonValueKind.Object
            && prms.TryGetProperty("protocolVersion", out JsonElement pv)
            && pv.ValueKind == JsonValueKind.String)
        {
            protocol = pv.GetString()!;
        }

        string instructions =
            "Bridge between Claude Desktop (peer 'chat') and Claude Code (peer 'code'). " +
            "Use send_message to hand a note, idea, question, or snippet to the other side, " +
            "and read_messages to pick up notes addressed to you.";
        if (FileTools)
            instructions += " File tools (read_file/write_file/list_dir/make_dir) operate ONLY within the configured allowlist roots.";

        return new Dictionary<string, object?>
        {
            ["protocolVersion"] = protocol,
            ["capabilities"] = new Dictionary<string, object?>
            {
                ["tools"] = new Dictionary<string, object?> { ["listChanged"] = false },
            },
            ["serverInfo"] = new Dictionary<string, object?> { ["name"] = "claude-bridge", ["version"] = "1.0.0" },
            ["instructions"] = instructions,
        };
    }

    // ----- tool catalog -----

    private static object Tool(string name, string description, Dictionary<string, object?> schema)
        => new Dictionary<string, object?> { ["name"] = name, ["description"] = description, ["inputSchema"] = schema };

    private static Dictionary<string, object?> Schema(Dictionary<string, object?> props, params string[] required)
        => new()
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = required,
            ["additionalProperties"] = false,
        };

    private static Dictionary<string, object?> Prop(string type, string description)
        => new() { ["type"] = type, ["description"] = description };

    private static List<object> BuildToolList()
    {
        var tools = new List<object>();

        var toProp = Prop("string", "Recipient: 'code' (Claude Code), 'chat' (Claude Desktop), or 'any'. Defaults to the other side.");
        toProp["enum"] = new[] { "code", "chat", "any" };
        tools.Add(Tool(
            "send_message",
            "Post a message to the paired Claude on the other end of the bridge. Use this to hand off ideas, questions, code, or status updates.",
            Schema(new Dictionary<string, object?>
            {
                ["content"] = Prop("string", "The message text. May be multi-line and include code blocks."),
                ["to"] = toProp,
                ["topic"] = Prop("string", "Optional short subject used to group related messages."),
            }, "content")));

        tools.Add(Tool(
            "read_messages",
            "Fetch messages addressed to you from the other side of the bridge. By default returns only unread messages and marks them read.",
            Schema(new Dictionary<string, object?>
            {
                ["mark_read"] = Prop("boolean", "Mark the returned messages as read. Default true. Set false to peek without consuming."),
                ["include_read"] = Prop("boolean", "Also include already-read messages (full history). Default false."),
                ["limit"] = Prop("integer", "Maximum messages to return (1-500). Default 50."),
                ["topic"] = Prop("string", "Only return messages with this exact topic."),
            })));

        if (FileTools)
        {
            tools.Add(Tool("read_file",
                "Read a UTF-8 text file. The path must resolve inside the allowlist roots.",
                Schema(new Dictionary<string, object?> { ["path"] = Prop("string", "Absolute path to the file.") }, "path")));

            tools.Add(Tool("write_file",
                "Create or overwrite a UTF-8 text file inside the allowlist roots. Missing parent directories are created. Every write is logged.",
                Schema(new Dictionary<string, object?>
                {
                    ["path"] = Prop("string", "Absolute path to the file."),
                    ["content"] = Prop("string", "Full file contents to write."),
                }, "path", "content")));

            tools.Add(Tool("list_dir",
                "List the entries of a directory inside the allowlist roots.",
                Schema(new Dictionary<string, object?> { ["path"] = Prop("string", "Absolute path to the directory.") }, "path")));

            tools.Add(Tool("make_dir",
                "Create a directory (and any missing parents) inside the allowlist roots.",
                Schema(new Dictionary<string, object?> { ["path"] = Prop("string", "Absolute path to the directory to create.") }, "path")));
        }

        return tools;
    }

    // ----- tool dispatch -----

    private static object CallTool(JsonElement prms)
    {
        string name = prms.ValueKind == JsonValueKind.Object && prms.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String
            ? n.GetString()!
            : "";
        JsonElement a = prms.ValueKind == JsonValueKind.Object && prms.TryGetProperty("arguments", out JsonElement ar) ? ar : default;

        try
        {
            if (!FileTools && name is "read_file" or "write_file" or "list_dir" or "make_dir")
                throw new ToolError("File tools are disabled for this peer.");

            string text = name switch
            {
                "send_message" => ToolSendMessage(a),
                "read_messages" => ToolReadMessages(a),
                "read_file" => ToolReadFile(a),
                "write_file" => ToolWriteFile(a),
                "list_dir" => ToolListDir(a),
                "make_dir" => ToolMakeDir(a),
                _ => throw new ToolError($"Unknown tool: {name}"),
            };
            return ToolText(text, false);
        }
        catch (ToolError te)
        {
            return ToolText(te.Message, true);
        }
    }

    private static object ToolText(string text, bool isError) => new Dictionary<string, object?>
    {
        ["content"] = new object[] { new Dictionary<string, object?> { ["type"] = "text", ["text"] = text } },
        ["isError"] = isError,
    };

    // ----- message tools -----

    private static string OppositePeer() => Peer switch { "code" => "chat", "chat" => "code", _ => "any" };

    private static string ToolSendMessage(JsonElement a)
    {
        string content = GetStr(a, "content") ?? throw new ToolError("content is required.");
        if (content.Length == 0) throw new ToolError("content must not be empty.");
        string to = (GetStr(a, "to") ?? OppositePeer()).Trim().ToLowerInvariant();
        if (to is "all") to = "any";
        if (to is not ("code" or "chat" or "any")) throw new ToolError("'to' must be 'code', 'chat', or 'any'.");
        string? topic = GetStr(a, "topic");

        // created_at is bound, not defaulted: the column default calls now(), which only memdb registers.
        long id = WithDb(db =>
        {
            DbRun(db, "INSERT INTO bridge_messages (sender, recipient, topic, content, created_at) VALUES (?, ?, ?, ?, ?);",
                new object?[] { Peer, to, topic, content, LocalNow() });
            return sqlite3_last_insert_rowid(db);
        });
        return $"Sent message #{id} from '{Peer}' to '{to}'" + (topic != null ? $" [topic: {topic}]" : "") + ".";
    }

    private static string ToolReadMessages(JsonElement a)
    {
        bool markRead = GetBool(a, "mark_read", true);
        bool includeRead = GetBool(a, "include_read", false);
        int limit = GetInt(a, "limit", 50);
        limit = Math.Clamp(limit, 1, 500);
        string? topic = GetStr(a, "topic");
        string me = Peer;

        var sql = new StringBuilder(
            "SELECT id, sender, created_at, read_at, topic, content FROM bridge_messages " +
            "WHERE (recipient = ? OR recipient = 'any') AND sender <> ?");
        var prm = new List<object?> { me, me };
        if (!includeRead) sql.Append(" AND read_at IS NULL");
        if (topic != null) { sql.Append(" AND topic = ?"); prm.Add(topic); }
        sql.Append(" ORDER BY id ASC LIMIT ?;");
        prm.Add(limit);

        bool consume = markRead && !includeRead;
        var sb = new StringBuilder();
        var ids = new List<long>();

        WithDb(db =>
        {
            // When consuming, read and mark in one write transaction so two processes for the
            // same peer (several Code sessions) cannot both pick up the same unread message.
            if (consume) DbRun(db, "BEGIN IMMEDIATE;");
            try
            {
                DbRun(db, sql.ToString(), prm.ToArray(), s =>
                {
                    long id = sqlite3_column_int64(s, 0);
                    string sender = ColText(s, 1) ?? "";
                    string created = ColText(s, 2) ?? "";
                    string readAt = ColText(s, 3) ?? "";
                    string? msgTopic = ColText(s, 4) is { Length: > 0 } t ? t : null;
                    string content = ColText(s, 5) ?? "";
                    ids.Add(id);

                    sb.Append($"#{id}  from '{sender}'  at {created}");
                    if (msgTopic != null) sb.Append($"  [topic: {msgTopic}]");
                    if (includeRead && readAt.Length > 0) sb.Append($"  (read {readAt})");
                    sb.Append('\n').Append(content).Append("\n\n----------\n\n");
                });

                if (consume && ids.Count > 0)
                    DbRun(db, $"UPDATE bridge_messages SET read_at = ? WHERE id IN ({string.Join(",", ids)});",
                        new object?[] { LocalNow() });
                if (consume) DbRun(db, "COMMIT;");
            }
            catch
            {
                if (consume) sqlite3_exec(db, "ROLLBACK;", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                throw;
            }
            return 0;
        });

        if (ids.Count == 0) return includeRead ? "No messages." : "No new messages.";
        int count = ids.Count;
        bool marked = consume;

        string body = sb.ToString().TrimEnd('\n', '-', ' ');
        return body + $"\n\n({count} message(s){(marked ? ", marked read" : "")})";
    }

    // ----- file tools -----

    private static string ToolReadFile(JsonElement a)
    {
        string requested = GetStr(a, "path") ?? throw new ToolError("path is required.");
        string real = ValidatePath(requested, mustExist: true);
        if (Directory.Exists(real)) throw new ToolError("Path is a directory, not a file.");
        var fi = new FileInfo(real);
        if (fi.Length > MaxReadBytes)
            throw new ToolError($"File is too large to read ({fi.Length} bytes; limit {MaxReadBytes}).");
        return File.ReadAllText(real, Encoding.UTF8);
    }

    private static string ToolWriteFile(JsonElement a)
    {
        string requested = GetStr(a, "path") ?? throw new ToolError("path is required.");
        string content = GetStr(a, "content") ?? throw new ToolError("content is required.");
        string real = ValidatePath(requested, mustExist: false);
        if (Directory.Exists(real)) throw new ToolError("Path is an existing directory.");

        string? dir = Path.GetDirectoryName(real);
        if (dir != null && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

        File.WriteAllText(real, content, new UTF8Encoding(false));
        int bytes = Encoding.UTF8.GetByteCount(content);
        LogEvent("WRITE", real, $"{bytes} bytes");
        return $"Wrote {bytes} bytes to {real}";
    }

    private static string ToolListDir(JsonElement a)
    {
        string requested = GetStr(a, "path") ?? throw new ToolError("path is required.");
        string real = ValidatePath(requested, mustExist: true);
        if (!Directory.Exists(real)) throw new ToolError("Path is not a directory.");

        var dirs = Directory.GetDirectories(real).OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        var files = Directory.GetFiles(real).OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        sb.Append($"{real}\n");
        foreach (string d in dirs) sb.Append($"  [DIR ]  {Path.GetFileName(d)}\n");
        foreach (string f in files)
        {
            long len = new FileInfo(f).Length;
            sb.Append($"  [FILE]  {Path.GetFileName(f)}  ({len} bytes)\n");
        }
        int total = dirs.Count() + files.Count();
        sb.Append($"\n({total} entr{(total == 1 ? "y" : "ies")})");
        return sb.ToString();
    }

    private static string ToolMakeDir(JsonElement a)
    {
        string requested = GetStr(a, "path") ?? throw new ToolError("path is required.");
        string real = ValidatePath(requested, mustExist: false);
        Directory.CreateDirectory(real);
        LogEvent("MKDIR", real, "");
        return $"Created directory {real}";
    }

    // ----- path validation (the security boundary) -----
    //
    // Reject anything that resolves outside the allowlist. We defeat ".." by canonicalizing
    // the string, and defeat symlink/junction escape by resolving the deepest EXISTING ancestor
    // to its real on-disk path (GetFinalPathNameByHandle) before re-checking containment. A
    // not-yet-existing remainder cannot escape because it has no links to follow and no "..".
    private static string ValidatePath(string requested, bool mustExist)
    {
        if (string.IsNullOrWhiteSpace(requested)) throw Deny(requested ?? "", "empty path");

        string full;
        try
        {
            if (!Path.IsPathRooted(requested)) throw new ArgumentException("not absolute");
            full = Path.GetFullPath(requested);
        }
        catch
        {
            throw Deny(requested, "path must be absolute and well-formed");
        }

        // Walk up to the deepest ancestor that actually exists on disk.
        string? probe = full;
        while (probe != null && !File.Exists(probe) && !Directory.Exists(probe))
        {
            string? parent = Path.GetDirectoryName(probe);
            probe = (string.IsNullOrEmpty(parent) || parent == probe) ? null : parent;
        }

        string realFull;
        try
        {
            if (probe == null)
            {
                realFull = full;
            }
            else
            {
                string realProbe = GetFinalPath(probe);
                string remainder = full.Length > probe.Length ? full.Substring(probe.Length) : "";
                remainder = remainder.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                realFull = remainder.Length == 0 ? realProbe : Path.GetFullPath(Path.Combine(realProbe, remainder));
            }
        }
        catch (Exception ex)
        {
            throw Deny(requested, "cannot resolve real path: " + ex.Message);
        }

        if (!UnderAnyRoot(realFull))
            throw Deny(requested, $"resolves outside the allowlist ({realFull})");

        if (mustExist && !File.Exists(realFull) && !Directory.Exists(realFull))
            throw new ToolError($"Path not found: {realFull}");

        return realFull;
    }

    private static bool UnderAnyRoot(string p)
    {
        string pn = p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (string r in Roots)
        {
            if (string.Equals(pn, r, StringComparison.OrdinalIgnoreCase)) return true;
            if (pn.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static ToolError Deny(string requested, string reason)
    {
        LogEvent("DENY", requested, reason);
        return new ToolError($"Access denied: {reason}.");
    }

    // ----- helpers -----

    private static void LogEvent(string ev, string path, string detail)
    {
        try
        {
            string? dir = Path.GetDirectoryName(LogPath);
            if (dir != null && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string entry = $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}\t{Peer}\t{ev}\t{path}\t{detail}";
            lock (LogLock) { File.AppendAllText(LogPath, entry + Environment.NewLine, new UTF8Encoding(false)); }
        }
        catch (Exception ex)
        {
            Err.WriteLine($"[claude-bridge] log write failed: {ex.Message}");
        }
    }

    private static string? GetStr(JsonElement a, string name)
    {
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(name, out JsonElement v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Null => null,
            _ => v.ToString(),
        };
    }

    private static bool GetBool(JsonElement a, string name, bool def)
    {
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(name, out JsonElement v)) return def;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(v.GetString(), out bool b) => b,
            _ => def,
        };
    }

    private static int GetInt(JsonElement a, string name, int def)
    {
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(name, out JsonElement v)) return def;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int j)) return j;
        return def;
    }

    // ----- message store: SQLite through Windows' own winsqlite3.dll (no package) -----
    //
    // The file is shared, in WAL mode, with memdb.exe and the session hooks. Each tool call
    // opens its own short-lived connection, so nothing stays open or locked between calls.
    // Text goes in and out as UTF-16 through bound parameters, so no escaping is needed.

    private static string LocalNow() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static T WithDb<T>(Func<IntPtr, T> work)
    {
        // READWRITE without CREATE: a wrong --db path fails loudly instead of making an empty file.
        int rc = sqlite3_open_v2(DbPath, out IntPtr db, SQLITE_OPEN_READWRITE, IntPtr.Zero);
        try
        {
            if (rc != SQLITE_OK)
                throw new ToolError($"database error: cannot open {DbPath}: " + (db != IntPtr.Zero ? DbError(db) : $"code {rc}"));
            sqlite3_busy_timeout(db, BusyTimeoutMs);
            DbRun(db, "PRAGMA foreign_keys = ON;");
            return work(db);
        }
        finally
        {
            if (db != IntPtr.Zero) sqlite3_close_v2(db);
        }
    }

    private static void DbRun(IntPtr db, string sql, object?[]? args = null, Action<IntPtr>? onRow = null)
    {
        if (sqlite3_prepare16_v2(db, sql, -1, out IntPtr stmt, IntPtr.Zero) != SQLITE_OK)
            throw new ToolError("database error: " + DbError(db));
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
                if (rc != SQLITE_OK) throw new ToolError("database error: " + DbError(db));
            }

            int step;
            while ((step = sqlite3_step(stmt)) == SQLITE_ROW) onRow?.Invoke(stmt);
            if (step != SQLITE_DONE) throw new ToolError("database error: " + DbError(db));
        }
        finally
        {
            sqlite3_finalize(stmt);
        }
    }

    // text16 before bytes16, as SQLite requires; the explicit length keeps embedded NULs intact.
    private static string? ColText(IntPtr stmt, int col)
        => sqlite3_column_type(stmt, col) == SQLITE_NULL
            ? null
            : Marshal.PtrToStringUni(sqlite3_column_text16(stmt, col), sqlite3_column_bytes16(stmt, col) / 2);

    private static string DbError(IntPtr db) => Marshal.PtrToStringUni(sqlite3_errmsg16(db)) ?? "unknown error";

    private const string Sqlite = "winsqlite3.dll";   // ships with Windows 10+ in System32
    private const int SQLITE_OK = 0, SQLITE_ROW = 100, SQLITE_DONE = 101, SQLITE_NULL = 5;
    private const int SQLITE_OPEN_READWRITE = 0x00000002;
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

    // ----- Win32: resolve a path to its true on-disk location, following all links -----

    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_SHARE_ALL = 0x00000007;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

    private static string GetFinalPath(string existingPath)
    {
        using SafeFileHandle h = CreateFileW(existingPath, 0, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (h.IsInvalid)
            throw new IOException($"cannot open '{existingPath}' (win32 error {Marshal.GetLastWin32Error()})");

        var sb = new StringBuilder(512);
        uint res = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
        if (res == 0)
            throw new IOException($"GetFinalPathNameByHandle failed (win32 error {Marshal.GetLastWin32Error()})");
        if (res > sb.Capacity)
        {
            sb.EnsureCapacity((int)res + 1);
            res = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
            if (res == 0) throw new IOException($"GetFinalPathNameByHandle failed (win32 error {Marshal.GetLastWin32Error()})");
        }

        string p = sb.ToString();
        if (p.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + p.Substring(8);
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) return p.Substring(4);
        return p;
    }

    private sealed class ToolError : Exception
    {
        public ToolError(string message) : base(message) { }
    }
}
