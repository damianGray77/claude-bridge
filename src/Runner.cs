using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace ClaudeBridge;

// Runs one step of a thread: launches the peers that have to act, records what they say, and
// then counts the result. It is its own process (`claude-bridge run-round`, started hidden by
// start-round and submit-final) because a step can take many minutes, far longer than the
// command that started it should stay open.
internal static class Runner
{
    // The first final proposal, and two corrections.
    public const int MaxFinals = 3;

    // rerun names the peers whose turn is run again in a step that was held for read access; null
    // for an ordinary run, which runs every launched peer whose post for the step is not in yet.
    public static int Run(long thread, string kind, int round, List<string>? rerun = null)
    {
        string label = Events.Label(kind, round);
        try
        {
            Registry reg = Registry.Load();
            Directory.CreateDirectory(Paths.Step(thread, kind, round));
            Directory.CreateDirectory(Paths.LiveStep(thread, kind, round));

            ThreadRow t = null!;
            List<PeerRow> peers = null!, toRun = null!;
            List<PointRow> points = null!;
            List<GrantRow> grants = null!;
            var prompts = new Dictionary<string, string>();
            Store.Use(db =>
            {
                t = Store.Thread(db, thread);
                peers = Store.Peers(db, thread);
                points = Store.Points(db, thread);
                grants = Store.Grants(db, thread);
                List<PostRow> posts = Store.Posts(db, thread);
                string ledger = Ledger.Table(db, thread, reg.Owner);

                // On a retry, a peer whose post for this step is already in is left alone. On a
                // rerun, only the peers named are run, and their posts are replaced.
                toRun = rerun != null
                    ? peers.Where(p => p.Launched && rerun.Contains(p.Name, StringComparer.OrdinalIgnoreCase)).ToList()
                    : peers.Where(p => p.Launched && !posts.Any(x => x.Kind == kind && x.Round == round && x.Peer == p.Name && x.Status == "done")).ToList();
                Store.Tx(db, () =>
                {
                    foreach (PeerRow p in toRun)
                    {
                        prompts[p.Name] = rerun != null && p.SessionId != null
                            ? Prompts.Rerun(kind, round, Path.Combine(Paths.Step(t.Id, kind, round), p.Name + ".prompt.md"),
                                grants.Where(g => g.Peer.Equals(p.Name, StringComparison.OrdinalIgnoreCase)).Select(g => g.Path).ToList())
                            : kind switch
                            {
                                "proposal" => Prompts.Proposal(reg, t, peers, p),
                                "post" => Prompts.Round(reg, t, peers, p, round, posts, ledger),
                                _ => Prompts.Ratify(reg, t, peers, round, ledger),
                            };
                        // The post a rerun replaces is kept in the record, beside the one that replaces it.
                        if (rerun != null && posts.FirstOrDefault(x => x.Kind == kind && x.Round == round && x.Peer == p.Name && x.Status == "done") is PostRow before)
                            File.WriteAllText(Path.Combine(Paths.LiveStep(thread, kind, round), p.Name + ".before-rerun.post.md"), before.Content);
                        Db.Run(db, "DELETE FROM posts WHERE thread_id = ? AND kind = ? AND round = ? AND peer = ?;", new object?[] { thread, kind, round, p.Name });
                        Db.Run(db, "INSERT INTO posts (thread_id, round, peer, kind, status, started_at) VALUES (?, ?, ?, ?, 'running', ?);",
                            new object?[] { thread, round, p.Name, kind, Db.Now() });
                    }
                });
                return 0;
            });

            // All the launched peers work at the same time. Neither sees the other's post for
            // this step: each was given only what existed before it began.
            Task.WaitAll(toRun.Select(p => Task.Run(() => RunPeer(reg, t, p, kind, round, prompts[p.Name], points,
                grants.Where(g => g.Peer.Equals(p.Name, StringComparison.OrdinalIgnoreCase)).Select(g => g.Path).ToList(), rerun != null))).ToArray());

            Store.Use(db =>
            {
                Finish(db, reg, thread, kind, round, toRun.Select(p => p.Name).ToList());
                return 0;
            });
            return 0;
        }
        catch (Exception e)
        {
            // This process has no window, so an error nobody records is an error nobody sees.
            File.AppendAllText(Path.Combine(Paths.Live(thread), "runner.log"), $"{Db.Now()} {label}\n{e}\n\n");
            Store.Use(db =>
            {
                Db.Run(db, "UPDATE posts SET status = 'failed', error = ?, finished_at = ? WHERE thread_id = ? AND status = 'running';",
                    new object?[] { "The round runner failed: " + e.Message, Db.Now(), thread });
                Db.Run(db, "UPDATE threads SET runner_pid = NULL WHERE id = ?;", new object?[] { thread });
                return 0;
            });
            Events.Write(thread, label, "bridge", "error", "The round runner failed: " + e.Message);
            return 1;
        }
    }

