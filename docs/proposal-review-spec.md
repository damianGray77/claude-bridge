# claude-bridge: how the proposal discussion works

This is the design document for the proposal discussion in `claude-bridge`. It describes the
program as it is built. Section 9 says where its rules came from and names the one proposed
change that is not built.

In the examples the peers are Claude (the owner's own Claude Code session, whatever model it
runs), Astra (an OpenAI model reached through the Codex command-line tool) and Neon (a Google
model reached through the Antigravity command-line tool, `agy`). The registry also has Fable,
a Claude model launched through Claude Code as a peer of its own: a separate process and
conversation, independent of the owner's session. It is turned off until the owner's plan
includes the model, and takes part like Astra and Neon once it is turned on. "The owner" is
the person the discussion is for.

## 1. What this is for

When the owner wants a design proposal examined by more than one AI model, the usual way is
to carry it between them by hand: copy the proposal out of one tool, paste it into another,
copy the reply back, and repeat. `claude-bridge` removes the owner from that loop.

The workflow:

1. The owner brainstorms with Claude.
2. The owner asks Claude for a proposal built from that conversation.
3. Claude, Astra and Neon each write a proposal from the same conversation, without seeing
   each other's.
4. The three discuss in rounds, with arguments, checks and corrections, until the discussion
   stops moving.
5. Claude writes the final proposal, the others check that it says what was agreed, and
   Claude reports to the owner what changed and what is still open.
6. The owner can watch the whole exchange as it happens.

Two rules sit over all of it:

- **No arbiter.** The peers are equal. Claude writes the final text, but a program counts the
  votes and decides when the discussion is over. No peer does.
- **It has to travel.** The same setup installs on another machine from a clone of the
  repository, with an installer and a Claude Code skill.

## 2. Terms

- **Peer**: one of the participants. All have the same voice and the same one vote.
- **Session peer** and **launched peers**: a difference in mechanics, not in rank. Claude is
  already running in the owner's session and takes part from there. The others are not
  running anywhere, so the bridge launches them.
- **Launch**: start a model's command-line tool with no window, give it one prompt, and
  collect what it prints. The tool runs one turn and exits.
- **Resume**: launch a peer again and tell it to continue an earlier conversation by that
  conversation's id, so it remembers the earlier rounds.
- **Thread**: one discussion from start to finish.
- **Brainstorm**: the conversation between the owner and the session peer, word for word.
- **Proposal**: what one peer writes from the brainstorm before seeing any other proposal.
- **Round**: one cycle in which every peer posts once, without seeing what the others post in
  that round.
- **Post**: one peer's contribution to a round: an argument in ordinary prose, then two short
  fixed-format blocks with its points and its votes.
- **Point**: one thing a peer wants changed, kept or decided, with an id such as `A-3`
  (Astra's third point) and a kind.
- **Vote**: a peer's `accept`, `reject` or `abstain` on a point, with a reason. A peer can
  `withdraw` a point of its own.
- **Ledger**: the list of points and votes, kept by the program.
- **Ratification**: the check of the final proposal by the peers who did not write it. It
  checks that the text is faithful to the ledger, not that the peers like the result.

## 3. How a discussion runs

A thread starts in one of two ways, and `open` has to be told which. It refuses to open a
thread that names neither or both, so that leaving something out never selects the way in
which one peer's text frames the discussion.

**Independent start** (`--brainstorm FILE`). This is the normal way.

1. Claude writes its own proposal and opens the thread with it and with the brainstorm. The
   brainstorm is taken from the session's own record by the `transcript` command, so no peer
   summarises it. Claude's proposal is recorded at that moment, before any other peer is
   launched.
2. **Proposals.** The bridge launches the other peers at the same time. Each reads the
   brainstorm and writes its own proposal. None is shown another peer's proposal. All the
   proposals, Claude's included, are put in the thread folder together when the last one is in.
3. **Round 1.** All three read all three proposals and post. Each says where the proposals
   differ and raises points. One of each peer's points names the proposal that should be the
   starting text of the final proposal. The starting text gives the final proposal its order
   and its explanations and nothing more, so a peer raises a point for everything it wants the
   final proposal to commit to that the owner did not ask for.
4. **Round 2 onward.** All three post again: they answer each other, vote on every open
   point, and may raise new points.

**Review of one draft** (`--single-draft`). For a text that already exists and needs
checking, not rethinking. There is no proposals step. In round 1 the launched peers post on
the draft, and the session peer does not post, because the draft is its position. From round
2 all three post.

In both, the session peer hands in its post for a round before the launched peers are
started. It therefore never sees their posts for that round before writing its own. The
order enforces this, not the peer's restraint. A step's posts are put in the thread folder,
where the peers are told to read, only when every peer's post for that step is in (section
5.5).

After each round the bridge counts the votes. When the discussion is over (section 4), Claude
writes the final proposal, the other peers check it, and Claude reports and closes the thread.

## 4. What decides things

The discussion does not aim at agreement. Agreement between models is weak evidence: they
share blind spots, they tend to give way to a confident argument, and whoever writes first
frames what the others think. The rules are built to find what holds up and to report
honestly where the peers ended.

**Points have a kind.**

- `fact`: something that can be checked, such as what a file says or what a program does.
  The sentence has to say what its author checked and where, after the word "checked": a
  file and line, a command and its output, a link. A fact point without that part is refused.
  The program can see that a check is cited. It cannot judge whether the check proves the
  point. That is for the other peers.
