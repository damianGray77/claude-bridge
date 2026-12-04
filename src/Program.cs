using System.Linq;
using System.Runtime.InteropServices;

// Native DLLs (kernel32, winsqlite3) load from System32 only, never from the app folder.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace ClaudeBridge;

internal static class Program
{
    // One program, two uses. Given a command name it is the proposal-discussion tool. Given
    // anything else (in practice --peer ..., as Claude Desktop and Claude Code are set up to start
    // it) it is the original tool server.
    private static int Main(string[] args)
        => args.Length > 0 && Commands.Names.Contains(args[0]) ? Commands.Run(args) : McpServer.Run(args);
}
