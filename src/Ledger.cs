using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ClaudeBridge;

internal sealed record NewPoint(string Id, string Kind, string Statement, string? Replaces);

// vote: accept | reject | abstain | withdraw
internal sealed record CastVote(string PointId, string Vote, string Reason);

internal sealed class ParsedPost
{
    public readonly List<NewPoint> Points = new();
    public readonly List<CastVote> Votes = new();
    public readonly List<string> Problems = new();   // what is missing or wrong, in words the author can act on
}

// The points and votes, and the rules that settle them. No peer decides an outcome, the session
// peer included: everything here is worked out from the blocks at the end of each post.
//
// The rules, in short:
//   - A judgment point is accepted, and a fact point verified, as soon as every other peer
//     accepts it. Its author's accept is implied. A peer that cannot check a point abstains,
//     which counts as neither an accept nor a reject.
//   - The discussion ends when every point is settled, after a round in which nothing moved, or
//     at the round limit. It does not wait for agreement, so nobody is pushed to give way just
//     to finish.
//   - What is still open then: a judgment point goes to the majority of all the peers, with the
//     dissent kept. A fact point is never settled by counting: one reject makes it disputed,
//     otherwise it is partly checked if another peer checked it and unverified if none did. A
//     point raised in the last round has had no answer and is reported as not reviewed. An owner
//     point was never the peers' to settle and goes to the owner.
internal static class Ledger
{
    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex PointLine = new(@"^([A-Z]-\d+)\s*[\[(]\s*(fact|judgment|owner)\s*[\])]\s*:\s*(.+)$", Loose);
    private static readonly Regex ReplacesNote = new(@"\(\s*replaces\s+([A-Z]-\d+)\s*\)\s*\.?\s*$", Loose);
    private static readonly Regex VoteLine = new(@"^([A-Z]-\d+)\s*:\s*(accept|reject|abstain|withdraw)\b[\s\-–—:,.]*(.*)$", Loose);
    // A fact point has to carry its author's own check. The bridge can see that one is there; it
    // cannot judge whether it proves the point, which is for the other peers.
    private static readonly Regex CheckedPart = new(@"\bchecked\b.{3,}", Loose);

    // Reads the two closing blocks of a post written by `me`, against the points as they stood
    // before the round. Only what is valid ends up in Points and Votes; everything else is
    // explained in Problems.
    public static ParsedPost Read(string content, PeerRow me, List<PointRow> points)
    {
        var post = new ParsedPost();
        string? pointsBlock = Block(content, "points"), votesBlock = Block(content, "votes");
        if (pointsBlock == null) post.Problems.Add("There is no ```points block. End the post with one, even if it is empty.");
        if (votesBlock == null) post.Problems.Add("There is no ```votes block. End the post with one, even if it is empty.");

        foreach (string line in Lines(pointsBlock))
        {
            Match m = PointLine.Match(line);
            if (!m.Success)
            {
                post.Problems.Add($"This line in the points block is not in the form \"{me.Letter}-1 [fact]: one sentence\" (the kind is fact, judgment or owner): {line}");
                continue;
            }
            string id = m.Groups[1].Value.ToUpperInvariant(), statement = m.Groups[3].Value.Trim();
            if (!id.StartsWith(me.Letter + "-", StringComparison.OrdinalIgnoreCase))
            {
                post.Problems.Add($"{id}: a new point must start with your own letter, {me.Letter}.");
                continue;
            }
            if (Find(points, id) != null || post.Points.Any(p => p.Id == id))
            {
                post.Problems.Add($"{id} is already used. Give the new point your next unused number.");
                continue;
            }
            string? replaces = null;
            Match r = ReplacesNote.Match(statement);
            if (r.Success)
            {
                statement = statement[..r.Index].Trim();
                replaces = Find(points, r.Groups[1].Value)?.Id;
                if (replaces == null) post.Problems.Add($"{id} says it replaces {r.Groups[1].Value.ToUpperInvariant()}, but there is no such point.");
            }
            string kind = m.Groups[2].Value.ToLowerInvariant();
            if (kind == "fact" && !CheckedPart.IsMatch(statement))
            {
                post.Problems.Add($"{id}: a fact point must say what you checked and where, after the word \"checked\" (for example \"...; checked in src/Registry.cs, Load()\"). If you could not check it, it is not a fact point yet.");
                continue;
            }
            post.Points.Add(new NewPoint(id, kind, statement, replaces));
        }

        foreach (string line in Lines(votesBlock))
        {
            Match m = VoteLine.Match(line);
            if (!m.Success)
            {
                post.Problems.Add($"This line in the votes block is not in the form \"X-1: accept - reason\" (accept, reject, abstain or withdraw): {line}");
                continue;
            }
            string vote = m.Groups[2].Value.ToLowerInvariant(), reason = m.Groups[3].Value.Trim();
            PointRow? point = Find(points, m.Groups[1].Value);
            if (point == null)
            {
                post.Problems.Add($"{m.Groups[1].Value.ToUpperInvariant()}: there is no such point.");
                continue;
            }
            if (point.Status is not ("open" or "owner")) continue;   // already settled; a vote on it changes nothing
            bool mine = point.Author.Equals(me.Name, StringComparison.OrdinalIgnoreCase);
            if (vote == "withdraw")
            {
                if (mine) post.Votes.Add(new CastVote(point.Id, vote, reason));
                else post.Problems.Add($"{point.Id}: only its author can withdraw a point. Vote reject, with your reason.");
            }
            else if (mine)
            {
                // An accept on your own point is what it already counts as, so it is not a problem.
                if (vote != "accept") post.Problems.Add($"{point.Id} is your own point. To drop it, vote withdraw.");
            }
            else if (reason.Length == 0)
                post.Problems.Add($"{point.Id}: the vote has no reason. An accept must say what you checked or what persuaded you; a reject must name what is wrong; an abstain must say why you cannot check it.");
            else
                post.Votes.Add(new CastVote(point.Id, vote, reason));
        }

        foreach (PointRow p in points.Where(p => p.Status == "open" && !p.Author.Equals(me.Name, StringComparison.OrdinalIgnoreCase)))
            if (!post.Votes.Any(v => v.PointId == p.Id))
                post.Problems.Add($"There is no vote on {p.Id}.");
        return post;
    }

