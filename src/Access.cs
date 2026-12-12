using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ClaudeBridge;

// What one launch of a peer may read beyond its start folder: the folders its tool is told to
// open ({grants}), and the settings file that carries its deny rules ({settings}).
internal sealed record LaunchAccess(List<string> Dirs, string? Settings);

// A path a launched peer said it could not read, in the ```access block of its post, and what the
// bridge makes of it. Grant is the folder to grant when the session peer can open it; Granted is
// true once a grant in the thread covers it; otherwise Note says why it cannot be granted.
internal sealed record AccessRequest(string Peer, string Path, string? Grant, bool Granted, string Note);

// Read grants. The session peer may open a folder to a launched peer for one thread, provided the
// folder is inside one the registry lists as grantable and is not on the secrets list. Only a
// peer whose tool confines its reading to named folders takes grants: its arguments hold {grants}.
// Codex in its read-only sandbox, and the Antigravity CLI, whose allow list confines nothing, read
// the whole disk already.
internal static class Access
{
    public static bool TakesGrants(PeerDef p) => p.FirstArgs.Concat(p.ResumeArgs).Any(a => a == "{grants}");
    public static bool TakesSettings(PeerDef p) => p.FirstArgs.Concat(p.ResumeArgs).Any(a => a.Contains("{settings}"));

    // The folders this peer may be granted, resolved to where they really are. One that does not
    // exist now (a drive that is not plugged in) is left out.
    public static List<string> GrantableRoots(Registry reg, PeerDef p)
    {
        var roots = new List<string>();
        foreach (string root in p.Grantable ?? reg.Access.Grantable.ToArray())
        {
            string full = Expand(root);
            if (!Directory.Exists(full)) continue;
            try { roots.Add(PathGuard.Trim(PathGuard.RealPath(full))); }
            catch (IOException) { }
        }
        return roots;
    }

    // Checks one grant for one peer and returns the folder to grant. A file is granted as the
    // folder that holds it, because the tools that take grants are given folders. Throws a
    // BridgeError that says why, when it cannot be granted.
    public static string Check(Registry reg, PeerDef p, string requested)
    {
        string who = Registry.Display(p.Name);
        string real;
        try
        {
            real = PathGuard.Resolve(requested.Trim().Trim('"'));
        }
        catch (ArgumentException)
        {
            throw new BridgeError($"{requested}: give the whole path, starting with the drive.");
        }
        catch (Exception e) when (e is IOException || e is NotSupportedException || e is UnauthorizedAccessException)
        {
            throw new BridgeError($"{requested}: the bridge cannot open it to see where it leads ({e.Message}).");
        }

        List<string> roots = GrantableRoots(reg, p);
        string listed = string.Join(", ", p.Grantable ?? reg.Access.Grantable.ToArray());
        if (!roots.Any(r => PathGuard.IsUnder(real, r)))
            throw new BridgeError($"{real} is outside the folders that can be granted to {who}"
                + (listed.Length > 0 ? $" ({listed})" : $": {Paths.Registry} lists none")
                + ". Only " + reg.Owner + " can add a folder to that list.");
        if (SecretReason(reg, real) is string why)
            throw new BridgeError($"{real} is not granted: {why}.");
        if (!File.Exists(real) && !Directory.Exists(real))
            throw new BridgeError($"{real}: there is no such file or folder.");

        // The session peer grants what it may read itself. The bridge runs as the same account, so
        // what it cannot read is not granted.
        try
        {
            if (File.Exists(real)) { using FileStream _ = File.OpenRead(real); }
            else { using IEnumerator<string> e = Directory.EnumerateFileSystemEntries(real).GetEnumerator(); e.MoveNext(); }
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            throw new BridgeError($"{real}: the bridge cannot read it itself ({e.Message}), so it cannot grant it.");
        }

        if (File.Exists(real))
        {
            string folder = Path.GetDirectoryName(real)!;
            if (!roots.Any(r => PathGuard.IsUnder(folder, r)))
                throw new BridgeError($"{real} is a file, and {who} is given folders, not files. The folder that holds it, {folder}, is outside the folders that can be granted.");
            if (SecretReason(reg, folder) is string folderWhy)
                throw new BridgeError($"{real} is a file, and {who} is given folders, not files. The folder that holds it, {folder}, is not granted: {folderWhy}.");
            return folder;
        }
        return PathGuard.Trim(real);
    }

    // Why a resolved path is on the secrets list, or null when it is not.
    public static string? SecretReason(Registry reg, string real)
    {
        string[] parts = real.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        foreach (string entry in reg.Access.SecretList)
        {
            if (IsPath(entry))
            {
                string secret = Expand(entry);
                try { if (File.Exists(secret) || Directory.Exists(secret)) secret = PathGuard.RealPath(secret); }
                catch (IOException) { }
                if (PathGuard.IsUnder(real, secret)) return $"it is {(PathGuard.Trim(real).Equals(PathGuard.Trim(secret), StringComparison.OrdinalIgnoreCase) ? "" : "inside ")}{secret}, which is on the secrets list";
                if (PathGuard.IsUnder(secret, real)) return $"it holds {secret}, which is on the secrets list";
            }
            else
            {
                Regex name = Wildcard(entry);
                foreach (string part in parts.Skip(1))
                    if (name.IsMatch(part)) return $"\"{part}\" matches \"{entry}\" on the secrets list";
            }
        }
        return null;
    }

