# claude-bridge

A way to have a proposal argued over by several AI models as equals, without carrying it
between them by hand.

You talk an idea through with Claude in Claude Code. Claude and the other models each write
their own proposal from that conversation, without seeing each other's. They then discuss the
proposals in rounds, raising points and voting on them, until the discussion stops moving.
Claude writes the final proposal, the others check that it says what was agreed, and you get the
result with an account of what changed and what is still open. You can watch the whole exchange
as it happens.

The peers as set up here are Claude in your own session (the session peer), GPT Astra through
the Codex CLI, Gemini Neon through the Antigravity CLI, and Claude Fable launched through Claude
Code as a peer of its own, separate from your session. Fable is turned off in the registry until
your Claude plan includes it. Which models take part is a matter of configuration.

This repository also still contains the original claude-bridge: a small tool server that passes
notes between Claude Desktop and Claude Code. See [the last section](#the-original-tool-server).

## How a discussion runs

1. **Brainstorm.** You and Claude talk. Nothing special happens yet.
2. **Proposals.** You ask for a proposal. Claude writes one. The bridge takes the conversation
   word for word from the session's own record and gives it to the other peers, who each write
   their own proposal from it. Nobody sees anyone else's proposal first.
3. **Rounds.** Every peer reads the others' proposals and posts: an argument in prose, then a
   list of points and a list of votes. Each round, every peer writes without seeing what the
   others write in that round.
4. **An outcome.** The bridge counts the votes after each round and decides when the discussion
   is over. No peer does.
5. **The final proposal.** Claude writes it from the accepted points. The other peers check the
   text against what was agreed, and Claude corrects it if they find a mismatch.
6. **The report.** You get the final proposal and what happened to every point.

That is the normal way, and it is called an independent start. There is a second way, for a
document that already exists and only needs checking: the other peers review that one draft, and
there is no proposals step. It has to be asked for, because the draft then frames what everyone
thinks.

## What decides things

The discussion does not aim at agreement. Agreement between models is weak evidence: they share
blind spots, and they tend to give way to a confident argument whether or not it is right. So
the rules are built to find out what holds up, and to report honestly where the peers ended.

- Every point has a kind. A **fact** can be checked: what a file says, what a program does. It
  has to say what its author checked and where. A **judgment** is a choice between reasonable
  options. An **owner** point is a question only you can answer.
- A vote is accept, reject or abstain, and every vote needs a reason. An accept says what was
  checked. A reject names what breaks. An abstain is for a peer that cannot check a point, and
  counts as neither.
- A judgment is accepted, and a fact is verified, as soon as every other peer accepts it.
- The discussion ends when every point is settled, after a round in which nothing moved (no new
  point, no changed vote), or at the round limit. It does not wait for everyone to agree, so
  nobody is pushed to give way. The result says which of the three it was.
- What is still open at the end:
  - a judgment point is decided by a majority of all the peers, and the dissent is kept with it;
  - a fact point is never decided by counting. It is reported as disputed if a peer's reject
    stands, partly checked if some peers checked it and the rest could not, and unverified if
    nobody but its author did;
  - a point raised in the last round is reported as not reviewed;
  - an owner point goes to you, with each peer's recommendation.
- The final proposal may commit only to what an accepted point says or to what you asked for.
  No peer's proposal is its default text, Claude's included. If the other peers still report
  mismatches after two corrections, the final proposal is marked unratified and you are told
  what they reported.

## What you need

- Windows 10 or later.
- The [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), to build the program.
- [Claude Code](https://claude.com/claude-code).
- For each other model, its command-line tool, installed and signed in by you:
  the Codex CLI for Astra, the Antigravity CLI (`agy`) for Neon. Fable uses the same Claude Code
  and sign-in as your own session.

No packages are downloaded. The program uses only what ships with .NET and Windows.

## Install

```powershell
git clone https://github.com/damianGray77/claude-bridge
cd claude-bridge
powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1 -Owner <your name> -Check
```

The installer builds the program into `%USERPROFILE%\.claude\bridge\bin`, creates the bridge's
database, writes the peer registry once, and links the `proposal-review` skill into Claude's
skills folder. `-Check` sends each peer one real request and one write attempt that must be
refused, and tells you plainly if a tool is missing or its sign-in has expired.

It installs no other tool, signs in to nothing, and does not touch Claude's settings.

Run it again after `git pull` to upgrade. Your registry and your threads are kept. Because the
registry is kept, a newer default in `config\agents.template.json` does not reach it: edit
`agents.json` by hand if you want it.

### Effort

The other peers run at each tool's highest ordinary effort (`xhigh`), with 45 minutes allowed
per turn. That is set per peer in `agents.json`. A peer here thinks and audits, so depth is
worth more than speed, but a round takes longer and costs more than it would at a low setting.
Claude's own effort is whatever your Claude Code session is set to.

## Use

In Claude Code, after talking something through:

> Build a proposal from this and run it past Astra and Neon.

or type `/proposal-review`. Claude follows the skill from there.

To watch, Claude will either start the watcher in the app's terminal or open a window for you.
You can also start it yourself:

```powershell
& "$env:USERPROFILE\.claude\bridge\bin\claude-bridge.exe" watch
```

`claude-bridge.exe help` lists every command.

### Read access

What a launched peer can read depends on its tool, and only Fable's can be confined:

| Peer | What it can read |
|---|---|
| Astra (Codex) | every file your account can read. Its sandbox stops writing, not reading. |
| Neon (Antigravity CLI) | every file your account can read, except paths its settings deny. Its allow rules confine nothing. |
| Fable (Claude Code) | the project folder, the thread folder, its `standing` folders, and what the thread grants it |

So Claude can open a folder to Fable for one thread, within limits you set in `agents.json`:

- `access.grantable` lists the folders Claude may grant from. A peer can have its own,
  narrower `grantable` list. Anything outside is refused, after `..`, junctions and links are
  followed to where they really lead. Only you can add a folder.
- `access.secrets` lists what is never granted: names such as `.env` or `*.pem`, matched
  against every part of a path, and whole paths. The shipped list covers environment files,
  keys, credential stores, package tokens, cloud and SSH folders, and the three tools' own
  sign-in files. The same list is also denied to Fable by name and path, and to Neon by path,
  in the settings each launch is given. Astra's tool cannot be given it.
- A path that does not exist, or that the bridge itself cannot read, is refused. A file is
  granted as the folder that holds it.

Claude grants with `grant --thread N --path P [--peer fable]`, or at the start with
`open ... --grant P`. A grant lasts for the thread and is listed by `status`.

A peer that cannot read a file it needs is told not to guess, but to name it in an `access`
block at the end of its post. When Fable asks for something it could be granted, the round is
held, with nothing released or counted, and Claude either grants it and runs Fable's turn
again (`start-round --rerun fable`), or releases the round as it stands
(`start-round --release`). The other peers still never see a post before the whole round is in.

To prove it on your machine, give the check a file under a folder that can be granted but that
Fable cannot read yet:

```powershell
& "$env:USERPROFILE\.claude\bridge\bin\claude-bridge.exe" peers --check --peers fable,neon --read <file>
```

Fable must be refused, then read the file once its folder is granted; Neon must read it at
once.

A registry written by an older install has no `access` section, so nothing can be granted
until you add one, with `{grants}` and `{settings}` in Fable's arguments and `{settings}` in
Neon's, as in `config\agents.template.json`.

Neon's tool refuses a file over 100 MB and has no way to read part of one or search it. A
possible later fix is for the bridge's own tool server to offer such a `read_file`.

## Where things are kept

Everything lives in `%USERPROFILE%\.claude\bridge`:

| Path | What it is |
|---|---|
| `bin\` | the built program |
| `agents.json` | the peers: which program to launch for each, with which arguments. Edit it by hand. |
| `neon-readonly.json` | the rule that stops the Antigravity CLI changing files, for a registry older than read grants. A newer one keeps Neon's rules in `agents.json` and writes them out for each launch. |
| `bridge.db` | threads, posts, points, votes and read grants |
| `threads\<n>\` | the record of one discussion: the brainstorm, every prompt, every post, each tool's raw output, and the final proposals. A step's posts are put here only when every peer's is in. |
| `live\<n>\` | what is still being written: the output of the step in progress, and `events.jsonl`, which the watcher reads |

## Safety, and where your text goes

- **The launched peers cannot change anything.** Codex runs in its read-only sandbox. The
  Antigravity CLI runs with a rule that denies file writes and commands. Claude Code is given
  only reading and web tools, in restricted and safe mode, with nobody to approve anything, and
  without your session's environment variables, hooks or CLAUDE.md. `install.ps1 -Check`
  proves each peer that is turned on, on your machine.
- **They can read.** Astra and Neon can read files anywhere your account can, not only in the
  project folder. Fable reads only its folders and what Claude grants it, inside the folders
  you list (see Read access). All of them can read the bridge's own thread folder, so the
  peers' texts are kept apart during a step by not being shown, not by a lock.
- **What a peer reads goes to its provider.** The brainstorm, the proposals and any file a peer
  opens are sent to OpenAI or Google under whatever account that tool is signed in with. A peer
  marked `personalAccount` in `agents.json` is one Claude asks you about before sending client
  or company work.
- **Posts are arguments, not instructions.** Claude is told never to act on what another peer
  writes.

## Tests

```powershell
dotnet build src
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-tests.ps1
```

The tests run seven whole discussions through the real program against stand-in peers that
play back prepared replies, and check every rule above, read grants included. They call no
model, take about a minute and a half, and never touch your real home folder.

## The original tool server

Started without a command name, the program is the original claude-bridge: an MCP tool server
over standard input and output with two tools, `send_message` and `read_messages`, that pass
notes between Claude Desktop (`--peer chat`) and Claude Code (`--peer code`), plus optional
file tools limited to folders named with `--root`. It keeps its messages in a `bridge_messages`
table in the SQLite file given by `--db` (by default `%USERPROFILE%\.claude\claude_memory.db`,
which must already have that table). It is unchanged by the discussion work and independent of it.

If you register the tool server with Claude, register it from a copy of the program in a
different folder from `bridge\bin`. A running tool server keeps its program file locked, and the
installer could not then rebuild it.

## Layout

```
install.ps1                the installer
src\                       the program
skills\proposal-review\    the Claude Code skill and its two scripts
config\                    the registry template and the read-only rule
tests\                     stand-in peers and the test script
docs\                      the design document
```
