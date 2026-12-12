using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace ClaudeBridge;

// phase: proposals | discussion | writing | ratification | ready | closed
// outcome: consensus | majority | unresolved | stopped
// ended_by (why the discussion was over): settled | stable | limit
internal sealed record ThreadRow(long Id, string Title, bool HasBrainstorm, string? ProjectDir, int MaxRounds,
    int Round, int TalliedRound, string Phase, string? Outcome, int Finals, long? RunnerPid, string? EndedBy, bool Held);

internal sealed record PeerRow(string Name, string Letter, bool Launched, string? Effort, string? SessionId);

// kind: proposal | post | ratification.  status: running | done | failed | timed_out
internal sealed record PostRow(long Id, int Round, string Peer, string Kind, string Status, string Content, string? Error, string? Verdict);

// kind: fact | judgment | owner
// status: open | accepted | verified | withdrawn | replaced | accepted_by_majority | rejected_by_majority
//         | partly_checked | disputed | unverified | unresolved | not_reviewed | owner
internal sealed record PointRow(string Id, string Author, string Kind, int RoundRaised, string Statement, string? Replaces, string Status);

internal sealed record VoteRow(string PointId, string Peer, int Round, string Vote, string Reason);

// A folder a launched peer may read in one thread, besides its standing folders.
internal sealed record GrantRow(string Peer, string Path, string GrantedAt);

