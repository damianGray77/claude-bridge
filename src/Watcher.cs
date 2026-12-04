using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace ClaudeBridge;

// `claude-bridge watch`: prints a thread's dialogue in a terminal, as it happens. It reads the
// thread's events.jsonl and nothing else, and changes nothing.
//
// The launched peers work at the same time, so their text cannot simply be printed as it arrives
// or the two would be mixed together mid-sentence. The watcher shows one peer live and holds what
// the others write until that one has finished, then prints it.
internal static class Watcher
{
    private static bool midLine;   // the cursor is part-way along a line of a peer's text

    public static int Run(long? thread, bool follow)
    {
        long id = thread ?? Store.Use(db =>
        {
            long latest = 0;
            Db.Run(db, "SELECT COALESCE(MAX(id), 0) FROM threads;", null, s => latest = Db.Long(s, 0));
            return latest;
        });
        string path = Paths.Events(id);
        if (!File.Exists(path)) throw new BridgeError(thread == null ? "There are no threads to watch yet." : $"There is no thread {id}.");

        string? live = null;                                                  // the peer being shown as it writes
        var held = new List<(string Who, string Step, string Kind, string Text)>();   // what the others did meanwhile
        var colours = new Dictionary<string, ConsoleColor>();
        var pending = new StringBuilder();
        var buffer = new char[8192];

        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), Encoding.UTF8);
        while (true)
        {
            int read = reader.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                if (!follow) break;
                Thread.Sleep(300);
                continue;
            }
            pending.Append(buffer, 0, read);

            // Only whole lines: the writer may be half-way through the last one.
            string text = pending.ToString();
            int lastBreak = text.LastIndexOf('\n');
            if (lastBreak < 0) continue;
            pending.Clear().Append(text, lastBreak + 1, text.Length - lastBreak - 1);

            foreach (string line in text[..lastBreak].Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                using JsonDocument doc = JsonDocument.Parse(line);
                JsonElement e = doc.RootElement;
                string who = e.GetProperty("who").GetString()!, step = e.GetProperty("step").GetString()!;
                string kind = e.GetProperty("kind").GetString()!, body = e.GetProperty("text").GetString()!;

                if (kind is "begin" or "post" or "ledger" or "state" or "closed" || who == "bridge")
                {
                    Show(who, step, kind, body, colours, heading: kind == "post");
                    if (kind == "closed") return 0;
                    continue;
                }

                // From here on it is something a launched peer did while working.
                if (live == null)
                {
                    live = who;
                    Show(who, step, "heading", "", colours, heading: true);
                }
                if (who != live)
                {
                    held.Add((who, step, kind, body));
                    continue;
                }
                Show(who, step, kind, body, colours, heading: false);
                if (kind != "end") continue;

                // The live peer has finished. Print what the next one did meanwhile; if that one
                // is still working, it becomes the live one.
                live = null;
                while (live == null && held.Count > 0)
                {
                    string next = held[0].Who;
                    Show(next, held[0].Step, "heading", "", colours, heading: true);
                    foreach (var item in held.Where(h => h.Who == next)) Show(item.Who, item.Step, item.Kind, item.Text, colours, heading: false);
                    if (!held.Any(h => h.Who == next && h.Kind == "end")) live = next;
                    held.RemoveAll(h => h.Who == next);
                }
            }
        }
        if (midLine) Console.WriteLine();
        return 0;
    }

    private static void Show(string who, string step, string kind, string text, Dictionary<string, ConsoleColor> colours, bool heading)
    {
        if (who != "bridge" && !colours.ContainsKey(who))
            colours[who] = new[] { ConsoleColor.Yellow, ConsoleColor.Green, ConsoleColor.Cyan, ConsoleColor.Magenta }[colours.Count % 4];
        ConsoleColor colour = who == "bridge" ? ConsoleColor.White : colours[who];

        // Anything but a continuing piece of text starts on a line of its own.
        if (midLine && kind != "chunk")
        {
            Console.WriteLine();
            midLine = false;
        }
        if (heading)
        {
            Console.ForegroundColor = colour;
            Console.WriteLine($"\n{Registry.Display(who)}{(step.Length > 0 ? ", " + step : "")}");
        }

        switch (kind)
        {
            case "begin":
                Console.ForegroundColor = ConsoleColor.White;
                Console.WriteLine($"\n================ {text} ================");
                break;
            case "post":
                Console.ForegroundColor = colour;
                Console.WriteLine(text.Trim());
                break;
            case "chunk":
                Console.ForegroundColor = colour;
                Console.Write(text);
                midLine = !text.EndsWith('\n');
                break;
            case "step":
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine($"  . {text}");
                break;
            case "end":
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine($"  [{Registry.Display(who)}: {text}]");
                break;
            case "error":
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"  ! {text}");
                break;
            case "ledger":
                Console.ForegroundColor = ConsoleColor.Gray;
                Console.WriteLine($"\n{text}");
                break;
            case "heading":
                break;
            default:   // state, closed, info
                Console.ForegroundColor = who == "bridge" ? ConsoleColor.White : ConsoleColor.DarkGray;
                Console.WriteLine(who == "bridge" ? $"\n{text}" : $"  ({text})");
                break;
        }
        Console.ResetColor();
    }
}
