using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace ClaudeBridge;

// What one launch of a peer's tool came back with.
internal sealed class TurnResult
{
    public string Status = "failed";   // done | failed | timed_out
    public string Reply = "";          // the peer's final message
    public string? Error;              // why it failed, in the tool's own words where it gave any
    public string? Complaint;          // the last error the tool printed; only the reason if the turn then fails
    public string? SessionId;          // the tool's id for this conversation, used to resume it
    public long InputTokens, OutputTokens;   // running totals for the conversation, as the tool reports them
}

// One line in a thread's events.jsonl: everything that happens, in one shape whatever tool it came
// from. The watcher reads this file and nothing else. It holds text as it is being written, so it
// is kept in the thread's live folder, not in the thread folder the peers read from.
//   kind: begin (a step starts) | post (a whole post) | chunk (a piece of a post as it is written)
//         | step (something a peer did: a file read, a search, a command) | end (a peer finished)
//         | ledger (the points and votes after a round) | state (where the thread stands) | info | error
internal static class Events
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Label(string kind, int round) => kind switch
    {
        "proposal" => "proposals",
        "post" => $"round {round}",
        _ => $"check of final proposal {round}",
    };

    public static void Write(long thread, string step, string who, string kind, string text)
    {
        string line = JsonSerializer.Serialize(
            new Dictionary<string, string> { ["t"] = Db.Now(), ["step"] = step, ["who"] = who, ["kind"] = kind, ["text"] = text }, Relaxed) + "\n";
        // Two peers write at once from two tasks. The share mode lets the watcher read meanwhile.
        lock (Gate)
        {
            using var file = new FileStream(Paths.Events(thread), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            file.Write(Encoding.UTF8.GetBytes(line));
        }
    }
}

// Launches a peer's command-line tool for one turn, with no window, and reads what it prints.
// A peer is never "woken" in an open window: each turn is a fresh process that either starts a
// conversation or resumes the peer's own conversation by its id.
internal static class Launcher
{
    // prompt goes on the command line, so it must be short: Windows limits a command line to about
    // 32,000 characters. Callers write the real instructions to a file and pass a one-line prompt
    // that says to read it.
    // fileBase is a path without an extension. This writes fileBase.raw.jsonl (every line the tool
    // printed), fileBase.reply.txt (where the tool is told to put its final message, if it takes
    // such a flag) and fileBase.stderr.txt.
    // emit receives (kind, text) for each thing the tool reports while it works.
    // readDir is the folder the prompt points into (the thread's folder). A tool that confines its
    // file reads to named folders is given it as {readDir}, alongside {startDir}.
    // access is what else the launch may read: {grants} becomes one argument per folder (the
    // standing folders and the thread's grants), and {settings} the path of a settings file,
    // fileBase.settings.json, written for this launch with the peer's deny rules in it.
    public static TurnResult RunTurn(PeerDef def, string effort, string? sessionId, string startDir, string readDir, string prompt, string fileBase, LaunchAccess access, Action<string, string> emit)
    {
        var result = new TurnResult();
        string exe = Environment.ExpandEnvironmentVariables(def.Exe);
        string replyFile = fileBase + ".reply.txt";
        File.Delete(replyFile);   // a reply left by an earlier attempt must not be read as this turn's
        int timeoutSeconds = def.TimeoutMinutes * 60;
        string settingsFile = fileBase + ".settings.json";
        if (access.Settings != null) File.WriteAllText(settingsFile, access.Settings, new UTF8Encoding(false));

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = startDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // Each argument is passed as its own item, so nothing here needs quoting or escaping.
        foreach (string arg in sessionId == null ? def.FirstArgs : def.ResumeArgs)
        {
            if (arg == "{grants}")
            {
                foreach (string dir in access.Dirs) psi.ArgumentList.Add(dir);
                continue;
            }
            psi.ArgumentList.Add(arg
                .Replace("{settings}", settingsFile)
                .Replace("{effort}", effort)
                .Replace("{instructions}", def.Instructions)
                .Replace("{startDir}", startDir)
                .Replace("{readDir}", readDir)
                .Replace("{replyFile}", replyFile)
                .Replace("{sessionId}", sessionId ?? "")
                .Replace("{timeoutSeconds}", timeoutSeconds.ToString())
                .Replace("{home}", Paths.Home)
                .Replace("{prompt}", prompt));
        }
        foreach (string name in psi.Environment.Keys.Where(k => def.ClearEnv.Any(prefix => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).ToList())
            psi.Environment.Remove(name);
        foreach (var pair in def.Env) psi.Environment[pair.Key] = pair.Value;

        Process process;
        try
        {
            process = Process.Start(psi)!;
        }
        catch (Win32Exception e)
        {
            // The tool is not installed where the registry says. That is one peer's failure, not
            // the runner's: the other peer's turn must still be recorded.
            result.Error = $"Could not start {exe}: {e.Message}";
            return result;
        }

        using (process)
        using (var raw = new StreamWriter(fileBase + ".raw.jsonl", append: true, new UTF8Encoding(false)))
        {
            process.StandardInput.Close();   // older Codex versions wait for input while this is open
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            Task reading = Task.Run(() =>
            {
                string? line;
                while ((line = process.StandardOutput.ReadLine()) != null)
                {
                    raw.WriteLine(line);
                    if (!line.StartsWith('{')) continue;
                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(line); }
                    catch (JsonException) { continue; }   // not one of the tool's events; it is kept in the raw file
                    using (doc)
                    {
                        if (def.Format == "codex-json") ReadCodex(doc.RootElement, result, emit);
                        else if (def.Format == "claude-stream-json") ReadClaude(doc.RootElement, result, emit);
                        else ReadAgy(doc.RootElement, result, emit);
                    }
                }
            });

            if (!reading.Wait(TimeSpan.FromSeconds(timeoutSeconds)))
            {
                process.Kill(entireProcessTree: true);
                reading.Wait();
                result.Status = "timed_out";
                result.Error = $"No reply within {def.TimeoutMinutes} minutes, so the tool was stopped.";
                return result;
            }
            process.WaitForExit();

            string errors = stderr.Result.Trim();
            if (errors.Length > 0) File.WriteAllText(fileBase + ".stderr.txt", errors);

            // Codex writes its final message to the reply file as UTF-8. Reading it with the
            // system's default encoding turns every dash and curly quote into three wrong characters.
            if (File.Exists(replyFile) && File.ReadAllText(replyFile, Encoding.UTF8) is { } written && written.Trim().Length > 0)
                result.Reply = written;

            if (process.ExitCode == 0 && result.Error == null && result.Reply.Trim().Length > 0)
                result.Status = "done";
            else
                result.Error ??= result.Complaint
                    ?? (errors.Length > 0 ? errors[Math.Max(0, errors.Length - 1000)..]
                        : process.ExitCode != 0 ? $"The tool exited with code {process.ExitCode} and gave no reason."
                        : "The tool exited without a reply.");
        }
        return result;
    }