    // The check of a final proposal: does the text say what was agreed? Null when the reply has no
    // usable ratify block.
    public static (string Verdict, string Mismatches)? ReadRatify(string content)
    {
        if (Block(content, "ratify") is not string block) return null;
        Match verdict = Regex.Match(block, @"verdict\s*:\s*(matches|mismatch)", Loose);
        if (!verdict.Success) return null;
        Match detail = Regex.Match(block, @"mismatches\s*:\s*(.*)", Loose | RegexOptions.Singleline);
        return (verdict.Groups[1].Value.ToLowerInvariant(), detail.Success ? detail.Groups[1].Value.Trim() : "");
    }

    // The files and folders a peer could not read, from the optional ```access block: one path per
    // line. Quotes and a trailing note after " - " are dropped.
    public static List<string> ReadAccess(string content)
        => Lines(Block(content, "access"))
            .Select(l => Regex.Replace(l, @"\s+[-–—]\s.*$", "").Trim().Trim('"', '\'', '`').Trim())
            .Where(l => l.Length > 2 && (l[1] == ':' || l.StartsWith(@"\\", StringComparison.Ordinal)))
            .ToList();

    // Counts a finished round: records every peer's new points and votes, settles what the votes
    // settle, and decides whether the discussion is over. Called once per round, and only when
    // every peer's post for the round is in: a round with a peer missing settles nothing.
    public static void Tally(IntPtr db, ThreadRow t, int round)
    {
        List<PeerRow> peers = Store.Peers(db, t.Id);
        List<PointRow> before = Store.Points(db, t.Id);
        List<VoteRow> earlier = Store.Votes(db, t.Id);
        string now = Db.Now();

        Store.Tx(db, () =>
        {
            // Did anything change this round? A new point, a withdrawal, a first vote or a changed
            // vote all count. Owner points do not: nobody is asked to settle them.
            bool moved = false;
            foreach (PostRow post in Store.Posts(db, t.Id).Where(p => p.Kind == "post" && p.Round == round && p.Status == "done"))
            {
                PeerRow author = peers.First(p => p.Name.Equals(post.Peer, StringComparison.OrdinalIgnoreCase));
                ParsedPost parsed = Read(post.Content, author, before);
                foreach (NewPoint np in parsed.Points)
                {
                    Db.Run(db, "INSERT INTO points (thread_id, point_id, author, kind, round_raised, statement, replaces, status) VALUES (?, ?, ?, ?, ?, ?, ?, ?);",
                        new object?[] { t.Id, np.Id, author.Name, np.Kind, round, np.Statement, np.Replaces, np.Kind == "owner" ? "owner" : "open" });
                    moved |= np.Kind != "owner";
                }
                foreach (CastVote v in parsed.Votes)
                {
                    if (v.Vote == "withdraw")
                    {
                        Db.Run(db, "UPDATE points SET status = 'withdrawn', settled_round = ? WHERE thread_id = ? AND point_id = ?;", new object?[] { round, t.Id, v.PointId });
                        moved = true;
                        continue;
                    }
                    Db.Run(db, "INSERT INTO votes (thread_id, point_id, peer, round, vote, reason) VALUES (?, ?, ?, ?, ?, ?);",
                        new object?[] { t.Id, v.PointId, author.Name, round, v.Vote, v.Reason });
                    string? previous = earlier.LastOrDefault(e => e.PointId == v.PointId && e.Peer.Equals(author.Name, StringComparison.OrdinalIgnoreCase))?.Vote;
                    moved |= previous != v.Vote && Find(before, v.PointId)!.Kind != "owner";
                }
            }

            // Every other peer accepts: a judgment is accepted, a fact is verified. An abstain is
            // not an accept, so a point one peer could not check stays open until the end.
            List<VoteRow> votes = Store.Votes(db, t.Id);
            foreach (PointRow p in Store.Points(db, t.Id).Where(p => p.Status == "open"))
                if (OthersVotes(p, peers, votes).All(v => v == "accept"))
                    Db.Run(db, "UPDATE points SET status = ?, settled_round = ? WHERE thread_id = ? AND point_id = ?;",
                        new object?[] { p.Kind == "fact" ? "verified" : "accepted", round, t.Id, p.Id });

            List<PointRow> points = Store.Points(db, t.Id);
            List<PointRow> open = points.Where(p => p.Status == "open").ToList();
            bool anythingNew = points.Any(p => p.RoundRaised == round && p.Kind != "owner");
            bool settled = open.Count == 0 && !anythingNew;
            bool over = settled || !moved || round >= t.MaxRounds;

            if (over)
            {
                int majority = peers.Count / 2 + 1;   // of all the peers: an abstain does not lower it
                foreach (PointRow p in open)
                {
                    List<string?> others = OthersVotes(p, peers, votes);
                    string status =
                        p.RoundRaised == round ? "not_reviewed"   // raised in the last round: nobody had a round in which to answer it
                        : p.Kind == "fact" ? (others.Contains("reject") ? "disputed" : others.Contains("accept") ? "partly_checked" : "unverified")
                        : 1 + others.Count(v => v == "accept") >= majority ? "accepted_by_majority"   // the 1 is the author
                        : others.Count(v => v == "reject") >= majority ? "rejected_by_majority"
                        : "unresolved";
                    Db.Run(db, "UPDATE points SET status = ?, settled_round = ? WHERE thread_id = ? AND point_id = ?;", new object?[] { status, round, t.Id, p.Id });
                }
            }

            // A point that was offered in place of another, and accepted, retires the other one,
            // so the final proposal is not asked to apply both. Until then the other one stands,
            // and Table marks it as challenged.
            Db.Run(db, @"UPDATE points SET status = 'replaced', settled_round = ?
                         WHERE thread_id = ? AND status NOT IN ('withdrawn', 'replaced')
                           AND point_id IN (SELECT replaces FROM points WHERE thread_id = ? AND replaces IS NOT NULL AND status IN ('accepted', 'verified', 'accepted_by_majority'));",
                new object?[] { round, t.Id, t.Id });

            if (over)
            {
                points = Store.Points(db, t.Id);
                string outcome = points.Any(p => p.Status is "disputed" or "unverified" or "unresolved") ? "unresolved"
                    : points.Any(p => p.Status is "accepted_by_majority" or "rejected_by_majority" or "partly_checked") ? "majority"
                    : "consensus";
                Db.Run(db, "UPDATE threads SET tallied_round = ?, phase = 'writing', outcome = ?, ended_by = ? WHERE id = ?;",
                    new object?[] { round, outcome, settled ? "settled" : !moved ? "stable" : "limit", t.Id });
            }
            else
            {
                Db.Run(db, "UPDATE threads SET tallied_round = ? WHERE id = ?;", new object?[] { round, t.Id });
            }
        });
    }