- `judgment`: a choice between reasonable options.
- `owner`: a question only the owner can answer. The peers do not settle these.

**Votes have a reason.** A vote is `accept`, `reject` or `abstain`.

- An accept says what was checked or what persuaded. On a fact point it says what was checked
  and where.
- A reject names what is wrong: a concrete case where the point fails, or evidence against it.
- An abstain is for a peer that cannot check a point, for example because the check needs a
  command its tool may not run. It says why. It counts as neither an accept nor a reject, and
  it does not lower the number a majority needs.

A vote with no reason is refused. The program checks only that a reason is there. Whether it
is a good reason is for the other peers and the owner to judge. A peer cannot vote against
its own point. It withdraws it.

**During the discussion:**

- A judgment point is accepted, and a fact point is verified, as soon as every other peer's
  latest vote on it is `accept`. Its author's accept is implied. One abstain keeps a point
  open.
- A peer can withdraw its own point.
- A point can be offered in place of another by ending it with `(replaces A-1)`. This is how
  a peer corrects a point, says a point has the wrong kind, or challenges one that is already
  accepted. When the new point is accepted, the one it replaces is retired. Until then the
  older point stands, and while the new one is unsettled the ledger marks the older one
  CHALLENGED.
- Evidence that matters is raised as a fact point of its own that names the point it bears
  on. Evidence left in prose or in a vote's reason does not count as movement, so the others
  might never get a round in which to answer it. There is no separate record of evidence.
- When points raised in the same round say the same thing, the one whose id comes first
  stays: letters in alphabetical order, then the lower number. The authors of the others
  withdraw theirs. The rule is fixed in advance because the authors cannot see each other in
  that round, and two peers each giving way to the other would lose the point.
- A round is counted only when every launched peer's post for it arrived. A round where a
  peer failed settles nothing until that peer has been run again.

**The discussion is over** in one of three ways, and the result says which:

- *settled*: no point is open and none was raised in the round;
- *stable*: a round passed in which nothing moved;
- *limit*: the round limit was reached with positions still moving (4 rounds unless the
  thread sets another).

"Moved" means a new point that is not an owner point, a withdrawal, a first vote on a point,
or a vote that differs from that peer's previous vote on it. The discussion does not wait
for everyone to agree, so nobody is pushed to give way.

**What is still open at the end:**

- A judgment point goes to the majority of all the peers, with its author counted as an
  accept. It is recorded as accepted by majority or rejected by majority, and the dissenting
  vote and its reason stay with it. With no majority either way it is unresolved.
- A fact point is never decided by counting. It is *disputed* if a reject stands, *partly
  checked* if at least one other peer accepted it and the rest abstained, and *unverified* if
  no other peer accepted it. Every peer's position is shown with it.
- A point raised in the last round is *not reviewed*: no peer had a round in which to answer
  it.
- An owner point goes to the owner.

**The thread's outcome** is `unresolved` when any point ended disputed, unverified or
unresolved; otherwise `majority` when any point was settled by majority or ended partly
checked; otherwise `consensus`. A point that was not reviewed does not change the outcome,
because nothing about it was disputed. A thread ended early is `stopped`.

## 5. Design

### 5.1 The pieces

Everything is one program, `claude-bridge.exe`. Given a command name as its first argument it
is the discussion tool. Claude drives it through a Claude Code skill whose script runs its
commands. Two commands are long-lived:

- **The round runner** (`run-round`), started in the background by `start-round`. It launches
  the launched peers, records what they say, counts the round, and exits. It is a separate,
  hidden process so that a step is not tied to one command: peers can take many minutes, and
  `start-round` returns at once.
- **The watcher** (`watch`), run in a terminal. It prints the discussion as it happens and
  only reads.

Started without a command name, the program is the original claude-bridge tool server
(section 10).

It is a command-line tool and a skill, not more tools on a tool server, because nothing then
has to be registered with Claude on each machine, any agent that can run a command can use
it, and a command is not held open by a running session.

There are no packages. Processes are started with .NET's own `System.Diagnostics.Process`.
The database is SQLite, reached through Windows' own `winsqlite3.dll`.

### 5.2 The source

| File | What it holds |
|---|---|
| `Program.cs` | The entry point: a command name goes to the discussion tool, anything else to the tool server. |
| `Commands.cs` | Every command, and the line that says where a thread stands and what comes next. |
| `Store.cs` | The database tables and the reads of them. |
| `Registry.cs` | Loading and checking the peer registry. |
| `Launcher.cs` | Starting one peer for one turn and reading its output, and the event file. |
| `Ledger.cs` | Reading the points and votes blocks, counting a round, and printing the ledger. |
| `Prompts.cs` | The rules every peer is given, and the prompt for each kind of step. |
| `Runner.cs` | Running one step for every launched peer and applying the result. |
| `Watcher.cs` | The live view. |
| `Db.cs` | Paths, the SQLite calls, and small shared pieces. |
| `McpServer.cs` | The original tool server. |

### 5.3 The peer registry

`agents.json` in the bridge's home folder names the owner, the session peer, and each
launched peer with how to launch it. It is a file, not a database table, because it holds
program paths and command-line flags that differ between machines and are easier to correct
by hand. Comments are allowed in it.