    // What follows a step once its peers are done: if every launched peer's post is in, the posts
    // are released into the thread folder and counted. holdFor names the peers that just ran: when
    // one of them asked, in an ```access block, for a folder the session peer could grant, the
    // complete step is held instead, unreleased and uncounted, until the session peer grants it
    // and runs that peer again (start-round --rerun) or releases the step as it stands
    // (start-round --release, which calls this with holdFor null). Only new requests hold a step,
    // so a request the session peer chose not to grant cannot hold it twice.
    public static void Finish(IntPtr db, Registry reg, long thread, string kind, int round, List<string>? holdFor)
    {
        ThreadRow t = Store.Thread(db, thread);
        List<PeerRow> peers = Store.Peers(db, thread);
        string label = Events.Label(kind, round);
        List<PostRow> posts = Store.Posts(db, thread).Where(p => p.Kind == kind && p.Round == round).ToList();
        bool complete = peers.Where(p => p.Launched).All(p => posts.Any(x => x.Peer == p.Name && x.Status == "done"));

        bool hold = complete && holdFor != null
            && Access.Requests(reg, posts.Where(p => holdFor.Contains(p.Peer, StringComparer.OrdinalIgnoreCase)), Covered(db, reg, t), Granted(db, t)).Any(r => r.Grant != null);
        if (hold)
        {
            Db.Run(db, "UPDATE threads SET held = 1 WHERE id = ?;", new object?[] { thread });
        }
        else if (complete)
        {
            Db.Run(db, "UPDATE threads SET held = 0 WHERE id = ?;", new object?[] { thread });
            Publish(thread, kind, round, posts);
            if (kind == "proposal")
            {
                Db.Run(db, "UPDATE threads SET phase = 'discussion' WHERE id = ?;", new object?[] { thread });
            }
            else if (kind == "post")
            {
                Ledger.Tally(db, t, round);
                Events.Write(thread, label, "bridge", "ledger", Ledger.Table(db, thread, reg.Owner));
            }
            else
            {
                // Every peer says the text matches, or the corrections have run out: either
                // way the session peer now reports to the owner. Otherwise it corrects the text.
                bool matches = posts.Where(p => p.Peer != Prompts.SessionPeerOf(peers)).All(p => p.Verdict == "matches");
                Db.Run(db, "UPDATE threads SET phase = ? WHERE id = ?;", new object?[] { matches || round >= MaxFinals ? "ready" : "writing", thread });
            }
        }
        Db.Run(db, "UPDATE threads SET runner_pid = NULL WHERE id = ?;", new object?[] { thread });
        Events.Write(thread, label, "bridge", "state", Commands.Standing(db, thread, reg));
    }

    // The folders each peer can read now, apart from what it asks for: the thread's folders, its
    // standing folders and the thread's grants to it.
    public static Func<string, List<string>> Covered(IntPtr db, Registry reg, ThreadRow t)
    {
        List<GrantRow> grants = Store.Grants(db, t.Id);
        return peer =>
        {
            var dirs = new List<string> { Paths.Thread(t.Id) };
            if (t.ProjectDir != null) dirs.Add(t.ProjectDir);
            if (reg.Peers.FirstOrDefault(d => d.Name.Equals(peer, StringComparison.OrdinalIgnoreCase)) is PeerDef def)
                dirs.AddRange(def.Standing.Select(Access.Expand));
            dirs.AddRange(grants.Where(g => g.Peer.Equals(peer, StringComparison.OrdinalIgnoreCase)).Select(g => g.Path));
            return dirs;
        };
    }

    // The thread's grants to each peer.
    public static Func<string, List<string>> Granted(IntPtr db, ThreadRow t)
    {
        List<GrantRow> grants = Store.Grants(db, t.Id);
        return peer => grants.Where(g => g.Peer.Equals(peer, StringComparison.OrdinalIgnoreCase)).Select(g => g.Path).ToList();
    }