    // Codex, launched with `exec --json`: one object per line. Its messages arrive whole, not in pieces.
    private static void ReadCodex(JsonElement e, TurnResult r, Action<string, string> emit)
    {
        string type = Str(e, "type");
        if (type == "thread.started")
        {
            r.SessionId = Str(e, "thread_id");
        }
        else if (type == "turn.completed" && e.TryGetProperty("usage", out JsonElement usage))
        {
            r.InputTokens = Num(usage, "input_tokens");
            r.OutputTokens = Num(usage, "output_tokens");
        }
        else if (type == "turn.failed")
        {
            r.Error = e.TryGetProperty("error", out JsonElement err) && Str(err, "message") is { Length: > 0 } m ? m : "The turn failed.";
        }
        else if (type == "error")
        {
            r.Complaint = Str(e, "message");
            emit("error", r.Complaint);
        }
        else if (type is "item.started" or "item.completed" && e.TryGetProperty("item", out JsonElement item))
        {
            string kind = Str(item, "type");
            bool completed = type == "item.completed";
            if (kind == "command_execution" && !completed)
                emit("step", "runs: " + Short(Str(item, "command")));
            else if (kind == "command_execution" && item.TryGetProperty("exit_code", out JsonElement code) && code.ValueKind == JsonValueKind.Number && code.GetInt32() != 0)
                emit("step", $"that command failed (exit {code.GetInt32()})");   // a refused write shows up here
            else if (kind == "web_search" && completed)
                emit("step", "searches: " + Short(Str(item, "query")));
            else if (kind == "agent_message" && completed)
            {
                r.Reply = Str(item, "text");
                emit("chunk", r.Reply.TrimEnd() + "\n");
            }
            // Codex prints one warning on every run about shortening a timeout in its hooks file. It means nothing here.
            else if (kind == "error" && completed && Str(item, "message") is { Length: > 0 } warning && !warning.StartsWith("clamping", StringComparison.Ordinal))
                emit("info", warning);
        }
    }