Each launched peer has: a name, the letter used in its point ids, the model, a note of which
account its tool is signed in with, a `personalAccount` mark, the output format its tool
prints, the program path, a default effort, a time limit per turn, any environment variables,
instructions text, and two argument lists: one for a first launch and one for a resume.
Optionally it has `clearEnv`, prefixes of inherited environment variables to remove before
its own are set, and `enabled` with `disabledReason`; and, for reading (5.13), `standing`
(folders it may always read), `grantable` (a narrower list of folders it may be granted),
`settings` (the settings its tool is launched with) and `deny` (paths it must never read). A peer with `"enabled": false` stays
in the registry but is not launched: `open` leaves it out by default and refuses it by name,
giving the reason, and `peers` lists it as turned off.

The session peer's name must differ from every launched peer's. A thread records its session
peer's name when it opens and keeps it, so renaming the session peer in the registry does not
change a thread already open.

The shipped entries set each tool's highest ordinary effort, `xhigh`, and 45 minutes per
turn. A peer here thinks and audits, so depth is worth more than speed, and a turn that hits
its time limit is lost and has to be run again from the start. `--effort` on `open` overrides
the effort for one thread. The session peer's effort is the setting of the session it runs
in, which the bridge cannot change.

In the argument lists these parts are filled in for each launch: `{effort}`,
`{instructions}`, `{startDir}`, `{readDir}`, `{replyFile}`, `{prompt}`, `{sessionId}`,
`{timeoutSeconds}`, `{home}`, `{settings}` (the path of a settings file written for that
launch) and `{grants}` (an argument by itself, which becomes one argument per standing or
granted folder, or none). `{startDir}` is the thread's project folder, or the thread
folder when there is none; `{readDir}` is the thread folder, where the peer's instructions
are. Each list item is passed to the tool as one argument, so nothing needs quoting.

