using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ClaudeBridge;

// One peer the bridge launches, as written in agents.json.
internal sealed class PeerDef
{
    public string Name { get; set; } = "";
    public string Letter { get; set; } = "";           // the prefix of its point ids
    public string Model { get; set; } = "";            // shown by `peers`; the launch arguments carry the real model name
    public string Account { get; set; } = "";          // which sign-in it runs under, for the person reading `peers`
    public bool PersonalAccount { get; set; }          // true = ask before sending it client or company work
    public string Format { get; set; } = "";           // what its tool prints: codex-json | agy-stream-json | claude-stream-json
    public string Exe { get; set; } = "";              // full path; %NAME% environment variables are expanded
    public string Effort { get; set; } = "";
    public int TimeoutMinutes { get; set; } = 20;      // per turn
    public string Instructions { get; set; } = "";     // standing instructions passed to the tool, for tools that take them
    public string[] FirstArgs { get; set; } = Array.Empty<string>();    // a first launch
    public string[] ResumeArgs { get; set; } = Array.Empty<string>();   // continuing its own conversation
    public Dictionary<string, string> Env { get; set; } = new();
    // Inherited environment variables to remove before Env is applied, by name prefix. The bridge is
    // usually run from inside a Claude Code session, and a Claude Code peer must not take that
    // session's variables for its own.
    public string[] ClearEnv { get; set; } = Array.Empty<string>();
    // A peer that is turned off stays in the registry but is never launched, by default or by name.
    // DisabledReason says why, for the person reading `peers` or the refusal.
    public bool Enabled { get; set; } = true;
    public string DisabledReason { get; set; } = "";
}

internal sealed class SessionPeerDef
{
    public string Name { get; set; } = "";
    public string Letter { get; set; } = "";
}

// agents.json in the bridge's home folder. It is a file and not a database table because it holds
// paths and command-line flags that differ between machines and are easier to correct by hand.
// The installer writes it once from config\agents.template.json and never overwrites it.
internal sealed class Registry
{
    public static readonly string[] Formats = { "codex-json", "agy-stream-json", "claude-stream-json" };

    public string Owner { get; set; } = "";                         // the person the discussion is for
    public SessionPeerDef SessionPeer { get; set; } = new();        // the peer that takes part from the owner's own session
    public List<PeerDef> Peers { get; set; } = new();

    public static Registry Load()
    {
        if (!File.Exists(Paths.Registry))
            throw new BridgeError($"There is no peer registry at {Paths.Registry}. The installer creates it from config\\agents.template.json.");

        Registry? reg;
        try
        {
            reg = JsonSerializer.Deserialize<Registry>(File.ReadAllText(Paths.Registry), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        }
        catch (JsonException e)
        {
            throw new BridgeError($"{Paths.Registry} is not valid JSON: {e.Message}");
        }
        if (reg == null) throw new BridgeError($"{Paths.Registry} is empty.");

        var problems = new List<string>();
        if (reg.Owner.Length == 0) problems.Add("owner is missing");
        if (reg.SessionPeer.Name.Length == 0 || reg.SessionPeer.Letter.Length != 1) problems.Add("sessionPeer needs a name and a one-letter letter");
        foreach (PeerDef p in reg.Peers)
        {
            string who = p.Name.Length > 0 ? p.Name : "(a peer with no name)";
            if (p.Name.Length == 0) problems.Add("a peer has no name");
            if (p.Letter.Length != 1) problems.Add($"{who}: letter must be one letter");
            if (!Formats.Contains(p.Format)) problems.Add($"{who}: format must be one of {string.Join(", ", Formats)}");
            if (p.Exe.Length == 0) problems.Add($"{who}: exe is missing");
            if (p.FirstArgs.Length == 0 || p.ResumeArgs.Length == 0) problems.Add($"{who}: firstArgs and resumeArgs are both needed");
        }
        var letters = reg.Peers.Select(p => p.Letter).Append(reg.SessionPeer.Letter).Select(l => l.ToUpperInvariant()).ToList();
        if (letters.Distinct().Count() != letters.Count) problems.Add("two peers share a letter");
        var names = reg.Peers.Select(p => p.Name).Append(reg.SessionPeer.Name).Select(n => n.ToLowerInvariant()).ToList();
        if (names.Distinct().Count() != names.Count) problems.Add("two peers share a name (the session peer and a launched peer must differ: a launched Claude model is not this session)");
        if (problems.Count > 0)
            throw new BridgeError($"{Paths.Registry} has problems: " + string.Join("; ", problems) + ".");
        return reg;
    }

    // Peer names are stored in lower case and shown with a capital: astra, Astra.
    public static string Display(string name) => char.ToUpperInvariant(name[0]) + name[1..];

    public PeerDef Peer(string name)
        => Peers.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
           ?? throw new BridgeError($"There is no peer named '{name}' in {Paths.Registry}.");

    // A peer for a new thread: it must exist and be turned on.
    public PeerDef EnabledPeer(string name)
    {
        PeerDef p = Peer(name);
        if (!p.Enabled)
            throw new BridgeError($"{Display(p.Name)} is turned off in {Paths.Registry}"
                + (p.DisabledReason.Length > 0 ? $": {p.DisabledReason}" : ".")
                + " Set \"enabled\": true for it once it can run, and check it with `peers --check`.");
        return p;
    }

    public List<PeerDef> EnabledPeers() => Peers.Where(p => p.Enabled).ToList();
}
