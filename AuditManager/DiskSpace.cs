using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AuditManager;

/// <summary>
/// Free space where a folder really is. On Linux every path's root is "/", while the data folder is often a mount of
/// its own (a container's volume, a second disk), so the root says nothing about it.
/// </summary>
internal static class DiskSpace
{
    /// <summary>
    /// What rewriting a database of <paramref name="used"/> bytes lacks: null when it fits, else the space needed and
    /// free on the disk that is too small. The copy goes to SQLite's temp folder, then through the write-ahead log next
    /// to the database, so one disk holding both needs room for two.
    /// </summary>
    public static (long Needed, long Free)? Shortage(string dbFile, long used)
    {
        string dbDir = Path.GetDirectoryName(Path.GetFullPath(dbFile))!;
        string tempDir = Path.GetFullPath(SqliteTempDir());
        var mounts = OperatingSystem.IsWindows() ? null : DriveInfo.GetDrives().Select(d => d.Name).ToList();
        bool sameDisk = OperatingSystem.IsWindows()
            ? string.Equals(Path.GetPathRoot(dbDir), Path.GetPathRoot(tempDir), StringComparison.OrdinalIgnoreCase)
            : MountOf(dbDir, mounts!) == MountOf(tempDir, mounts!);
        if (sameDisk) return Check(dbDir, 2 * used);
        return Check(dbDir, used) ?? Check(tempDir, used);
    }

    private static (long Needed, long Free)? Check(string dir, long needed)
    {
        // Takes any folder: Windows uses its drive, Linux and macOS ask about the folder itself
        long free = new DriveInfo(dir).AvailableFreeSpace;
        return free < needed + needed / 10 ? (needed, free) : null;
    }

    /// <summary>The mount point a Unix path is under: the longest one that is the path or a parent of it.</summary>
    internal static string MountOf(string path, IEnumerable<string> mounts)
    {
        string best = "/";
        foreach (string mount in mounts)
        {
            string m = mount.Length > 1 ? mount.TrimEnd('/') : mount;
            if (m.Length > best.Length && (path == m || path.StartsWith(m + "/", StringComparison.Ordinal))) best = m;
        }
        return best;
    }

    /// <summary>Where SQLite puts its temporary files: on Unix the first of its own list that exists.</summary>
    private static string SqliteTempDir()
    {
        if (OperatingSystem.IsWindows()) return Path.GetTempPath();
        string?[] dirs = { Environment.GetEnvironmentVariable("SQLITE_TMPDIR"), Environment.GetEnvironmentVariable("TMPDIR"), "/var/tmp", "/usr/tmp", "/tmp" };
        return dirs.FirstOrDefault(d => !string.IsNullOrEmpty(d) && Directory.Exists(d)) ?? ".";
    }
}