    // What a launch is given: the standing folders and the thread's grants for {grants}, and the
    // settings file content for {settings}. readable is every folder the launch can read, for the
    // deny rules that are written per drive.
    public static LaunchAccess ForLaunch(Registry reg, PeerDef p, IEnumerable<string> grants, params string[] alsoReadable)
    {
        var dirs = new List<string>();
        if (TakesGrants(p))
            foreach (string d in p.Standing.Select(Expand).Concat(grants))
                // A folder that is gone (a drive unplugged) would stop the tool from starting.
                if (Directory.Exists(d) && !dirs.Contains(d, StringComparer.OrdinalIgnoreCase)) dirs.Add(d);
        string? settings = TakesSettings(p) ? Settings(reg, p, dirs.Concat(alsoReadable)) : null;
        return new LaunchAccess(dirs, settings);
    }

    // The peer's own settings from the registry, with the deny rules added in its tool's form.
    private static string Settings(Registry reg, PeerDef p, IEnumerable<string> readable)
    {
        JsonObject root = p.Settings is JsonElement e ? JsonNode.Parse(e.GetRawText())!.AsObject() : new JsonObject();
        if (root["permissions"] is not JsonObject permissions) root["permissions"] = permissions = new JsonObject();
        if (permissions["deny"] is not JsonArray deny) permissions["deny"] = deny = new JsonArray();
        foreach (string rule in DenyRules(reg, p, readable))
            deny.Add(rule);
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    // Claude Code reads gitignore-style rules: //c/... is an absolute path on drive C, ** any
    // folders between. A name is refused on every drive the launch can read. The Antigravity CLI
    // matches a rule by path only (a folder refuses everything inside it); a name with a pattern
    // does not match there, so only the secrets that are paths are given to it.
    public static List<string> DenyRules(Registry reg, PeerDef p, IEnumerable<string> readable)
    {
        var rules = new List<string>();
        IEnumerable<string> paths = reg.Access.SecretList.Where(IsPath).Concat(p.Deny).Select(Expand);
        if (p.Format == "claude-stream-json")
        {
            List<string> drives = readable.Select(r => Path.GetPathRoot(Path.GetFullPath(r)) ?? "")
                .Where(d => d.Length >= 2 && d[1] == ':').Select(d => char.ToLowerInvariant(d[0]).ToString()).Distinct().ToList();
            foreach (string name in reg.Access.SecretList.Where(s => !IsPath(s)))
                foreach (string d in drives)
                    rules.AddRange(new[] { $"Read(//{d}/**/{name})", $"Read(//{d}/**/{name}/**)" });
            foreach (string path in paths.Where(x => x.Length >= 3 && x[1] == ':'))
            {
                string posix = "//" + char.ToLowerInvariant(path[0]) + PathGuard.Trim(path)[2..].Replace('\\', '/');
                rules.AddRange(new[] { $"Read({posix})", $"Read({posix}/**)" });
            }
        }
        else if (p.Format == "agy-stream-json")
        {
            rules.AddRange(paths.Select(x => $"read_file({PathGuard.Trim(x)})"));
        }
        return rules;
    }

    // Judges what the launched peers asked for in their ```access blocks. covered holds, for each
    // peer, the folders it can read now: its standing folders, the thread's grants and the
    // thread's own folders; granted holds the thread's grants alone.
    public static List<AccessRequest> Requests(Registry reg, IEnumerable<PostRow> posts, Func<string, List<string>> covered, Func<string, List<string>> granted)
    {
        var found = new List<AccessRequest>();
        foreach (PostRow post in posts.Where(p => p.Status == "done"))
        {
            PeerDef? def = reg.Peers.FirstOrDefault(d => d.Name.Equals(post.Peer, StringComparison.OrdinalIgnoreCase));
            if (def == null) continue;
            string who = Registry.Display(def.Name);
            foreach (string path in Ledger.ReadAccess(post.Content).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!TakesGrants(def))
                {
                    found.Add(new AccessRequest(post.Peer, path, null, false, $"{who} reads every folder already, so the cause was not a missing grant (a file over its size limit, or a deny rule)"));
                    continue;
                }
                string resolved;
                try { resolved = PathGuard.Resolve(path); }
                catch (Exception e) when (e is ArgumentException || e is IOException || e is NotSupportedException || e is UnauthorizedAccessException) { resolved = path; }
                if (granted(post.Peer).Any(g => PathGuard.IsUnder(resolved, g)))
                {
                    found.Add(new AccessRequest(post.Peer, path, null, true, "granted"));
                    continue;
                }
                if (covered(post.Peer).Any(c => PathGuard.IsUnder(resolved, c)))
                {
                    found.Add(new AccessRequest(post.Peer, path, null, false, $"{who} could already read it, so the cause was something else"));
                    continue;
                }
                try
                {
                    found.Add(new AccessRequest(post.Peer, path, Check(reg, def, path), false, ""));
                }
                catch (BridgeError e)
                {
                    found.Add(new AccessRequest(post.Peer, path, null, false, e.Message.TrimEnd('.')));
                }
            }
        }
        return found;
    }

    // A secrets entry with a folder in it is a path; one without is a name.
    private static bool IsPath(string entry) => entry.Contains('\\') || entry.Contains('/') || entry.Contains(':');

    public static string Expand(string path) => Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));

    private static Regex Wildcard(string pattern)
        => new("^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
