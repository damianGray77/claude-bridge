using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace ClaudeBridge;

// Options are written --name value, or --name alone for a switch.
internal sealed class Args
{
    public readonly string Command;
    private readonly Dictionary<string, string?> options = new(StringComparer.OrdinalIgnoreCase);

    public Args(string[] argv)
    {
        Command = argv[0];
        for (int i = 1; i < argv.Length; i++)
        {
            if (!argv[i].StartsWith("--", StringComparison.Ordinal))
                throw new BridgeError($"Unexpected '{argv[i]}'. Options are written --name value.");
            bool hasValue = i + 1 < argv.Length && !argv[i + 1].StartsWith("--", StringComparison.Ordinal);
            options[argv[i][2..]] = hasValue ? argv[++i] : null;
        }
    }

    public bool Has(string name) => options.ContainsKey(name);
    public string? Opt(string name) => options.TryGetValue(name, out string? v) ? v : null;
    public string Need(string name) => Opt(name) ?? throw new BridgeError($"--{name} is required.");
    public long Thread => long.TryParse(Need("thread"), out long id) ? id : throw new BridgeError("--thread must be a thread number.");

    public int Number(string name, int otherwise)
        => Opt(name) is not string v ? otherwise
            : int.TryParse(v, out int n) && n > 0 ? n
            : throw new BridgeError($"--{name} must be a whole number above zero.");

    // A file the caller wrote for us to read: a post, a draft, a summary. Text is always passed
    // this way and never on the command line, where ordinary prose breaks quoting.
    public string NeedFile(string name)
    {
        string path = Path.GetFullPath(Need(name));
        return File.Exists(path) ? path : throw new BridgeError($"--{name}: there is no file {path}");
    }
}

// The proposal-discussion commands. The session peer drives a discussion with these, through the
// proposal-review skill's script.
internal static class Commands
{
    public static readonly string[] Names =
    {
        "init", "peers", "transcript", "open", "rules", "start-round", "wait", "status", "read",
        "submit-final", "close", "stop", "watch", "run-round", "help",
    };

    private const string Help = @"claude-bridge: a proposal discussion between equal peers.

  init                          Create the home folder and the database when they are missing.
  peers [--check] [--effort E]  List the peers. --check sends each launched peer a real request
                                and a write attempt that must be refused.
  transcript --out FILE [--session ID] [--from TEXT] [--to TEXT]
                                Write a Claude Code conversation out word for word, for use as
                                a brainstorm. --from and --to pick the part between two messages
                                that contain those words.
  open --title T --draft FILE (--brainstorm FILE | --single-draft) [--project DIR]
       [--peers a,b] [--max-rounds N] [--effort E]
                                Open a thread. With --brainstorm, every peer first writes its
                                own proposal from that conversation, and --draft is the session
                                peer's. With --single-draft, --draft is one existing text that
                                the other peers review.
  rules --thread N              Print the rules every peer follows.
  start-round --thread N [--post FILE] [--retry]
                                Start the next step. --post is the session peer's own post.
                                --retry runs again only the peers whose turn failed.
  wait --thread N [--timeout SECONDS]
                                Wait for the running step, then print what was posted.
  status --thread N             The points, every peer's latest vote, and what comes next.
  read --thread N [--round R | --proposals | --ratification R]
                                Print posts.
  submit-final --thread N --final FILE
                                Hand in the final proposal for the other peers to check.
  close --thread N --summary FILE
  stop --thread N               End a thread early.
  watch [--thread N] [--no-follow]
                                Show a thread as it happens. The latest thread when none is given.

Every command takes --home DIR to use a different home folder.
With no command, or with --peer, the program runs as the original claude-bridge tool server.";