    // The list of points with every peer's latest vote, grouped by how each point stands. Shown
    // to the session peer, given to the launched peers each round, and printed by the watcher.
    public static string Table(IntPtr db, long thread, string owner)
    {
        List<PointRow> points = Store.Points(db, thread);
        if (points.Count == 0) return "No points have been raised yet.";
        List<PeerRow> peers = Store.Peers(db, thread);
        List<VoteRow> votes = Store.Votes(db, thread);

        var groups = new (string Status, string Heading)[]
        {
            ("open", "Open"),
            ("accepted", "Accepted by every peer"),
            ("verified", "Verified facts (the author and every other peer checked these)"),
            ("accepted_by_majority", "Accepted by majority"),
            ("rejected_by_majority", "Rejected by majority"),
            ("partly_checked", "Partly checked facts (no peer rejected these, but not every peer could check them)"),
            ("disputed", "Disputed facts (a peer's reject stands; a fact is never decided by majority)"),
            ("unverified", "Unverified facts (no other peer checked these; check before relying on them)"),
            ("unresolved", "Unresolved (no majority either way)"),
            ("not_reviewed", "Raised in the last round, not reviewed (no peer had a round in which to answer)"),
            ("owner", $"For {owner} to decide (votes here are recommendations)"),
            ("replaced", "Replaced by a later point"),
            ("withdrawn", "Withdrawn by its author"),
        };
        var text = new StringBuilder();
        foreach (var (status, heading) in groups)
        {
            List<PointRow> inGroup = points.Where(p => p.Status == status).ToList();
            if (inGroup.Count == 0) continue;
            text.Append(heading).Append('\n');
            foreach (PointRow p in inGroup)
            {
                text.Append($"  {p.Id} [{p.Kind}] {p.Statement}");
                if (p.Replaces != null) text.Append($" (replaces {p.Replaces})");
                text.Append($"  ({Registry.Display(p.Author)}, round {p.RoundRaised})\n");
                // A point offered in place of this one that has not been settled either way: the
                // point still stands, but nothing should be built on it without saying so.
                if (status is "accepted" or "verified" or "accepted_by_majority" or "partly_checked")
                    foreach (PointRow c in points.Where(c => c.Replaces == p.Id && c.Status is "open" or "unresolved" or "not_reviewed" or "disputed" or "unverified" or "partly_checked"))
                        text.Append($"      CHALLENGED by {c.Id}, which is not settled: state anything that depends on {p.Id} as conditional\n");
                foreach (PeerRow q in peers.Where(q => !q.Name.Equals(p.Author, StringComparison.OrdinalIgnoreCase)))
                {
                    VoteRow? v = votes.LastOrDefault(v => v.PointId == p.Id && v.Peer.Equals(q.Name, StringComparison.OrdinalIgnoreCase));
                    if (v != null) text.Append($"      {Registry.Display(q.Name)}: {v.Vote} - {v.Reason}\n");
                    else if (status is not ("owner" or "withdrawn" or "replaced")) text.Append($"      {Registry.Display(q.Name)}: no vote yet\n");
                }
            }
        }
        return text.ToString().TrimEnd();
    }

