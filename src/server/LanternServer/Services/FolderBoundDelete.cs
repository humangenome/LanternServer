namespace LanternServer.Services;

/// <summary>
/// The one way an age-based clean-up removes a file: only a plain file that sits directly in the folder that clean-up
/// looks after. Both paths are read as text (<see cref="Path.GetFullPath(string)"/> resolves <c>.</c> and <c>..</c> and
/// follows no link); a network or device path is refused before any file call; a link, whether the entry itself or the
/// folder, is never deleted. Folders above the folder are not checked: a server folder kept on a second drive behind a
/// link is a layout this server already accepts for its backups.
/// </summary>
internal static class FolderBoundDelete
{
    internal enum Outcome
    {
        /// <summary>The file was removed and is gone.</summary>
        Deleted,
        /// <summary>Nothing is at that path (it sits in the folder, so a caller may forget it).</summary>
        Absent,
        /// <summary>Not a plain file directly in the folder: nothing was removed, and nothing should be.</summary>
        Refused,
        /// <summary>The delete was tried and the file is still there: a later pass may try again.</summary>
        Failed,
    }

    internal static Outcome TryDelete(string folder, string path, out string why)
    {
        why = string.Empty;
        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(path))
        {
            why = "no path";
            return Outcome.Refused;
        }
        if (IsNetworkOrDevicePath(folder) || IsNetworkOrDevicePath(path))
        {
            why = "a network or device path";
            return Outcome.Refused;
        }
        if (!Path.IsPathFullyQualified(folder) || !Path.IsPathFullyQualified(path))
        {
            why = "not a full path";
            return Outcome.Refused;
        }

        string fullFolder;
        string fullPath;
        try
        {
            fullFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            why = "the path cannot be read";
            return Outcome.Refused;
        }

        var parent = Path.GetDirectoryName(fullPath);
        if (parent is null || !string.Equals(Path.TrimEndingDirectorySeparator(parent), fullFolder, PathComparison))
        {
            why = "not directly in " + fullFolder;
            return Outcome.Refused;
        }

        // The entry's own attributes: neither call follows a link.
        FileAttributes entry;
        try
        {
            entry = File.GetAttributes(fullPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Outcome.Absent;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            why = "its attributes cannot be read (" + ex.GetType().Name + ")";
            return Outcome.Refused;
        }
        if ((entry & FileAttributes.ReparsePoint) != 0)
        {
            why = "a link";
            return Outcome.Refused;
        }
        if ((entry & FileAttributes.Directory) != 0)
        {
            why = "a folder";
            return Outcome.Refused;
        }
        try
        {
            if ((File.GetAttributes(fullFolder) & FileAttributes.ReparsePoint) != 0)
            {
                why = "its folder is a link";
                return Outcome.Refused;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            why = "the folder's attributes cannot be read (" + ex.GetType().Name + ")";
            return Outcome.Refused;
        }

        try
        {
            File.Delete(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            why = ex.GetType().Name;
            return Outcome.Failed;
        }
        if (File.Exists(fullPath))
        {
            why = "still there after the delete";
            return Outcome.Failed;
        }
        return Outcome.Deleted;
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool IsNetworkOrDevicePath(string value) =>
        value.StartsWith(@"\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal);
}