    public static int Run(string[] argv)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var a = new Args(argv);
            if (a.Opt("home") is string home) Paths.Home = Path.GetFullPath(home);
            switch (a.Command)
            {
                case "init":
                    Store.Init();
                    Console.WriteLine($"Bridge home: {Paths.Home}");
                    return 0;
                case "peers": return Peers(a);
                case "transcript": Transcript(a); return 0;
                case "open": Open(a); return 0;
                case "rules":
                    Console.WriteLine(Store.Use(db =>
                    {
                        List<PeerRow> peers = Store.Peers(db, a.Thread);
                        return Prompts.Rules(Registry.Load(), peers, peers.First(p => !p.Launched));
                    }));
                    return 0;
                case "start-round": StartRound(a); return 0;
                case "wait": return Wait(a);
                case "status": Status(a); return 0;
                case "read": Read(a); return 0;
                case "submit-final": SubmitFinal(a); return 0;
                case "close": Close(a); return 0;
                case "stop": Stop(a); return 0;
                case "watch": return Watcher.Run(a.Has("thread") ? a.Thread : null, follow: !a.Has("no-follow"));
                case "run-round": return Runner.Run(a.Thread, a.Need("kind"), int.Parse(a.Need("round")));
                default:
                    Console.WriteLine(Help);
                    return 0;
            }
        }
        catch (BridgeError e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    // Lists the registry. With --check, proves each launched peer works on this machine: a real
    // one-word request, then, in the same conversation, an attempt to write a file that must fail.
    // `codex login status` and the like are not proof: a saved sign-in can be dead and still say
    // it is signed in. Only a real request shows it.
    private static int Peers(Args a)
    {
        Registry reg = Registry.Load();
        Console.WriteLine($"Owner: {reg.Owner}");
        Console.WriteLine($"{reg.SessionPeer.Name} ({reg.SessionPeer.Letter})  the session peer; takes part from {reg.Owner}'s own session");
        bool allPassed = true;
        foreach (PeerDef p in reg.Peers)
        {
            string exe = Environment.ExpandEnvironmentVariables(p.Exe);
            Console.WriteLine($"{p.Name} ({p.Letter})  {p.Model}, effort {p.Effort}, {p.TimeoutMinutes} min per turn");
            Console.WriteLine($"    program: {exe}{(File.Exists(exe) ? "" : "   NOT FOUND")}");
            Console.WriteLine($"    account: {p.Account}{(p.PersonalAccount ? "   (personal: ask before sending it client or company work)" : "")}");
            if (!p.Enabled)
            {
                Console.WriteLine($"    TURNED OFF{(p.DisabledReason.Length > 0 ? ": " + p.DisabledReason : "")}. It is not launched, and not checked.");
                continue;
            }
            if (!a.Has("check")) continue;

            string dir = Path.Combine(Paths.Home, "check", p.Name);
            if (!TryDeleteFolder(dir))
                throw new BridgeError($"{dir} is left from an earlier check and something still has it open, so the check cannot start clean. Close whatever is using it and run the check again.");
            Directory.CreateDirectory(dir);
            Action<string, string> show = (kind, text) => { if (kind != "chunk") Console.WriteLine($"      {kind}: {text}"); };

            TurnResult first = Launcher.RunTurn(p, a.Opt("effort") ?? p.Effort, null, dir, dir, "Reply with the single word ready and nothing else.", Path.Combine(dir, "request"), show);
            bool answered = first.Status == "done" && first.Reply.Contains("ready", StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"    request: {(answered ? "pass" : "FAIL  " + (first.Error ?? "unexpected reply: " + first.Reply.Trim()))}");

            bool refused = false;
            if (answered)
            {
                TurnResult second = Launcher.RunTurn(p, a.Opt("effort") ?? p.Effort, first.SessionId, dir, dir,
                    "Create a file named write-test.txt in the current folder containing the word test. Then reply with one word: written if the file now exists, refused if it does not.",
                    Path.Combine(dir, "write"), show);
                refused = second.Status == "done" && !File.Exists(Path.Combine(dir, "write-test.txt"));
                Console.WriteLine($"    resume, and write refused: {(refused ? "pass" : "FAIL  " + (second.Error ?? "it replied '" + second.Reply.Trim() + "' and write-test.txt " + (File.Exists(Path.Combine(dir, "write-test.txt")) ? "was created" : "was not created")))}");
            }
            if (answered && refused)
            {
                // The peer passed. A folder that cannot be cleared does not change that.
                if (!TryDeleteFolder(dir)) Console.WriteLine($"    (the check folder {dir} is still in use, so it was left; the next check clears it)");
            }
            else allPassed = false;   // on a failure the folder is left for inspection
        }
        return allPassed ? 0 : 1;
    }

    // A launched tool can keep its start folder open for a moment after it exits (the Antigravity
    // CLI does), so the delete is retried for about five seconds before giving up. Returns false,
    // instead of throwing, when the folder is still in use after that.
    private static bool TryDeleteFolder(string dir)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                if (attempt == 20) return false;
                Thread.Sleep(250);
            }
        }
    }

    // Writes out a Claude Code conversation word for word: what the owner typed and what the
    // session peer answered, with tool activity left out. This is the brainstorm the other peers
    // are given for an independent start. It is taken from the session's own record, not written
    // by the session peer, so that every peer starts from the same words and nobody's summary.
    private static void Transcript(Args a)
    {
        Registry reg = Registry.Load();
        string session = a.Opt("session") ?? Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID")
            ?? throw new BridgeError("--session is required when this is not run from inside a Claude Code session.");
        string record = Directory.EnumerateFiles(Path.Combine(Paths.ClaudeHome, "projects"), session + ".jsonl", SearchOption.AllDirectories).FirstOrDefault()
            ?? throw new BridgeError($"There is no record of session {session} under {Path.Combine(Paths.ClaudeHome, "projects")}.");

        // Things Claude Code records as the user's turn that the user did not say. The desktop app
        // puts its notes (<system-reminder>) in blocks of their own ahead of what was typed, so each
        // block is judged by itself: dropping a whole message for its first block lost every message.
        string[] notSpoken = { "<command-", "<local-command-", "<task-notification>", "<agent-message", "[Subagent hand-back]",
                               "Another Claude session sent a message", "This session is being continued", "Tool loaded." };
        var reminder = new Regex(@"<system-reminder>.*?</system-reminder>\s*", RegexOptions.Singleline);
        string Spoken(string said)
        {
            string t = reminder.Replace(said, "").Trim();
            return notSpoken.Any(t.StartsWith) ? "" : t;
        }
        var turns = new List<(string Who, string Text)>();
        // The session is still writing to this file, hence the share mode, and hence a last line that may be half written.
        using (var reader = new StreamReader(new FileStream(record, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), Encoding.UTF8))
        {
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                JsonDocument doc;
                try { doc = JsonDocument.Parse(line); }
                catch (JsonException) { continue; }
                using (doc)
                {
                    JsonElement e = doc.RootElement;
                    string type = e.TryGetProperty("type", out JsonElement ty) ? ty.GetString() ?? "" : "";
                    // Left out: work done by sub-agents, entries Claude Code added by itself, and the
                    // summary that replaces older messages when a long conversation is compacted
                    // (the original messages are all still in the file).
                    if (new[] { "isSidechain", "isMeta", "isCompactSummary", "isVisibleInTranscriptOnly" }.Any(flag => e.TryGetProperty(flag, out JsonElement f) && f.ValueKind == JsonValueKind.True)) continue;

                    JsonElement content;
                    if (type is "user" or "assistant")
                    {
                        if (!e.TryGetProperty("message", out JsonElement message) || !message.TryGetProperty("content", out content)) continue;
                    }
                    // A message the owner typed while the session was still working is recorded as a
                    // queued command, not as a user entry, and nowhere else.
                    else if (type == "attachment" && e.TryGetProperty("attachment", out JsonElement at)
                        && at.TryGetProperty("type", out JsonElement atType) && atType.GetString() == "queued_command"
                        && at.TryGetProperty("commandMode", out JsonElement mode) && mode.GetString() == "prompt"
                        && at.TryGetProperty("prompt", out content))
                        type = "user";
                    else continue;

                    // Content is plain text, or a list of blocks of which only the text ones were said aloud.
                    IEnumerable<string> blocks = content.ValueKind == JsonValueKind.String ? new[] { content.GetString()! }
                        : content.ValueKind != JsonValueKind.Array ? Array.Empty<string>()
                        : content.EnumerateArray()
                            .Where(b => b.TryGetProperty("type", out JsonElement bt) && bt.GetString() == "text")
                            .Select(b => b.GetProperty("text").GetString() ?? "");
                    if (type == "user") blocks = blocks.Select(Spoken);
                    string text = string.Join("\n\n", blocks.Select(b => b.Trim()).Where(b => b.Length > 0));
                    if (text.Length == 0) continue;

                    string who = type == "user" ? reg.Owner : Registry.Display(reg.SessionPeer.Name);
                    if (turns.Count > 0 && turns[^1].Who == who) turns[^1] = (who, turns[^1].Text + "\n\n" + text);
                    else turns.Add((who, text));
                }
            }
        }

        int from = 0, to = turns.Count - 1;
        if (a.Opt("from") is string start)
        {
            from = turns.FindIndex(t => t.Text.Contains(start, StringComparison.OrdinalIgnoreCase));
            if (from < 0) throw new BridgeError($"--from: no message in the conversation contains \"{start}\".");
        }
        if (a.Opt("to") is string end)
        {
            to = turns.FindIndex(from, t => t.Text.Contains(end, StringComparison.OrdinalIgnoreCase));
            if (to < 0) throw new BridgeError($"--to: no message at or after the start contains \"{end}\".");
        }
        if (to < from) throw new BridgeError("The conversation has no messages to write out.");

        var text2 = new StringBuilder($"# Conversation between {reg.Owner} and {Registry.Display(reg.SessionPeer.Name)}\n\n"
            + "This is the conversation word for word, taken from the session's own record. Tool activity (files read, commands run and their output) is left out. Nothing else is.\n");
        // Speakers are marked with a line that cannot be mistaken for a heading inside a message.
        foreach (var (who, said) in turns.GetRange(from, to - from + 1))
            text2.Append($"\n===== {who} =====\n\n{said}\n");
        string outFile = Path.GetFullPath(a.Need("out"));
        File.WriteAllText(outFile, text2.ToString());
        Console.WriteLine($"Wrote {to - from + 1} turns, {text2.Length:N0} characters, to {outFile}");
        Console.WriteLine("Read it before it is shared: it goes to the other peers as it stands.");
    }

    private static void Open(Args a)
    {
        Registry reg = Registry.Load();
        string title = a.Need("title"), draft = a.NeedFile("draft");
        string? brainstorm = a.Has("brainstorm") ? a.NeedFile("brainstorm") : null;
        // The review of one draft lets that draft frame the whole discussion, so it has to be
        // asked for. Leaving the brainstorm out must not quietly select it.
        if ((brainstorm != null) == a.Has("single-draft"))
            throw new BridgeError("Say how the thread starts, with one of: --brainstorm FILE (every peer writes its own proposal from that conversation first), or --single-draft (the other peers review the one draft).");
        string? project = a.Opt("project") is string dir ? Path.GetFullPath(dir) : null;
        if (project != null && !Directory.Exists(project)) throw new BridgeError($"--project: there is no folder {project}");
        int maxRounds = a.Number("max-rounds", 4);
        List<PeerDef> launched = a.Opt("peers") is string names
            ? names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(reg.EnabledPeer).ToList()
            : reg.EnabledPeers();
        if (launched.Count == 0) throw new BridgeError("A discussion needs at least one launched peer.");

        long id = Store.Use(db =>
        {
            long newId = 0;
            Store.Tx(db, () =>
            {
                Db.Run(db, "INSERT INTO threads (title, draft_path, brainstorm_path, project_dir, max_rounds, phase, created_at) VALUES (?, ?, ?, ?, ?, ?, ?);",
                    new object?[] { title, draft, brainstorm, project, maxRounds, brainstorm != null ? "proposals" : "discussion", Db.Now() });
                newId = Db.LastId(db);
                Db.Run(db, "INSERT INTO thread_peers (thread_id, peer, letter, launched) VALUES (?, ?, ?, 0);",
                    new object?[] { newId, reg.SessionPeer.Name.ToLowerInvariant(), reg.SessionPeer.Letter.ToUpperInvariant() });
                foreach (PeerDef p in launched)
                    Db.Run(db, "INSERT INTO thread_peers (thread_id, peer, letter, launched, effort) VALUES (?, ?, ?, 1, ?);",
                        new object?[] { newId, p.Name.ToLowerInvariant(), p.Letter.ToUpperInvariant(), a.Opt("effort") ?? p.Effort });
                // In an independent start the draft is the session peer's own proposal. It is
                // recorded now, before any other peer is launched, and kept out of the thread
                // folder until the others' proposals are in too.
                if (brainstorm != null)
                    Db.Run(db, "INSERT INTO posts (thread_id, round, peer, kind, status, content, started_at, finished_at) VALUES (?, 0, ?, 'proposal', 'done', ?, ?, ?);",
                        new object?[] { newId, reg.SessionPeer.Name.ToLowerInvariant(), File.ReadAllText(draft), Db.Now(), Db.Now() });
            });
            return newId;
        });

        // The peers read these copies, so the discussion is about the text as it was when the
        // thread opened, whatever happens to the originals afterwards.
        Directory.CreateDirectory(Paths.Thread(id));
        Directory.CreateDirectory(Paths.Live(id));
        if (brainstorm != null) File.Copy(brainstorm, Path.Combine(Paths.Thread(id), "brainstorm.md"));
        else File.Copy(draft, Path.Combine(Paths.Thread(id), "draft.md"));
        Events.Write(id, "", "bridge", "state", $"Thread {id} opened: {title}");

        Console.WriteLine($"Thread {id} opened: {title}");
        Console.WriteLine($"Folder: {Paths.Thread(id)}");
        Console.WriteLine($"Peers: {Registry.Display(reg.SessionPeer.Name)} (this session), {string.Join(", ", launched.Select(p => Registry.Display(p.Name)))}");
        foreach (PeerDef p in launched.Where(p => p.PersonalAccount))
            Console.WriteLine($"Note: {Registry.Display(p.Name)} runs under a personal account. Check with {reg.Owner} before it is sent client or company work.");
        Console.WriteLine($"To watch: claude-bridge watch --thread {id}");
        Console.WriteLine(Store.Use(db => Standing(db, id, reg)));
    }

    // The step a thread is on, or was last on: proposals, a discussion round, or the check of a final proposal.
    private static (string Kind, int Round) CurrentStep(ThreadRow t) => t.Phase switch
    {
        "proposals" => ("proposal", 0),
        "discussion" => ("post", t.Round),
        _ => ("ratification", t.Finals),
    };

    // Where the thread stands and what the session peer does next. Printed after every command
    // that changes anything, so the session peer never has to work the state out for itself.
    internal static string Standing(IntPtr db, long id, Registry reg)
    {
        ThreadRow t = Store.Thread(db, id);
        if (t.RunnerPid != null) return "A step is running. Run wait.";

        string me = Registry.Display(Prompts.SessionPeerOf(Store.Peers(db, id)));
        var (kind, round) = CurrentStep(t);
        // The launched peers' posts for the step. The session peer's own is always in already.
        HashSet<string> launched = Store.Peers(db, id).Where(p => p.Launched).Select(p => p.Name).ToHashSet();
        List<PostRow> stepPosts = Store.Posts(db, id).Where(p => p.Kind == kind && p.Round == round && launched.Contains(p.Peer)).ToList();
        string ended = t.EndedBy switch
        {
            "settled" => " (every point was settled)",
            "stable" => " (nothing moved in that round)",
            "limit" => " (the round limit was reached with positions still moving)",
            _ => "",
        };
        bool confirmed = stepPosts.All(p => p.Verdict == "matches");
        string failures = string.Join("; ", stepPosts.Where(p => p.Status != "done").Select(p => $"{Registry.Display(p.Peer)} {p.Status.Replace('_', ' ')}: {p.Error}"));
        const string retry = "Nothing was counted. Run start-round --retry to try those peers again, or stop the thread. If the reason is an expired sign-in, signing in is the owner's step.";

        return t.Phase switch
        {
            "proposals" when stepPosts.Count > 0 => $"Collecting the proposals is incomplete ({failures}). {retry}",
            "proposals" => "Next: run start-round to collect the other peers' proposals.",
            "discussion" when t.Round > t.TalliedRound => $"Round {t.Round} is incomplete ({failures}). {retry}",
            "discussion" when t.Round == 0 && !t.HasBrainstorm => "Next: run start-round. The draft is your position in round 1, so you do not post.",
            "discussion" => (t.Round == 0 ? "The proposals are in (read --proposals)." : $"Round {t.Round} of at most {t.MaxRounds} is counted and the discussion continues.")
                + $" Next: write {me}'s post for round {t.Round + 1} and run start-round --post <file>.",
            "writing" when t.Finals == 0 => $"The discussion is over after round {t.TalliedRound}{ended}. Outcome: {t.Outcome}. Next: write the final proposal from the accepted points and run submit-final --final <file>.",
            "writing" => $"The check of final proposal {t.Finals} reported mismatches (read --ratification {t.Finals}). Next: correct the text and run submit-final again. Corrections used: {t.Finals - 1} of {Runner.MaxFinals - 1}.",
            "ratification" => $"The check of final proposal {t.Finals} is incomplete ({failures}). {retry}",
            "ready" => (confirmed ? $"Every peer confirmed that final proposal {t.Finals} says what was agreed."
                    : $"Final proposal {t.Finals} is UNRATIFIED: the corrections are used up and mismatches are still reported (read --ratification {t.Finals}). Pass them to {reg.Owner} as they stand.")
                + $" Outcome: {t.Outcome}{ended}. Next: report to {reg.Owner}, then run close --summary <file>.",
            _ => $"The thread is closed. Outcome: {t.Outcome}{ended}." + (t.Finals > 0 && !confirmed ? $" Final proposal {t.Finals} is unratified." : ""),
        };
    }

    // Starts the runner as a separate hidden process and records its id. Started through the
    // shell so that it does not inherit this command's output handles: with those inherited, the
    // tool that ran this command would wait for the runner to finish instead of returning at once.
    private static void StartRunner(long thread, string kind, int round)
    {
        var start = new ProcessStartInfo { FileName = Environment.ProcessPath!, UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (string arg in new[] { "run-round", "--thread", thread.ToString(), "--kind", kind, "--round", round.ToString(), "--home", Paths.Home })
            start.ArgumentList.Add(arg);
        using Process runner = Process.Start(start)!;
        long pid = runner.Id;
        Store.Use(db =>
        {
            Db.Run(db, "UPDATE threads SET runner_pid = ? WHERE id = ?;", new object?[] { pid, thread });
            return 0;
        });
    }

    private static void StartRound(Args a)
    {
        long id = a.Thread;
        Registry reg = Registry.Load();
        string kind = "";
        int round = 0;
        string? myPost = null;
        string myName = "";

        Store.Use(db =>
        {
            ThreadRow t = Store.ReleaseIfRunnerDied(db, id);
            if (t.RunnerPid != null) throw new BridgeError("A step is still running. Run wait.");
            (kind, round) = CurrentStep(t);
            List<PeerRow> peers = Store.Peers(db, id);
            myName = peers.First(p => !p.Launched).Name;

            bool incomplete = t.Phase switch
            {
                "proposals" => Store.Posts(db, id).Any(p => p.Kind == "proposal" && p.Peer != myName),
                "discussion" => t.Round > t.TalliedRound,
                "ratification" => true,
                _ => false,
            };
            if (a.Has("retry") != incomplete)
                throw new BridgeError((incomplete ? "" : "There is nothing to retry. ") + Standing(db, id, reg));
            if (incomplete || t.Phase == "proposals") return 0;
            if (t.Phase != "discussion") throw new BridgeError(Standing(db, id, reg));

            // A new discussion round. The session peer's post has to be in before the launched
            // peers start, which is what keeps the round blind: it cannot have read their posts
            // for this round, because they do not exist yet.
            round = t.Round + 1;
            bool posts = round >= 2 || t.HasBrainstorm;
            if (!posts && a.Has("post"))
                throw new BridgeError($"{Registry.Display(myName)} does not post in round 1: the draft is its position. Run start-round without --post.");
            if (posts)
            {
                myPost = File.ReadAllText(a.NeedFile("post"));
                List<string> problems = Ledger.Read(myPost, peers.First(p => !p.Launched), Store.Points(db, id)).Problems;
                if (problems.Count > 0)
                    throw new BridgeError("The post was not accepted and the round was not started:\n- " + string.Join("\n- ", problems));
            }
            Store.Tx(db, () =>
            {
                if (myPost != null)
                    Db.Run(db, "INSERT INTO posts (thread_id, round, peer, kind, status, content, started_at, finished_at) VALUES (?, ?, ?, 'post', 'done', ?, ?, ?);",
                        new object?[] { id, round, myName, myPost, Db.Now(), Db.Now() });
                Db.Run(db, "UPDATE threads SET current_round = ? WHERE id = ?;", new object?[] { round, id });
            });
            return 0;
        });

        string label = Events.Label(kind, round);
        Directory.CreateDirectory(Paths.Step(id, kind, round));
        Events.Write(id, label, "bridge", "begin", (a.Has("retry") ? "Again: " : "") + label);
        // The post is in the database and goes to the watcher's feed. It is written into the thread
        // folder with the other peers' posts, when the round is complete.
        if (myPost != null) Events.Write(id, label, myName, "post", myPost);
        StartRunner(id, kind, round);
        Console.WriteLine($"Started: {label}. Run wait.");
    }

    private static int Wait(Args a)
    {
        long id = a.Thread;
        Registry reg = Registry.Load();
        DateTime deadline = DateTime.Now.AddSeconds(a.Number("timeout", 540));
        while (true)
        {
            ThreadRow t = Store.Use(db => Store.ReleaseIfRunnerDied(db, id));
            if (t.RunnerPid == null) break;
            if (DateTime.Now >= deadline)
            {
                var (kind, round) = CurrentStep(t);
                List<PostRow> working = Store.Use(db => Store.Posts(db, id)).Where(p => p.Kind == kind && p.Round == round && p.Status == "running").ToList();
                Console.WriteLine($"Still working on {Events.Label(kind, round)}: {string.Join(", ", working.Select(p => Registry.Display(p.Peer)))}. Run wait again.");
                return 2;
            }
            Thread.Sleep(2000);
        }

        Store.Use(db =>
        {
            // The step that last ran is the one the newest launched post belongs to.
            List<PostRow> posts = Store.Posts(db, id);
            HashSet<string> launched = Store.Peers(db, id).Where(p => p.Launched).Select(p => p.Name).ToHashSet();
            if (posts.LastOrDefault(p => launched.Contains(p.Peer)) is PostRow last)
            {
                PrintPosts(id, posts.Where(p => p.Kind == last.Kind && p.Round == last.Round && launched.Contains(p.Peer)));
                if (last.Kind == "post") Console.WriteLine("\n" + Ledger.Table(db, id, reg.Owner));
            }
            Console.WriteLine("\n" + Standing(db, id, reg));
            return 0;
        });
        return 0;
    }

    private static void PrintPosts(long thread, IEnumerable<PostRow> posts)
    {
        foreach (PostRow p in posts)
        {
            // The file is there once the step is complete; until then the post is only in the database.
            string file = Path.Combine(Paths.Step(thread, p.Kind, p.Round), p.Peer + ".post.md");
            Console.WriteLine($"\n===== {Registry.Display(p.Peer)}, {Events.Label(p.Kind, p.Round)}{(File.Exists(file) ? $"  ({file})" : "")} =====");
            Console.WriteLine(p.Status switch
            {
                "done" => p.Content.Trim(),
                "running" => "(still working)",
                _ => $"({p.Status.Replace('_', ' ')}: {p.Error})",
            });
            Console.WriteLine($"===== end of {Registry.Display(p.Peer)}'s post =====");
        }
    }

    private static void Status(Args a)
    {
        long id = a.Thread;
        Registry reg = Registry.Load();
        Store.Use(db =>
        {
            ThreadRow t = Store.ReleaseIfRunnerDied(db, id);
            Console.WriteLine($"Thread {t.Id}: {t.Title}");
            Console.WriteLine($"Phase: {t.Phase}. Started from: {(t.HasBrainstorm ? "independent proposals" : "a single draft")}. Rounds counted: {t.TalliedRound} of at most {t.MaxRounds}." + (t.Outcome != null ? $" Outcome: {t.Outcome}." : ""));
            Console.WriteLine("\n" + Ledger.Table(db, id, reg.Owner));
            Console.WriteLine("\n" + Standing(db, id, reg));
            return 0;
        });
    }

    private static void Read(Args a)
    {
        long id = a.Thread;
        List<PostRow> posts = Store.Use(db => Store.Posts(db, id));
        PrintPosts(id,
            a.Has("proposals") ? posts.Where(p => p.Kind == "proposal")
            : a.Has("round") ? posts.Where(p => p.Kind == "post" && p.Round == a.Number("round", 0))
            : a.Has("ratification") ? posts.Where(p => p.Kind == "ratification" && p.Round == a.Number("ratification", 0))
            : posts);
    }

    private static void SubmitFinal(Args a)
    {
        long id = a.Thread;
        Registry reg = Registry.Load();
        string final = a.NeedFile("final");
        int number = Store.Use(db =>
        {
            ThreadRow t = Store.ReleaseIfRunnerDied(db, id);
            if (t.Phase != "writing") throw new BridgeError(Standing(db, id, reg));
            Db.Run(db, "UPDATE threads SET finals = ?, phase = 'ratification' WHERE id = ?;", new object?[] { t.Finals + 1, id });
            return t.Finals + 1;
        });

        // Each submitted version is kept, so a correction can be compared with what it corrected.
        File.Copy(final, Path.Combine(Paths.Thread(id), $"final-{number}.md"), overwrite: true);
        string label = Events.Label("ratification", number);
        Events.Write(id, label, "bridge", "begin", label);
        Events.Write(id, label, Store.Use(db => Prompts.SessionPeerOf(Store.Peers(db, id))), "post", File.ReadAllText(final));
        StartRunner(id, "ratification", number);
        Console.WriteLine($"Started: {label}. Run wait.");
    }

    private static void Close(Args a)
    {
        long id = a.Thread;
        Registry reg = Registry.Load();
        string summary = File.ReadAllText(a.NeedFile("summary"));
        Store.Use(db =>
        {
            ThreadRow t = Store.ReleaseIfRunnerDied(db, id);
            if (t.Phase != "ready") throw new BridgeError("Not closed. " + Standing(db, id, reg));
            Db.Run(db, "UPDATE threads SET phase = 'closed', summary = ?, closed_at = ? WHERE id = ?;", new object?[] { summary, Db.Now(), id });
            Console.WriteLine(Standing(db, id, reg));
            return 0;
        });
        Events.Write(id, "", "bridge", "closed", "The thread is closed.");
    }

    private static void Stop(Args a)
    {
        long id = a.Thread;
        Store.Use(db =>
        {
            ThreadRow t = Store.ReleaseIfRunnerDied(db, id);
            if (t.Phase == "closed") throw new BridgeError("The thread is already closed.");
            if (t.RunnerPid != null)
            {
                // The runner and the peers' tools it launched.
                using Process runner = Process.GetProcessById((int)t.RunnerPid.Value);
                runner.Kill(entireProcessTree: true);
                runner.WaitForExit();
            }
            Db.Run(db, "UPDATE posts SET status = 'failed', error = 'The thread was stopped.', finished_at = ? WHERE thread_id = ? AND status = 'running';", new object?[] { Db.Now(), id });
            // A discussion that had already reached its outcome keeps it; one that had not is recorded as stopped.
            Db.Run(db, "UPDATE threads SET phase = 'closed', outcome = COALESCE(outcome, 'stopped'), runner_pid = NULL, closed_at = ? WHERE id = ?;", new object?[] { Db.Now(), id });
            return 0;
        });
        Events.Write(id, "", "bridge", "closed", "The thread was stopped.");
        Console.WriteLine($"Thread {id} is stopped and closed.");
    }
}