    // The Antigravity CLI, launched with `--output-format stream-json`: an init line, many
    // step_update lines (text arrives in small pieces), and one result line.
    private static void ReadAgy(JsonElement e, TurnResult r, Action<string, string> emit)
    {
        string ev = Str(e, "event");
        if (ev == "init")
        {
            r.SessionId = Str(e, "conversation_id");
        }
        else if (ev == "result" && e.TryGetProperty("result", out JsonElement res))
        {
            if (Str(res, "status") == "SUCCESS") r.Reply = Str(res, "response");
            else r.Error = $"{Str(res, "status")} {Str(res, "response")}".Trim();
            if (res.TryGetProperty("usage", out JsonElement usage))
            {
                r.InputTokens = Num(usage, "input_tokens");
                r.OutputTokens = Num(usage, "output_tokens");
            }
        }
        else if (ev == "step_update" && e.TryGetProperty("step_update", out JsonElement step))
        {
            string stepType = Str(step, "step_type"), state = Str(step, "state");
            if (stepType == "agent_response" && Str(step, "text_delta") is { Length: > 0 } delta)
            {
                emit("chunk", delta);
            }
            else if (stepType == "tool" && step.TryGetProperty("tool_info", out JsonElement info))
            {
                string tool = Str(step, "tool_name");
                if (state == "ACTIVE")
                {
                    // The first parameter is the one worth showing: the path, the query or the command.
                    string what = info.TryGetProperty("parameters", out JsonElement ps) && ps.ValueKind == JsonValueKind.Object && ps.EnumerateObject().FirstOrDefault().Value is { ValueKind: JsonValueKind.String } first
                        ? first.GetString()! : "";
                    emit("step", $"{tool}: {Short(what)}");
                }
                else if (state == "ERROR" && info.TryGetProperty("error", out JsonElement toolError))
                {
                    emit("step", $"{tool} was refused or failed: {Short(Str(toolError, "message"))}");   // a refused write shows up here
                }
            }
        }
    }

    // Claude Code, launched with `-p --output-format stream-json --verbose`: an init line, one line
    // per whole assistant message (its text, or the tools it calls), one line per tool result, and
    // a result line. A model the plan does not cover still ends in a result line, with is_error set
    // and the reason as its text ("Fable 5.2 requires usage credits ..."), and exit code 1.
    private static void ReadClaude(JsonElement e, TurnResult r, Action<string, string> emit)
    {
        string type = Str(e, "type");
        if (type == "system" && Str(e, "subtype") == "init")
        {
            r.SessionId = Str(e, "session_id");
        }
        else if (type == "assistant" && e.TryGetProperty("message", out JsonElement message)
            && message.TryGetProperty("content", out JsonElement blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement b in blocks.EnumerateArray())
            {
                string kind = Str(b, "type");
                if (kind == "text" && Str(b, "text") is { Length: > 0 } text)
                    emit("chunk", text.TrimEnd() + "\n");
                else if (kind == "tool_use" && b.TryGetProperty("input", out JsonElement input))
                {
                    // The first text parameter is the one worth showing: the path, the query or the address.
                    string what = input.ValueKind == JsonValueKind.Object
                        && input.EnumerateObject().FirstOrDefault(p => p.Value.ValueKind == JsonValueKind.String) is { Value.ValueKind: JsonValueKind.String } first
                        ? first.Value.GetString()! : "";
                    emit("step", $"{Str(b, "name")}: {Short(what)}");
                }
            }
        }
        else if (type == "user" && e.TryGetProperty("message", out JsonElement reply)
            && reply.TryGetProperty("content", out JsonElement results) && results.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement b in results.EnumerateArray())
                if (Str(b, "type") == "tool_result" && b.TryGetProperty("is_error", out JsonElement failed) && failed.ValueKind == JsonValueKind.True)
                    emit("step", "that tool was refused or failed: " + Short(b.TryGetProperty("content", out JsonElement c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : ""));   // a refused write shows up here
        }
        else if (type == "result")
        {
            string text = Str(e, "result");
            bool failed = e.TryGetProperty("is_error", out JsonElement isError) && isError.ValueKind == JsonValueKind.True;
            if (!failed && Str(e, "subtype") == "success") r.Reply = text;
            else r.Error = text.Length > 0 ? text : $"The turn ended with {Str(e, "subtype")}.";
            if (e.TryGetProperty("usage", out JsonElement usage))
            {
                // Claude counts input read from its cache apart from new input. All of it was read.
                r.InputTokens = Num(usage, "input_tokens") + Num(usage, "cache_creation_input_tokens") + Num(usage, "cache_read_input_tokens");
                r.OutputTokens = Num(usage, "output_tokens");
            }
        }
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    private static long Num(JsonElement e, string name)
        => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;

    private static string Short(string text)
    {
        text = text.ReplaceLineEndings(" ");
        return text.Length <= 200 ? text : text[..200] + "...";
    }
}