    // A step's texts go into the thread folder only now, when every peer's is in: each peer's post,
    // the session peer's included, and what each launched peer's tool printed. Until this moment
    // they were in the database and the live folder, where no peer is told to look.
    private static void Publish(long thread, string kind, int round, List<PostRow> posts)
    {
        string step = Paths.Step(thread, kind, round), live = Paths.LiveStep(thread, kind, round);
        foreach (PostRow p in posts) File.WriteAllText(Path.Combine(step, p.Peer + ".post.md"), p.Content);
        if (Directory.Exists(live))
        {
            foreach (string file in Directory.GetFiles(live)) File.Move(file, Path.Combine(step, Path.GetFileName(file)), overwrite: true);
            Directory.Delete(live);
        }
    }

    private static void RunPeer(Registry reg, ThreadRow t, PeerRow me, string kind, int round, string promptText, List<PointRow> points, List<string> grants, bool rerun)
    {
        PeerDef def = reg.Peer(me.Name);
        string label = Events.Label(kind, round);
        // The prompt is the bridge's own text and the peer has to read it, so it is in the thread
        // folder. What the peer's tool writes while it works goes to the live folder. A rerun's
        // files are kept apart from the first run's.
        string name = me.Name + (rerun ? ".rerun" : "");
        string promptBase = Path.Combine(Paths.Step(t.Id, kind, round), name);
        string fileBase = Path.Combine(Paths.LiveStep(t.Id, kind, round), name);
        string effort = me.Effort ?? def.Effort;
        // In the project folder when one was given, so the peer can read the code the proposal is about.
        string startDir = t.ProjectDir ?? Paths.Thread(t.Id);
        LaunchAccess access = Access.ForLaunch(reg, def, grants, startDir, Paths.Thread(t.Id));
        Action<string, string> emit = (eventKind, text) => Events.Write(t.Id, label, me.Name, eventKind, text);
        if (access.Dirs.Count > 0 && grants.Count > 0)
            emit("info", "May also read, by grant: " + string.Join(", ", grants));

        // The instructions go in a file and the command line only points at it: a round's prompt
        // holds the other peers' whole posts, and Windows caps a command line at about 32,000 characters.
        File.WriteAllText(promptBase + ".prompt.md", promptText);
        TurnResult r = Launcher.RunTurn(def, effort, me.SessionId, startDir, Paths.Thread(t.Id),
            $"Read the file {promptBase}.prompt.md and follow the instructions in it exactly.", fileBase, access, emit);

        // A reply the bridge cannot read is asked for once more, blocks only. If the blocks are
        // still incomplete after that, the missing votes are simply missing.
        if (r.Status == "done" && kind != "proposal")
        {
            List<string> problems = kind == "post" ? Ledger.Read(r.Reply, me, points).Problems
                : Ledger.ReadRatify(r.Reply) == null ? new List<string> { "There is no ratify block." }
                : new List<string>();
            if (problems.Count > 0)
            {
                emit("info", "The bridge asked for the closing blocks again: " + string.Join(" ", problems));
                File.WriteAllText(promptBase + ".followup.prompt.md", Prompts.FollowUp(kind, problems));
                TurnResult again = Launcher.RunTurn(def, effort, r.SessionId, startDir, Paths.Thread(t.Id),
                    $"Read the file {promptBase}.followup.prompt.md and follow the instructions in it exactly.", fileBase + ".followup", access, emit);
                if (again.Status == "done") r.Reply = r.Reply.TrimEnd() + "\n\n" + again.Reply;
                if (again.Status == "done") (r.InputTokens, r.OutputTokens) = (again.InputTokens, again.OutputTokens);
            }
        }

        string? verdict = null;
        if (r.Status == "done" && kind == "ratification")
        {
            if (Ledger.ReadRatify(r.Reply) is { } check) verdict = check.Verdict;
            else
            {
                r.Status = "failed";
                r.Error = "The reply had no ratify block, even when asked again.";
            }
        }

        Store.Use(db =>
        {
            Db.Run(db, "UPDATE posts SET status = ?, content = ?, error = ?, verdict = ?, input_tokens = ?, output_tokens = ?, finished_at = ? WHERE thread_id = ? AND kind = ? AND round = ? AND peer = ?;",
                new object?[] { r.Status, r.Reply, r.Error, verdict, r.InputTokens, r.OutputTokens, Db.Now(), t.Id, kind, round, me.Name });
            // The conversation id is kept only while the peer's turns succeed. After a failure the
            // next attempt starts a new conversation and is given the whole history, instead of
            // resuming one that may be dead.
            Db.Run(db, "UPDATE thread_peers SET session_id = ? WHERE thread_id = ? AND peer = ?;",
                new object?[] { r.Status == "done" ? r.SessionId : null, t.Id, me.Name });
            return 0;
        });
        emit("end", r.Status == "done" ? "done" : $"{r.Status}: {r.Error}");
    }
}