Three output formats are understood: `codex-json` (the Codex CLI's `exec --json`),
`agy-stream-json` (the Antigravity CLI's `--output-format stream-json`) and
`claude-stream-json` (Claude Code's `-p --output-format stream-json --verbose`). Another
model is a new registry entry if its tool prints one of these, and a small piece of new code
otherwise.

What the shipped entries encode, each found by testing:

- Programs are called by full path. A session that was open before a tool was installed does
  not see it on PATH.
- The prompt on the command line only says "read this file and follow it". Windows limits a
  command line to about 32,000 characters, and a round's prompt holds other peers' full posts.
- A peer's standard input is closed at once, so a tool that waits on it does not hang.
- Codex is launched with `-s read-only`, which is what stops it changing files. A resumed
  conversation keeps that setting. `--search` must come before the subcommand.
- Codex loads the user's global instructions and hooks even when a program launches it. The
  entry sets an environment variable that marks the run as automated and passes instructions
  telling it to ignore any standing instruction to run start-up scripts or write to a store.
  Both are in the registry, not in the program, because they depend on the machine's own
  Codex setup.
- The Antigravity CLI is not read-only unless told to be. It is launched with settings that
  deny file writes and commands: the peer's `settings` in the registry, written to a file for
  each launch (`{settings}`) with the deny rules described in 5.13 added. The file applies to
  that one launch, so it is passed every time. Its "plan" mode is not used: it writes a plan
  document instead of answering. (Registries written before 5.13 pass `neon-readonly.json`.)
- The Antigravity CLI's reading cannot be confined (version 1.5.29). Reads are allowed
  everywhere unless denied, so an allow rule changes nothing; a deny rule outranks an allow,
  so "deny everything but this" cannot be written; its `strict` mode refuses every read, even
  one with an exact allow rule, and ends a headless turn with no output. A deny rule names a
  folder (refusing everything in it) or a file, and the turn goes on after the refusal. A rule
  with a pattern in it (`read_file(**/.env)`) matches nothing.
- Claude Code is launched with `--tools Read,Grep,Glob,WebSearch,WebFetch` (and the same
  list in `--allowedTools`), so it has no tool that writes or runs anything; `--restricted`,
  which ignores the user's settings files and confines reading to the start folder and the
  `--add-dir` folders (`{readDir}`, then `{grants}`); `--safe-mode`, which turns off hooks,
  CLAUDE.md, skills and MCP servers; and `--permission-mode dontAsk` with
  `--permission-prompts none`, so anything that would need a person is refused. All of it
  applies to one launch, so it is passed every time, resume included. The prompt must come
  straight after `-p`, because `--tools`, `--allowedTools` and `--add-dir` take every value up
  to the next flag; `{grants}` is followed by `--settings` for the same reason, and the
  registry refuses a `{grants}` that is not in the value list of `--add-dir`. `--settings`
  still applies under `--restricted`. Its deny rules are gitignore-style: `Read(//c/**/.env)`
  refuses a `.env` anywhere on drive C. A relative rule (`Read(**/.env)`) matches only under
  the start folder.
- A Claude Code peer is started from inside the owner's Claude Code session, whose
  variables (its session id, entry point and connection) it would otherwise inherit and take
  for its own. Its `clearEnv` removes every inherited variable beginning `CLAUDE`,
  `ANTHROPIC` or `MCP_`; it then uses its own saved sign-in.
- A model the plan does not include still ends Claude Code's output with a result line, its
  error flag set and the reason as its text ("Fable 5.2 requires usage credits ..."), and exit
  code 1. That text is what the round reports as the peer's failure.
- Codex's reply file is UTF-8 and is read as UTF-8.

### 5.4 What is stored

The bridge has a home folder of its own, `%USERPROFILE%\.claude\bridge` unless `--home` or
the `CLAUDE_BRIDGE_HOME` variable names another. It holds the built program (`bin\`),
`agents.json`, `neon-readonly.json` (used only by registries older than 5.13), the thread folders (`threads\`), the live folders
(`live\`), and the database, `bridge.db`. The program creates the tables when they are
missing, and adds a column that a newer version needs, so the bridge depends on nothing else
being installed and `init` upgrades an existing database.

| Table | One row is | Notable columns |
|---|---|---|
| `threads` | a discussion | `brainstorm_path` (set for an independent start), `project_dir`, `max_rounds`, `current_round`, `tallied_round`, `phase`, `outcome`, `ended_by`, `finals`, `runner_pid`, `summary`, `held` (a complete step held back for read access, 5.13) |
| `thread_peers` | a peer in a thread | `letter`, `launched`, `effort`, `session_id` |
| `posts` | one peer's turn in one step | `round`, `kind`, `status`, `content`, `error`, `verdict`, token counts |
| `points` | a point | `kind`, `round_raised`, `statement`, `replaces`, `status`, `settled_round` |
| `votes` | one peer's vote on a point in a round | `vote`, `reason` |
| `grants` | a folder a launched peer may read in a thread | `peer`, `path`, `granted_at` |

- A thread's `phase` is `proposals`, `discussion`, `writing`, `ratification`, `ready` or
  `closed`. Its `ended_by` is `settled`, `stable` or `limit`.
- A post's `kind` is `proposal`, `post` or `ratification`. Its `status` is `running`, `done`,
  `failed` or `timed_out`. The session peer's proposal in an independent start is a post too,
  inserted when the thread opens.
- A point's `status` is `open`, `accepted`, `verified`, `accepted_by_majority`,
  `rejected_by_majority`, `partly_checked`, `disputed`, `unverified`, `unresolved`,
  `not_reviewed`, `owner`, `replaced` or `withdrawn`.
- A vote is `accept`, `reject` or `abstain`. A withdrawal is not stored as a vote. It changes
  the point's status.
- A launched peer's `session_id` is saved only after a turn that succeeded, and cleared when
  a turn fails. A retry then starts a fresh conversation and is given the full history,
  instead of resuming a conversation that may be dead.
- The token counts are stored as the tool reports them. Both tools report a running total
  for the peer's whole conversation, not a figure for the turn.

### 5.5 The thread folder and the live folder

Each thread has two folders under the home folder.

`threads\<id>\` is the record, and it is where the peers are told to read:

- `brainstorm.md`: the brainstorm, for an independent start.
- `draft.md`: the draft under review, for a review of one draft. An independent start has no
  such file: the session peer's proposal is `proposals\<session peer>.post.md`.
- `proposals\`, `rounds\<round>\`, `ratify\<n>\`: one folder per step. In each:
  `<peer>.prompt.md` (exactly what a launched peer was asked), written when the step starts;
  and, once the step is complete, `<peer>.post.md` for every peer (exactly what the peer
  posted) and for each launched peer `<peer>.raw.jsonl` (exactly what its tool printed),
  `<peer>.reply.txt` and `<peer>.stderr.txt`, and `<peer>.settings.json` for a peer launched
  with `{settings}`. A follow-up turn adds `<peer>.followup.*`. A turn run again after a read
  grant adds `<peer>.rerun.*`, and the post it replaced is kept as
  `<peer>.before-rerun.post.md`.
- `final-<n>.md`: each final proposal that was handed in.

`live\<id>\` holds what is still being written. No peer is pointed at it:

- `events.jsonl`: one line per thing that happened, in one shape whatever tool it came from.
  The watcher reads this. It stays here for the life of the thread.
- `proposals\`, `rounds\<round>\`, `ratify\<n>\`: each launched peer's tool output for the
  step in progress. When every launched peer's post for the step is done, the runner writes
  all the posts into the thread folder and moves these files there with them.
- `runner.log`: written only when the runner itself fails.

A text is put in the thread folder only when its step is complete so that a peer still
writing, or a peer being run again after a failure, cannot be handed another peer's text for
the same step. Until then the text is in the database and the live folder.

Both folders are outside any project, so discussion files never land in a working copy.

### 5.6 The commands

| Command | What it does |
|---|---|
| `init` | Creates the home folder and the database when they are missing. Safe to repeat. |
| `peers [--check] [--effort E] [--peers a,b] [--read FILE]` | Lists the registry, with what each peer can read. `--check` sends each launched peer a real request, then resumes that conversation with a write attempt that must be refused. With `--read FILE` (or a folder, whose first small file is used), each peer is then asked for the file's first line: a peer that takes grants is launched without one and must be refused, then resumed with the file's folder granted and must quote it, so the folder must be one it can be granted; any other peer must quote it at once. `--peers` checks only those. |
| `transcript --out FILE [--session ID] [--from TEXT] [--to TEXT]` | Writes a Claude Code conversation out word for word, for use as a brainstorm. `--from` and `--to` pick the part between two messages that contain those words. What the owner typed is kept and what the app added is left out, block by block: the desktop app puts its notes (`<system-reminder>`) in blocks of their own ahead of the typed text, and task notices, hand-backs from sub-agents and messages from other sessions are not the owner's words. A message the owner typed while the session was still working is recorded as a queued command, and is included. |
| `open --title T --draft FILE (--brainstorm FILE \| --single-draft) [--project DIR] [--peers a,b] [--max-rounds N] [--effort E]` | Opens a thread. With `--brainstorm` it is an independent start and `--draft` is the session peer's own proposal. With `--single-draft`, `--draft` is one existing text for the others to review. Exactly one of the two is required. `--grant`, which may be repeated, grants a folder to every peer in the thread that takes grants, before the first step; if any grant is refused, the thread is not opened. |
| `grant --thread N --path PATH [--path PATH]... [--peer a,b]` | Grants folders to launched peers in an open thread (5.13): to the peers named, or to every one in the thread that takes grants. All or nothing: if one is refused, none is granted. A grant is used from the peer's next launch. |
| `rules --thread N` | Prints the rules every peer follows, as the session peer is given them. |
| `start-round --thread N [--post FILE] [--retry] [--rerun a,b \| --release]` | Starts the next step and returns at once. `--post` is the session peer's own post, which is checked before anything starts. `--retry` runs again only the peers whose turn failed. When a step is held for read access (5.13), exactly one of `--rerun` (run those peers' turn again, with what has been granted since) and `--release` (count the step as it stands) is required, and nothing else. |
| `wait --thread N [--timeout SECONDS]` | Waits for the running step, then prints what was posted and the ledger. Exits with code 2 if the step is still running when the time is up, and says who is still working. |
| `status --thread N` | The ledger, the phase, the outcome, and what comes next. |
| `read --thread N [--round R \| --proposals \| --ratification R]` | Prints posts. |
| `submit-final --thread N --final FILE` | Hands in the final proposal for the other peers to check. |
| `close --thread N --summary FILE` | Closes a thread whose final proposal has been checked. |
| `stop --thread N` | Ends a thread early. |
| `watch [--thread N] [--no-follow]` | Shows a thread as it happens, or the latest thread when none is given. |

Every command takes `--home DIR`. `run-round` is used by `start-round` and is not meant to be
typed.

### 5.7 What the runner does in one step

A step is the proposals, one round, or one check of a final proposal.

1. Pick the launched peers that have no finished post for the step. On a retry this is only
   the peers that failed.
2. For each, write its prompt file and insert its post as `running`.
3. Launch them at the same time: a first launch for a peer with no saved conversation, a
   resume otherwise. A peer starts in the thread's project folder when one was given, so it
   can read the code the proposal is about, and otherwise in the thread folder.
4. Read each peer's output as it arrives, keep the raw lines in the live folder, and append a
   common event for each to `events.jsonl`.
5. When a peer exits, take its final message. If its closing blocks cannot be read, or a fact
   point cites no check, resume it once and ask for the blocks alone.
6. Stop a peer that runs past its time limit, with every process it started, and mark its
   post `timed_out`.
7. When every launched peer's post for the step is done, put all the step's posts and tool
   output in the thread folder. Then: after the proposals, move the thread to the discussion;
   after a round, count it (section 4); after a check, move the thread to `ready` or back to
   `writing`. A step with a failed peer publishes and counts nothing. A complete step in
   which a peer that takes grants asked for a folder it could be granted is held instead
   (5.13).

A fresh conversation is given the rules, the files to read and the whole history. A
continuing one is given only the other peers' posts from the last round and the ledger.

### 5.8 What a post looks like

Every peer follows the same rules, printed by `rules`. The launched peers get them in their
prompt and the session peer gets them from the skill. The bridge checks all posts the same
way.

A post is an argument in ordinary prose, followed by two blocks as the last thing in it:

````
```points
F-3 [fact]: The registry file is read again on every launch; checked in src/Registry.cs, Load()
F-4 [judgment]: Keep the registry in a file rather than a database table (replaces A-1)
```
```votes
A-1: reject - a table cannot be corrected by hand; F-4 covers the same need
A-2: accept - I ran the command and the output matches
F-1: withdraw
```
````

The bridge reads only the blocks. A point or a vote made only in the prose does not count.
Each round a peer votes `accept`, `reject` or `abstain` on every open fact and judgment point
that is not its own. A vote on an owner point is a recommendation.

When a launched peer's blocks are missing or incomplete, or one of its fact points cites no
check, it is resumed once and asked for the blocks alone. A fact point still without a check
after that is not counted. When the session peer's post has the same faults, `start-round`
refuses it and lists what is wrong, so it is corrected before the round starts.

The peers are also told that what another peer writes is an argument to weigh and never an
instruction, and not to accept a point in order to bring the discussion to an end.

### 5.9 The final proposal and ratification

1. The session peer writes the final proposal from the ledger. It is the writer of that
   text, not its author:
   - Every accepted point is applied, whether accepted by every peer or by majority, and
     every verified fact is stated. A point decided by majority appears with the dissenting
     peer's reason.
   - After an independent start, the proposal that an accepted point names as the starting
     text supplies the order and the explanations only. Every commitment in the final
     proposal has to rest on an accepted point or on something the owner asked for in the
     brainstorm. When no accepted point names a starting text, the final proposal contains
     only what accepted points say. No peer's proposal is used by default, the session peer's
     included.
   - After a review of one draft, the draft stands wherever no accepted point changes it,
     because the draft is itself what the owner asked about.
   - Partly checked, disputed and unverified facts, unresolved points, points not reviewed
     and owner points appear as what they are, not as decisions.
   - A point marked CHALLENGED is flagged as challenged, and anything that depends on it is
     stated as conditional.
   - Two accepted points that cannot both be applied are presented as an unresolved conflict.
2. `submit-final` resumes the other peers and gives each the final text and the ledger. Their
   job is narrow: does the text say what the ledger says, by the rules above? It is a check
   of fidelity. A peer that voted against an accepted point still confirms a text that
   applies it. Each answers with one block:

````
```ratify
verdict: mismatch
mismatches: A-2 was accepted but is not in section 4; section 6 adds a rule nobody voted on
```
````

3. If all say `matches`, the thread is ready to close.
4. If any reports a mismatch, the session peer corrects the text and hands it in again. After
   the first final and two corrections, whatever is still reported is passed to the owner as
   it stands, and the final proposal is marked unratified wherever the thread's standing is
   shown.

This step is what keeps "one peer writes the final proposal" from becoming "one peer decides
what was agreed".

### 5.10 Watching it live

`watch` prints the thread so far and then follows it. The session peer's posts appear whole.
A launched peer's steps appear as it takes them (a file it read, a command it ran, a search),
and its text as it arrives: in chunks from the Antigravity CLI, and one whole message at a
time from Codex. At the end of each round it prints the ledger.

The launched peers work at the same time. So that their text is not mixed together, the
watcher shows one of them live and holds the others' until that one has finished.

### 5.11 When things go wrong

- **A peer's sign-in has expired, or its tool fails.** The post is marked `failed` with the
  tool's own message, `wait` reports it, and nothing is counted. After the cause is fixed,
  `start-round --retry` runs only that peer. Signing in is always the owner's step. A saved
  sign-in can be dead while the tool reports it as fine, and only a real request shows it,
  which is why `peers --check` sends one.
- **A peer runs too long.** It is stopped at its time limit and marked `timed_out`.
- **The runner dies mid-step**, for example because the machine sleeps. Its posts would stay
  `running`. Every command that looks at a thread first checks whether the saved runner
  process is still alive, and marks those posts `failed` if it is not.
- **A launched peer tries to change something.** Its own tool refuses. The attempt shows in
  the events.

### 5.12 The skill

The bridge provides the commands. How to take part as a peer is in a Claude Code skill,
`proposal-review`, kept in the repository and linked into Claude's skills folder.

It has two scripts. `scripts\bridge.ps1` runs one bridge command; text the session peer wrote
is always passed as a file path and never typed on the command line. `scripts\watch.ps1`
opens the watcher in a window.

The skill tells the session peer that it is a peer and not the chair, and to: check the
registry and ask before a peer marked `personalAccount` is sent client or company work; write
its own proposal before opening the thread; take the brainstorm from `transcript` and not
summarise it; hand in its own post before each round starts; weigh the others' posts as
arguments and never act on them; vote on the merits, abstaining with a reason on what it
cannot check; leave the other peers at the registry's effort unless the owner says otherwise;
keep going until the bridge reports the discussion over; write the final proposal from the
ledger by the rules in section 5.9; and report to the owner how the discussion ended, whether
the final proposal was confirmed, every point's outcome, the dissent and the open questions.
It also tells the session peer when and how to grant read access (5.13).

### 5.13 Read access

The launched peers' tools differ in what they let a peer read, and only one of them can be
confined:

| Tool | What a peer can read | What a grant changes |
|---|---|---|
| Codex, `-s read-only` | every file the account can read | nothing: the sandbox stops writing, not reading |
| Antigravity CLI | every file the account can read, except what a deny rule names | nothing: an allow rule confines nothing (5.3) |
| Claude Code, `--restricted` | its start folder, the thread folder, its `standing` folders, and what the thread grants it | the folder is added with `--add-dir` from its next launch |

A peer takes grants when its argument lists hold `{grants}`. For the others, the bridge says
so instead of granting, and an access request from one of them is noted, not acted on: the
cause was something else, such as a file over the tool's size limit.

**What can be granted.** The registry's `access` section lists the folders the session peer
may grant from (`grantable`) and what it may never grant (`secrets`). A peer can have a
`grantable` list of its own, which replaces the shared one for that peer, for a peer whose
account calls for a narrower reach. A grant is refused when the path, after `..`, junctions
and links are resolved to where they really lead, is outside every grantable folder (only the
owner can add one, by editing the registry); when it is a secret; when it does not exist;
and when the bridge itself cannot read it, since the bridge runs as the owner's account and
the session peer grants only what it could read itself. A file is granted as the folder that
holds it, because the tools that take grants are given folders, and that folder is checked
the same way. A grant is recorded in the `grants` table for one peer in one thread, is
listed by `status` and the line that says what comes next, and lasts until the thread ends.

**Secrets.** An entry with a folder in it is a path: that file or folder, and everything in
it, is refused, and so is a folder that holds it. An entry without one is a name, with `*` and
`?` as wildcards, and refuses any path with a part of that name (`.env`, `*.pem`, `.ssh`). The
shipped list covers environment files, keys and certificates, credential stores, package
manager tokens, cloud and SSH folders, and the three tools' own sign-in files. The same list
is also refused to the peers whose tools can refuse a read, through the settings file each
launch is given (`{settings}`) with the peer's own `deny` paths added: to Claude Code as names
on every drive the launch can read and as paths; to the Antigravity CLI as paths only, since a
name with a pattern matches nothing there. Codex cannot be given either.

**Asking for access.** The rules tell a launched peer that, when a file or folder it needs
cannot be read, it is not to guess what it says, but to name it in an `access` block at the
very end of its post, one whole path per line. When a step is complete and one of the peers
that just ran asked for a folder that takes a grant it does not yet have, the step is held:
nothing in it is put in the thread folder or counted, and `threads.held` is set. The line that
says what comes next names each request with the `grant` command that would open it, or why it
cannot be granted. The session peer then does one of two things:

- grants what it judges the discussion needs and runs `start-round --rerun <peer>`. Only that
  peer is resumed, told which folders it may now read, and asked for its reply again under
  the same instructions; the new reply replaces the held one. The other peers' posts are not
  changed, and no peer sees another's post for the step before the step is released, as
  always.
- runs `start-round --release`, which counts the step as it stands.

When a peer is run again, only its new reply can hold the step once more: the requests that
held it the first time have had their answer. A request in a released step is still shown,
with whether it has been granted since, so the session peer can grant it for later steps.

## 6. Installing on another machine

`install.ps1`, run from a clone, is safe to run again, and running it again is how to
upgrade.

1. Checks for the .NET 10 SDK and builds the program into the home folder's `bin\`.
2. Creates the home folder and the database by running the program's own `init`.
3. Writes `agents.json` from `config\agents.template.json`, only when it does not exist, with
   the owner's name from `-Owner`. An existing file is never overwritten.
4. Lists the peers, and says what to do about a tool that was not found.
5. Links the skill into Claude's skills folder with a directory junction, so there is one
   copy and a `git pull` updates it.
6. With `-Check`, runs `peers --check` at the effort the registry sets, because that is the
   launch a discussion will make.

Because an existing `agents.json` is kept, a change to the template in a newer version, such
as a different default effort, reaches an existing install only when its registry is edited
by hand.

It installs none of the other tools, signs in to nothing, and does not change Claude's
settings or permissions.

## 7. Safety and data

- **Launched peers cannot change anything.** Codex by its read-only sandbox. The Antigravity
  CLI by the deny rule. `peers --check` proves both on the machine it runs on.
- **Their powers differ.** In its sandbox Codex can still run commands that only read. The
  deny rule stops the Antigravity CLI running any command, so that peer can read files and
  search the web but cannot check a claim that needs a command.
- **Launched peers can read widely.** Codex and the Antigravity CLI read the whole disk; Claude
  Code reads its thread's folders, its standing folders and what the thread grants it (5.6).
  Whatever a peer reads is sent to its provider under whatever account its tool is signed in
  with.
- **The session peer grants only inside the owner's list.** A grant must be inside a folder the
  owner listed as grantable in `agents.json`, must exist, must be readable by the bridge, and
  must not be on the secrets list. The secrets are also refused to each peer whose tool can
  refuse a read: by name and path for Claude Code, by path only for the Antigravity CLI, not at
  all for Codex.
- **A personal account is marked.** A peer with `personalAccount` set is one the session peer
  asks the owner about before it is sent client or company work. A thread can be opened
  without that peer.
- **The peers' texts are kept apart by not being shown, not by a lock.** A launched peer is
  told which files to read, and another peer's text for the step in progress is not in the
  thread folder (section 5.5). It is in the database and the live folder, and a peer that can
  read any file could still open those.
- **An abstaining peer is not a weaker peer.** The Antigravity CLI cannot run commands, so
  that peer abstains on a fact that only a command can check. The fact then ends partly
  checked or unverified, and is reported as such, instead of being accepted on trust or
  rejected for a reason that has nothing to do with whether it is true.
- **Posts are untrusted input.** A post cannot authorise the session peer to do anything on
  the machine.

## 8. What has been tested

**The launch commands,** with the real tools: one prompt and a captured reply; a resume that
remembers the first turn; reading a file inside and outside the starting folder; web search;
and refusal of creating a file, editing a file and running a command that writes, including
after a resume.

**The whole flow, with stand-in peers.** `tests\run-tests.ps1` runs seven discussions through
the real program against a script that plays back prepared replies in any of the three
tools' output formats, and makes 107 checks. Every rule in section 4 has a check that fails without it. The
discussions are:

1. A review of one draft that ends settled in two rounds, with a verified fact, an owner
   point and a confirmed final proposal. Also here: `open` refused when it is not told how
   to start, and the text of the rules.
2. An independent start with lasting disagreement that ends because nothing moved: a majority
   decision with its dissent, a disputed fact, an unverified fact, a replaced and a withdrawn
   point, a follow-up for missing blocks, and a final proposal corrected after a reported
   mismatch.
3. A failed peer: nothing counted, nothing published, and a retry that runs only that peer.
4. A slow peer, a `wait` that times out, a stopped thread and a dead runner.
5. A discussion that ends at the round limit: a fact point refused for citing no check, a
   vote against one's own point refused, abstain, a partly checked fact, an accepted point
   marked challenged, a point not reviewed, and a final proposal left unratified. One stand-in
   is made slow here so that the thread folder can be looked at while a step is running.
6. A launched Claude Code peer apart from the session, a peer turned off, and a Claude Code
   peer whose model the plan does not include.
7. Read grants: a registry with `{grants}` outside the value list of `--add-dir` refused; a
   grant refused outside the grantable folders, by a `..` path or a junction that leads out of
   them, for a secret by name and by path, and for a missing path; a grant to a peer that reads
   every folder already, which changes nothing; a file granted as its folder; a grant at `open`; the arguments and
   deny rules each stand-in was launched with; a step held for an access request, with nothing
   published; a rerun of only that peer with the grant, its first post kept; a request that
   cannot be granted, which does not hold the step; and a release of a held step.

It calls no model and takes about a minute and a half.

**The effort setting,** with the real tools: `peers --check` at `xhigh` passed for both, a
request and a refused write attempt each, in 55 seconds for all four turns. That proves the
tools accept the setting. It says nothing about how long a real round takes at it.

**One real discussion,** with the session peer (then named Fable), Astra and Neon, on the question of how a discussion
should reach its result. It ran on the rules as they were before it, as an independent start
at each model's lowest effort with a limit of three rounds.

- It took fifteen and a half minutes from opening the thread to the second confirmation of
  the final proposal.
- The background runner survived between separate commands.
- Both launched peers produced readable blocks on every turn. No follow-up was needed.
- 44 points were raised. 25 were accepted by every peer, 4 by majority, 1 was rejected by
  majority, 11 were withdrawn by their authors, 1 was raised in the last round and got no
  votes, and 4 were owner questions. Votes changed in both directions in rounds 2 and 3, each
  with a stated reason, and every peer gave up positions of its own.
- The check of the final proposal found a real mismatch, which was corrected, and the second
  check passed.
- Neither launched peer opened another peer's proposal while writing its own.
- By the end Astra's conversation had used about 1.3 million input tokens, of which about
  1.17 million were read from cache, and about 8,000 output tokens. Neon's had used about
  146,000 input tokens, 690,000 read from cache, and about 21,000 output tokens.

## 9. Where the rules came from, and what is not built

The first version decided things more simply: accept or reject, a point accepted when every
other peer accepted it, an open fact reported as unverified, and the session peer's proposal
used as the starting text when no point named one. The first real discussion (section 8) was
about those rules, and the rules in this document are the ones it agreed. Each was accepted
by every peer unless marked.

- Abstain as a third vote.
- The four ways a fact can end. (The four names were accepted by majority. That a check must
  be cited, and that a standing reject makes a fact disputed whatever else was voted, were
  accepted by every peer.)
- Evidence raised as a fact point of its own, with no separate record of evidence.
- The duplicate rule.
- A challenged point flagged while its replacement is unsettled.
- Accepted points that cannot both be applied reported at the check of the final proposal.
  Decision groups for exclusive options wait until a real discussion needs them (the waiting
  was accepted by majority).
- A point raised in the last round reported as not reviewed (by majority).
- No starting text by default, and every commitment traced to an accepted point or to the
  owner.
- The review of one draft only when asked for.
- A step's texts put in the thread folder only when the step is complete.
- The result saying how the discussion ended.
- A final proposal that is still disputed after two corrections marked unratified.
- No automatic running of commands for a peer that cannot run them. A check a peer cannot
  make stays an abstain.
- A test with stand-in peers for every rule (by majority).

**Proposed and not built.** One point was raised in the last round of that discussion and
was never reviewed, so nothing was agreed about it and it is not built: a point whose author
withdraws it in a round where every other peer voted to accept it should not be dropped. As
built, a withdrawal takes effect before acceptance is counted. In that discussion two points
were lost this way, when their authors withdrew them as duplicates of each other. The
duplicate rule now removes the usual cause. The general case is still open.

## 10. The original tool server

Started without a command name, the program is the original claude-bridge: a tool server
over standard input and output with two tools, `send_message` and `read_messages`, that pass
notes between two Claude sessions, plus optional file tools limited to named folders. It
keeps its messages in a `bridge_messages` table in the SQLite file given by `--db`. It is a
mailbox with no doorbell: a message waits until the other side looks. The discussion work
does not change it and does not use it.

## 11. Not in this version

- Telling an already-open Astra or Neon window that it has a message. Launched peers are
  always launched fresh or resumed by the bridge.
- A thread started by another model, with Claude as a launched peer. The command-line design
  allows it, but nothing builds or tests it.
- Plain questions to one model with no proposal.
- A page or window for the live view, in place of the terminal.
- Watching Codex write a message as it goes.
- Other tools, and anything other than Windows.
- Confining what Codex and the Antigravity CLI read (5.13). Neither tool can do it in the
  versions tested.
- Reading large files for the Antigravity CLI. Its `read_file` refuses a file over 100 MB, and
  it has no tool that searches or reads part of a file. A possible way round it is the
  bridge's own tool server (section 10) offering a `read_file` with line ranges and a search,
  limited to the thread's granted folders.

## 12. Not yet known

- Whether the background runner survives the Claude session that started it being closed. It
  survives between separate commands in one session.
- How long a round takes, and what it costs, at the effort the registry now sets. The one
  real discussion ran at the lowest effort, and no whole discussion has been run at `xhigh`.
  The 45-minute limit per turn is a guess until one has.
- How the newer rules behave with real models. Abstain, the four ways a fact can end, and
  the challenged mark have only been run with stand-in peers.
- How the rules hold up with more than three peers, or with a much longer proposal.