    // The latest vote of each peer other than the point's author; null where a peer has not voted.
    private static List<string?> OthersVotes(PointRow p, List<PeerRow> peers, List<VoteRow> votes)
        => peers.Where(q => !q.Name.Equals(p.Author, StringComparison.OrdinalIgnoreCase))
                .Select(q => votes.LastOrDefault(v => v.PointId == p.Id && v.Peer.Equals(q.Name, StringComparison.OrdinalIgnoreCase))?.Vote)
                .ToList();

    private static PointRow? Find(List<PointRow> points, string id)
        => points.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    // The text inside the last fenced block of that name. The last one, because a peer asked to
    // send its blocks again appends the corrected ones.
    private static string? Block(string content, string name)
    {
        MatchCollection found = Regex.Matches(content, @"^[ \t]*```+[ \t]*" + name + @"[ \t]*\r?\n(.*?)^[ \t]*```",
            Loose | RegexOptions.Multiline | RegexOptions.Singleline);
        return found.Count == 0 ? null : found[^1].Groups[1].Value;
    }

    // Models decorate: bullets in front, "(none)" in an empty block.
    private static IEnumerable<string> Lines(string? block)
        => (block ?? "").Split('\n')
            .Select(l => l.Trim().TrimStart('-', '*', ' '))
            .Where(l => l.Length > 0 && !l.Trim('(', ')', '.').Equals("none", StringComparison.OrdinalIgnoreCase));
}