// The bridge's own database, bridge.db in its home folder. It is a separate file from Claude's
// memory database so that the bridge installs on a machine that has no memory system.
internal static class Store
{
    // One statement per item: the prepare call compiles only the first statement of its text.
    private static readonly string[] Schema =
    {
@"CREATE TABLE IF NOT EXISTS threads (
  id              INTEGER PRIMARY KEY AUTOINCREMENT,
  title           TEXT NOT NULL,
  draft_path      TEXT NOT NULL,               -- where the session peer keeps its draft; the thread folder holds a copy
  brainstorm_path TEXT,                        -- set = independent start: every peer writes its own proposal first
  project_dir     TEXT,                        -- folder launched peers start in; NULL = the thread folder
  max_rounds      INTEGER NOT NULL,
  current_round   INTEGER NOT NULL DEFAULT 0,  -- the last discussion round that was started
  tallied_round   INTEGER NOT NULL DEFAULT 0,  -- the last round whose points and votes were counted
  phase           TEXT NOT NULL,
  outcome         TEXT,
  ended_by        TEXT,                        -- why the discussion was over: settled | stable | limit
  finals          INTEGER NOT NULL DEFAULT 0,  -- how many final proposals have been submitted
  runner_pid      INTEGER,                     -- set while a step is running
  summary         TEXT,
  created_at      TEXT NOT NULL,
  closed_at       TEXT
)",
@"CREATE TABLE IF NOT EXISTS thread_peers (
  thread_id   INTEGER NOT NULL REFERENCES threads(id),
  peer        TEXT NOT NULL COLLATE NOCASE,
  letter      TEXT NOT NULL,                   -- the prefix of its point ids
  launched    INTEGER NOT NULL,                -- 1 = the bridge launches it; 0 = the session peer
  effort      TEXT,
  session_id  TEXT,                            -- a launched peer's own conversation id, saved only after a turn that succeeded
  PRIMARY KEY (thread_id, peer)
)",
@"CREATE TABLE IF NOT EXISTS posts (
  id            INTEGER PRIMARY KEY AUTOINCREMENT,
  thread_id     INTEGER NOT NULL REFERENCES threads(id),
  round         INTEGER NOT NULL,              -- 0 for proposals; the round; or which final is being checked
  peer          TEXT NOT NULL COLLATE NOCASE,
  kind          TEXT NOT NULL,
  status        TEXT NOT NULL,
  content       TEXT NOT NULL DEFAULT '',
  error         TEXT,                          -- why it failed, in the tool's own words
  verdict       TEXT,                          -- ratification only: matches | mismatch
  input_tokens  INTEGER,                       -- as the tool reports them: a running total for the
  output_tokens INTEGER,                       -- peer's whole conversation so far, not for this turn
  started_at    TEXT NOT NULL,
  finished_at   TEXT
)",
@"CREATE TABLE IF NOT EXISTS points (
  thread_id     INTEGER NOT NULL REFERENCES threads(id),
  point_id      TEXT NOT NULL COLLATE NOCASE,  -- e.g. A-3
  author        TEXT NOT NULL COLLATE NOCASE,
  kind          TEXT NOT NULL,
  round_raised  INTEGER NOT NULL,
  statement     TEXT NOT NULL,
  replaces      TEXT,                          -- the point this one is offered in place of
  status        TEXT NOT NULL,
  settled_round INTEGER,
  PRIMARY KEY (thread_id, point_id)
)",
@"CREATE TABLE IF NOT EXISTS votes (
  thread_id  INTEGER NOT NULL,
  point_id   TEXT NOT NULL COLLATE NOCASE,
  peer       TEXT NOT NULL COLLATE NOCASE,
  round      INTEGER NOT NULL,
  vote       TEXT NOT NULL,                    -- accept | reject | abstain
  reason     TEXT NOT NULL,
  PRIMARY KEY (thread_id, point_id, peer, round)
)",
@"CREATE TABLE IF NOT EXISTS grants (
  thread_id   INTEGER NOT NULL REFERENCES threads(id),
  peer        TEXT NOT NULL COLLATE NOCASE,
  path        TEXT NOT NULL COLLATE NOCASE,   -- a folder, resolved to where it really is
  granted_at  TEXT NOT NULL,
  PRIMARY KEY (thread_id, peer, path)
)",
    };

    public static void Init()
    {
        Directory.CreateDirectory(Paths.Home);
        Db.With(Paths.Database, create: true, db =>
        {
            // Write-ahead logging lets the watcher's and the session peer's reads go on while the
            // runner writes. The setting is stored in the file, so it is only ever needed here.
            Db.Run(db, "PRAGMA journal_mode = WAL;");
            foreach (string table in Schema) Db.Run(db, table);
            // A column added since the first version. A database made before it gets it here.
            bool hasEndedBy = false;
            Db.Run(db, "SELECT 1 FROM pragma_table_info('threads') WHERE name = 'ended_by';", null, _ => hasEndedBy = true);
            if (!hasEndedBy) Db.Run(db, "ALTER TABLE threads ADD COLUMN ended_by TEXT;");
            // Set while a complete step is held back because a peer asked for read access.
            bool hasHeld = false;
            Db.Run(db, "SELECT 1 FROM pragma_table_info('threads') WHERE name = 'held';", null, _ => hasHeld = true);
            if (!hasHeld) Db.Run(db, "ALTER TABLE threads ADD COLUMN held INTEGER NOT NULL DEFAULT 0;");
            return 0;
        });
    }

    public static T Use<T>(Func<IntPtr, T> work)
    {
        if (!File.Exists(Paths.Database))
            throw new BridgeError($"There is no bridge database at {Paths.Database}. Run: claude-bridge init");
        return Db.With(Paths.Database, create: false, work);
    }

    // Everything inside happens, or none of it does. IMMEDIATE takes the write lock up front, so
    // two commands cannot both read the same state and then both act on it.
    public static void Tx(IntPtr db, Action work)
    {
        Db.Run(db, "BEGIN IMMEDIATE;");
        try
        {
            work();
            Db.Run(db, "COMMIT;");
        }
        catch
        {
            Db.Exec(db, "ROLLBACK;");
            throw;
        }
    }

    public static ThreadRow Thread(IntPtr db, long id)
    {
        ThreadRow? t = null;
        Db.Run(db, "SELECT id, title, brainstorm_path, project_dir, max_rounds, current_round, tallied_round, phase, outcome, finals, runner_pid, ended_by, held FROM threads WHERE id = ?;",
            new object?[] { id },
            s => t = new ThreadRow(Db.Long(s, 0), Db.Text(s, 1)!, Db.Text(s, 2) != null, Db.Text(s, 3), (int)Db.Long(s, 4),
                (int)Db.Long(s, 5), (int)Db.Long(s, 6), Db.Text(s, 7)!, Db.Text(s, 8), (int)Db.Long(s, 9),
                Db.IsNull(s, 10) ? null : Db.Long(s, 10), Db.Text(s, 11), Db.Long(s, 12) == 1));
        return t ?? throw new BridgeError($"There is no thread {id}.");
    }

    public static List<PeerRow> Peers(IntPtr db, long id)
    {
        var list = new List<PeerRow>();
        Db.Run(db, "SELECT peer, letter, launched, effort, session_id FROM thread_peers WHERE thread_id = ? ORDER BY launched, peer;",
            new object?[] { id },
            s => list.Add(new PeerRow(Db.Text(s, 0)!, Db.Text(s, 1)!, Db.Long(s, 2) == 1, Db.Text(s, 3), Db.Text(s, 4))));
        return list;
    }

    public static List<PostRow> Posts(IntPtr db, long id)
    {
        var list = new List<PostRow>();
        Db.Run(db, "SELECT id, round, peer, kind, status, content, error, verdict FROM posts WHERE thread_id = ? ORDER BY id;",
            new object?[] { id },
            s => list.Add(new PostRow(Db.Long(s, 0), (int)Db.Long(s, 1), Db.Text(s, 2)!, Db.Text(s, 3)!, Db.Text(s, 4)!, Db.Text(s, 5) ?? "", Db.Text(s, 6), Db.Text(s, 7))));
        return list;
    }

    public static List<PointRow> Points(IntPtr db, long id)
    {
        var list = new List<PointRow>();
        Db.Run(db, "SELECT point_id, author, kind, round_raised, statement, replaces, status FROM points WHERE thread_id = ? ORDER BY round_raised, substr(point_id, 1, 1), CAST(substr(point_id, 3) AS INTEGER);",
            new object?[] { id },
            s => list.Add(new PointRow(Db.Text(s, 0)!, Db.Text(s, 1)!, Db.Text(s, 2)!, (int)Db.Long(s, 3), Db.Text(s, 4)!, Db.Text(s, 5), Db.Text(s, 6)!)));
        return list;
    }

    public static List<VoteRow> Votes(IntPtr db, long id)
    {
        var list = new List<VoteRow>();
        Db.Run(db, "SELECT point_id, peer, round, vote, reason FROM votes WHERE thread_id = ? ORDER BY round;",
            new object?[] { id },
            s => list.Add(new VoteRow(Db.Text(s, 0)!, Db.Text(s, 1)!, (int)Db.Long(s, 2), Db.Text(s, 3)!, Db.Text(s, 4) ?? "")));
        return list;
    }

    public static List<GrantRow> Grants(IntPtr db, long id)
    {
        var list = new List<GrantRow>();
        Db.Run(db, "SELECT peer, path, granted_at FROM grants WHERE thread_id = ? ORDER BY peer, granted_at;",
            new object?[] { id },
            s => list.Add(new GrantRow(Db.Text(s, 0)!, Db.Text(s, 1)!, Db.Text(s, 2)!)));
        return list;
    }

    // A runner that died mid-step (the machine slept, the session was closed) leaves its posts
    // marked running for ever. Any command that needs to know whether a step is still going calls
    // this first: if the saved process is gone, the posts are marked failed and the thread is free
    // again. Returns the thread as it is afterwards.
    public static ThreadRow ReleaseIfRunnerDied(IntPtr db, long id)
    {
        ThreadRow t = Thread(db, id);
        if (t.RunnerPid == null) return t;

        bool alive;
        try
        {
            // The name check covers Windows handing the same process id to some other program.
            using Process p = Process.GetProcessById((int)t.RunnerPid.Value);
            alive = !p.HasExited && p.ProcessName.Equals("claude-bridge", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            alive = false;   // no process has that id
        }
        if (alive) return t;

        Db.Run(db, "UPDATE posts SET status = 'failed', error = 'The round runner stopped before this peer finished.', finished_at = ? WHERE thread_id = ? AND status = 'running';",
            new object?[] { Db.Now(), id });
        Db.Run(db, "UPDATE threads SET runner_pid = NULL WHERE id = ?;", new object?[] { id });
        return Thread(db, id);
    }
}
