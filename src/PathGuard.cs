using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ClaudeBridge;

// Where a path really leads, and whether that is inside a given folder. Shared by the tool
// server's file tools and by read grants, which both draw a boundary around folders.
//
// ".." is defeated by making the path absolute and canonical. A symbolic link or a junction is
// defeated by resolving the deepest part of the path that exists to its real location on disk
// (GetFinalPathNameByHandle) before the containment check. The part that does not exist yet
// cannot lead anywhere else: it has no links to follow and no "..".
internal static class PathGuard
{
    // The real, absolute location of a path, links followed. Throws ArgumentException for a path
    // that is not absolute or not well formed, and IOException when the part that exists cannot
    // be opened to resolve it.
    public static string Resolve(string requested)
    {
        if (string.IsNullOrWhiteSpace(requested) || !Path.IsPathRooted(requested))
            throw new ArgumentException("not absolute");
        string full = Path.GetFullPath(requested);

        // Walk up to the deepest ancestor that actually exists on disk.
        string? probe = full;
        while (probe != null && !File.Exists(probe) && !Directory.Exists(probe))
        {
            string? parent = Path.GetDirectoryName(probe);
            probe = string.IsNullOrEmpty(parent) || parent == probe ? null : parent;
        }
        if (probe == null) return full;

        string realProbe = RealPath(probe);
        string remainder = full.Length > probe.Length ? full[probe.Length..].TrimStart('\\', '/') : "";
        return remainder.Length == 0 ? realProbe : Path.GetFullPath(Path.Combine(realProbe, remainder));
    }

    // True when path is root itself or anything inside it. Both should already be resolved.
    public static bool IsUnder(string path, string root)
    {
        string p = Trim(path), r = Trim(root);
        return p.Equals(r, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    // Without a trailing separator, so that C:\ and C:\Data\ compare like C: and C:\Data.
    public static string Trim(string path) => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    // ----- Win32: resolve a path to its true on-disk location, following all links -----

    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_SHARE_ALL = 0x00000007;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

    public static string RealPath(string existingPath)
    {
        using SafeFileHandle h = CreateFileW(existingPath, 0, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (h.IsInvalid)
            throw new IOException($"cannot open '{existingPath}' (win32 error {Marshal.GetLastWin32Error()})");

        var sb = new StringBuilder(512);
        uint res = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
        if (res == 0)
            throw new IOException($"GetFinalPathNameByHandle failed (win32 error {Marshal.GetLastWin32Error()})");
        if (res > sb.Capacity)
        {
            sb.EnsureCapacity((int)res + 1);
            res = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
            if (res == 0) throw new IOException($"GetFinalPathNameByHandle failed (win32 error {Marshal.GetLastWin32Error()})");
        }

        string p = sb.ToString();
        if (p.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + p.Substring(8);
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) return p.Substring(4);
        return p;
    }
}
