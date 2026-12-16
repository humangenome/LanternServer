using System.IO.Compression;

namespace LanternServer.Services;

/// <summary>
/// What a world zip may be and unpack to. The upload is capped (<c>MaxUploadBytes</c>), but a small zip can unpack to
/// far more than its own size and fill the disk the game and every other server on the machine share. So every entry
/// is checked BEFORE the game is stopped and before anything is written: first, from the records at the file's tail and
/// before anything opens it, the size of its list of entries (<see cref="CheckListFromTail"/>); then from that list (its
/// central directory) the count, the names, the paths, each entry's stated size, the total, and the free space it
/// would leave on the drive the save folder really lives on; then, in one read of the data that writes nothing, that
/// each entry really is the size and checksum it states. The unpack itself counts the bytes it really writes as a
/// second line. The same set the sibling servers check, on its own on top of 0.1.139.
/// </summary>
internal static class RestoreZipLimits
{
    internal sealed record Caps(long MaxTotalBytes, int MaxEntries, long MaxEntryBytes, long FreeSpaceFloorBytes);

    /// <summary>The longest name one part of a path may have on Windows (NTFS stores 255 UTF-16 units).</summary>
    internal const int MaxNamePartLength = 255;

    /// <summary>
    /// The most the zip's list of entries (its central directory) may take, measured from where the list starts to the
    /// end record. .NET reads the whole list into memory when it opens a zip, so this is checked from the file's tail
    /// before anything opens it: a 512 MB upload could otherwise hold millions of empty entries whose list alone takes
    /// gigabytes of memory. 10,000 entries with long names fit well inside it.
    /// </summary>
    internal const long MaxListBytes = 16L * 1024 * 1024;

    private const uint EndRecordSignature = 0x06054b50;
    private const uint Zip64EndRecordSignature = 0x06064b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const int EndRecordLength = 22;
    private const int Zip64LocatorLength = 20;
    private const int Zip64EndRecordFixedLength = 56;
    private const int ListRecordMinLength = 46;

    /// <summary>
    /// Why the zip may not even be opened, read only from the records at its tail, or null when it may: the end record
    /// (and the ZIP64 end record and its locator, when there are any) must be there, must fit the file and each other,
    /// must describe one disk, and must state at most <paramref name="maxEntries"/> entries; the list, measured from its
    /// start offset to the end record, must be at most <see cref="MaxListBytes"/> and end exactly where the end record
    /// starts, and be long enough for the entries it states. The stated count alone can lie, so the list's size is what
    /// bounds the memory. Run before any <see cref="ZipFile.OpenRead"/> of a zip someone else sent.
    /// </summary>
    internal static string? CheckListFromTail(string zipPath, int maxEntries)
    {
        try
        {
            using var f = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
            var length = f.Length;
            if (length < EndRecordLength)
                return "has no end record (the file is cut short or is not a zip)";

            // The end record is the last thing in the file, followed only by its comment (at most 65,535 bytes). Like
            // .NET's reader, take the one nearest the end.
            var tailLength = (int)Math.Min(length, EndRecordLength + ushort.MaxValue);
            var tail = ReadAt(f, length - tailLength, tailLength);
            var at = -1;
            for (var i = tailLength - EndRecordLength; i >= 0; i--)
            {
                if (U32(tail, i) == EndRecordSignature) { at = i; break; }
            }
            if (at < 0)
                return "has no end record (the file is cut short or is not a zip)";
            var endAt = length - tailLength + at;
            if (endAt + EndRecordLength + U16(tail, at + 20) != length)
                return "has an end record that does not fit the file";

            long disk = U16(tail, at + 4), listDisk = U16(tail, at + 6);
            long onThisDisk = U16(tail, at + 8), count = U16(tail, at + 10);
            long listSize = U32(tail, at + 12), listStart = U32(tail, at + 16);
            var saturated = disk == ushort.MaxValue || listDisk == ushort.MaxValue || onThisDisk == ushort.MaxValue ||
                            count == ushort.MaxValue || listSize == uint.MaxValue || listStart == uint.MaxValue;

            // The list ends where the end record starts, or, in a ZIP64 zip, where the ZIP64 end record starts.
            var listEnd = endAt;
            var locatorAt = endAt - Zip64LocatorLength;
            var locator = locatorAt >= 0 ? ReadAt(f, locatorAt, Zip64LocatorLength) : null;
            if (locator is not null && U32(locator, 0) == Zip64LocatorSignature)
            {
                if (U32(locator, 4) != 0 || U32(locator, 16) > 1)
                    return "spans more than one disk";
                var z64At = I64(locator, 8);
                if (z64At < 0 || z64At > locatorAt - Zip64EndRecordFixedLength)
                    return "has a ZIP64 end record that does not fit the file";
                var z64 = ReadAt(f, z64At, Zip64EndRecordFixedLength);
                if (U32(z64, 0) != Zip64EndRecordSignature)
                    return "has a ZIP64 locator that points at no ZIP64 end record";
                var z64Size = I64(z64, 4);
                if (z64Size < Zip64EndRecordFixedLength - 12 || z64At + 12 + z64Size != locatorAt)
                    return "has ZIP64 records that do not fit each other";
                long z64Disk = U32(z64, 16), z64ListDisk = U32(z64, 20);
                long z64OnThisDisk = I64(z64, 24), z64Count = I64(z64, 32);
                long z64ListSize = I64(z64, 40), z64ListStart = I64(z64, 48);
                // A field the end record states in full must say what the ZIP64 record says: a reader that trusts
                // either one must see the same list.
                if ((disk != ushort.MaxValue && disk != z64Disk) ||
                    (listDisk != ushort.MaxValue && listDisk != z64ListDisk) ||
                    (onThisDisk != ushort.MaxValue && onThisDisk != z64OnThisDisk) ||
                    (count != ushort.MaxValue && count != z64Count) ||
                    (listSize != uint.MaxValue && listSize != z64ListSize) ||
                    (listStart != uint.MaxValue && listStart != z64ListStart))
                    return "has an end record and a ZIP64 end record that do not fit each other";
                disk = z64Disk; listDisk = z64ListDisk; onThisDisk = z64OnThisDisk; count = z64Count;
                listSize = z64ListSize; listStart = z64ListStart;
                listEnd = z64At;
            }
            else if (saturated)
            {
                return "has an end record that points to a ZIP64 record that is not there";
            }

            if (disk != 0 || listDisk != 0 || onThisDisk != count)
                return "spans more than one disk";
            if (count < 0 || count > maxEntries)
                return $"states {count} entries (limit {maxEntries})";
            if (listStart < 0 || listSize < 0 || listStart > listEnd)
                return "has a list of entries that does not fit the file";
            var measured = listEnd - listStart;
            if (measured > MaxListBytes)
                return $"has a list of entries of {measured} bytes (limit {MaxListBytes})";
            if (listStart + listSize != listEnd)
                return "has a list of entries that does not end where its end record starts";
            if (listSize < ListRecordMinLength * count)
                return "states more entries than its list can hold";
            return null;
        }
        catch (Exception)
        {
            return "could not be read";
        }
    }

    private static byte[] ReadAt(FileStream f, long offset, int count)
    {
        var buffer = new byte[count];
        f.Seek(offset, SeekOrigin.Begin);
        f.ReadExactly(buffer, 0, count);
        return buffer;
    }

    private static ushort U16(byte[] b, int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at, 2));

    private static uint U32(byte[] b, int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at, 4));

    // A ZIP64 field is unsigned 64-bit; read as signed, a value over long.MaxValue is negative and refused by the checks.
    private static long I64(byte[] b, int at) => System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(at, 8));

    /// <summary>
    /// Why the zip may not be unpacked under <paramref name="caps"/>, or null when it may. Reads only the zip's list
    /// of entries, so it is cheap; <see cref="CheckStatedSizesHold"/> reads the data. <paramref name="freeBytes"/> is
    /// the free space on the drive the unpack writes to; null means it could not be read, and the zip is refused
    /// (free space that cannot be read is a refusal before the stop, never a skipped check).
    /// </summary>
    internal static string? CheckBeforeUnpack(ZipArchive archive, Caps caps, long? freeBytes)
    {
        var entries = archive.Entries;
        if (entries.Count > caps.MaxEntries)
            return $"has {entries.Count} entries (limit {caps.MaxEntries})";
        var comparer = StringComparer.OrdinalIgnoreCase;
        var files = new HashSet<string>(comparer);
        var folders = new HashSet<string>(comparer);
        long total = 0;
        foreach (var e in entries)
        {
            var name = e.FullName;
            if (HasNameWindowsCannotStore(name))
                return "has an entry whose name Windows cannot store as a plain file (a ':', '*', '?', '\"', '<', '>', '|' or control character)";
            if (HasNameWindowsTreatsSpecially(name))
                return "has an entry whose name Windows treats as something other than a plain file (a device name such as CON, NUL, COM1 or LPT1, with or without an extension, or a name ending in a dot or a space)";
            if (LeavesTheFolder(name))
                return "has an entry whose path leaves the folder it unpacks into";
            if (HasNamePartTooLong(name))
                return $"has an entry with a name longer than {MaxNamePartLength} characters";
            var isFolder = name.EndsWith('/') || name.EndsWith('\\');
            if (isFolder && e.Length != 0)
                return "has a folder entry that carries data";
            if (e.Length < 0 || e.Length > caps.MaxEntryBytes)
                return $"has an entry of {e.Length} bytes unpacked (limit {caps.MaxEntryBytes} per file)";
            total += e.Length;
            if (total > caps.MaxTotalBytes)
                return $"unpacks to more than {caps.MaxTotalBytes} bytes in all";

            var parts = PathParts(name);
            if (parts.Count == 0) continue;
            for (var i = 1; i < parts.Count; i++) folders.Add(string.Join('/', parts.Take(i)));
            var whole = string.Join('/', parts);
            if (isFolder) folders.Add(whole);
            else files.Add(whole);
        }
        foreach (var f in files)
        {
            if (folders.Contains(f))
                return "has a name that is both a file and a folder";
        }
        if (freeBytes is not long free)
            return "cannot be checked against the free space on the drive (it could not be read)";
        if (total + caps.FreeSpaceFloorBytes > free)
            return $"unpacks to {total} bytes, which would leave less than {caps.FreeSpaceFloorBytes} bytes free on the drive ({free} free now)";
        return null;
    }

    /// <summary>
    /// Read every entry's data once, writing nothing, and say why when an entry's data is not the size it states or
    /// does not match its CRC-32 checksum. A zip can state small sizes and hold far more; the zip reader stops a
    /// compressed entry at the size it states, so such an entry would otherwise unpack cut short, and only its
    /// checksum shows that. Run after <see cref="CheckBeforeUnpack"/> passed, so the reading is bounded by the caps:
    /// an entry is read at most one buffer past what it states. A zip whose data cannot be read throws.
    /// </summary>
    internal static string? CheckStatedSizesHold(ZipArchive archive)
    {
        var buffer = new byte[81920];
        foreach (var e in archive.Entries)
        {
            long held = 0;
            var crc = 0xFFFFFFFFu;
            using var s = e.Open();
            int n;
            while ((n = s.Read(buffer, 0, buffer.Length)) > 0)
            {
                held += n;
                if (held > e.Length)
                    return $"has an entry that holds more than the {e.Length} bytes it states";
                crc = Crc32Update(crc, buffer.AsSpan(0, n));
            }
            if (held != e.Length)
                return $"has an entry that holds {held} bytes but states {e.Length}";
            if ((crc ^ 0xFFFFFFFFu) != e.Crc32)
                return "has an entry whose data does not match its checksum (the zip is damaged or states false sizes)";
        }
        return null;
    }

    // CRC-32 as zip uses it (IEEE 802.3, reflected, polynomial 0xEDB88320).
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    private static uint Crc32Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    // The parts of an entry's path, '/' and '\' both separators, with "." dropped and ".." applied. Only called after
    // LeavesTheFolder passed, so ".." never climbs above the top.
    private static List<string> PathParts(string fullName)
    {
        var parts = new List<string>();
        foreach (var part in fullName.Replace('\\', '/').Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return parts;
    }

    internal static bool HasNamePartTooLong(string fullName) =>
        fullName.Replace('\\', '/').Split('/').Any(p => p.Length > MaxNamePartLength);

    // ZipFile.ExtractToDirectory renames these characters to '_' on Windows; the unpack below writes the name as given,
    // so a ':' would become an alternate data stream of another file. A game's own save never uses them, so such a zip
    // is refused before anything is stopped.
    internal static bool HasNameWindowsCannotStore(string fullName)
    {
        foreach (var ch in fullName)
        {
            if (ch < 32 || ch is ':' or '*' or '?' or '"' or '<' or '>' or '|') return true;
        }
        return false;
    }

    // Names Windows does not store as the plain file or folder they spell: a device name (CON, NUL, COM1 ...) opens the
    // device, with or without an extension ("nul.sav", "CON .txt"), and Windows drops a trailing dot or space, so
    // "World.sav." lands on World.sav. Checked in every part of the path, both separators. A game's own save never uses them.
    private static readonly HashSet<string> DeviceNames = BuildDeviceNames();

    private static HashSet<string> BuildDeviceNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" };
        for (var i = 0; i <= 9; i++) { names.Add("COM" + i); names.Add("LPT" + i); }
        foreach (var sup in new[] { "\u00B9", "\u00B2", "\u00B3" }) { names.Add("COM" + sup); names.Add("LPT" + sup); }
        return names;
    }

    internal static bool HasNameWindowsTreatsSpecially(string fullName)
    {
        foreach (var part in fullName.Replace('\\', '/').Split('/'))
        {
            if (part.Length == 0 || part == "." || part == "..") continue;
            if (part[^1] is '.' or ' ') return true;
            var dot = part.IndexOf('.');
            var stem = (dot < 0 ? part : part[..dot]).TrimEnd(' ');
            if (DeviceNames.Contains(stem)) return true;
        }
        return false;
    }

    /// <summary>
    /// Does an entry's path leave the folder it unpacks into? Rooted paths ("/x", "\\server\x", "C:x") and any ".."
    /// that climbs above the top count, with '/' and '\' both read as separators whatever system the server runs on.
    /// The unpack checks the real resolved path again.
    /// </summary>
    internal static bool LeavesTheFolder(string fullName)
    {
        var n = fullName.Replace('\\', '/');
        if (n.StartsWith('/')) return true;
        if (n.Length >= 2 && n[1] == ':') return true;
        var depth = 0;
        foreach (var part in n.Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                if (--depth < 0) return true;
                continue;
            }
            depth++;
        }
        return false;
    }

    /// <summary>
    /// Unpack every entry into <paramref name="destDir"/> (an empty staging folder the caller just made), after
    /// running <see cref="CheckBeforeUnpack"/> again, refusing any path that leaves it, and stopping with
    /// <see cref="InvalidDataException"/> as soon as an entry writes more than it stated or the total passes the cap.
    /// Same layout as <c>ZipFile.ExtractToDirectory(..., overwriteFiles: true)</c>. Nothing is written through a link:
    /// the staging folder and every folder the unpack makes under it are checked to be real folders as they are made,
    /// and a file that is a link is never opened (<see cref="IOException"/>).
    /// </summary>
    internal static void ExtractWithinCaps(string zipPath, string destDir, Caps caps, long? freeBytes)
    {
        var tailWhy = CheckListFromTail(zipPath, caps.MaxEntries);
        if (tailWhy is not null) throw new InvalidDataException("The zip " + tailWhy);
        using var archive = ZipFile.OpenRead(zipPath);
        var why = CheckBeforeUnpack(archive, caps, freeBytes);
        if (why is not null) throw new InvalidDataException("The zip " + why);

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = Path.GetFullPath(destDir);
        if (!root.EndsWith(Path.DirectorySeparatorChar)) root += Path.DirectorySeparatorChar;
        var rootProblem = FolderProblem(root);
        if (rootProblem is not null || !Directory.Exists(root))
            throw new IOException("The unpack stopped: " + (rootProblem ?? $"the folder {root} does not exist"));
        var plainFolders = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
        {
            Path.TrimEndingDirectorySeparator(root),
        };
        var buffer = new byte[81920];
        long written = 0;
        foreach (var entry in archive.Entries)
        {
            var target = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!target.StartsWith(root, comparison))
                throw new IOException("A zip entry points outside the folder it unpacks into.");
            if (Path.GetFileName(target).Length == 0)
            {
                if (entry.Length != 0) throw new IOException("A zip folder entry carries data.");
                MakePlainFolders(root, target, plainFolders);
                continue;
            }
            MakePlainFolders(root, Path.GetDirectoryName(target)!, plainFolders);
            if (IsLink(target))
                throw new IOException("The unpack stopped: " + target + " is a link or junction.");
            long thisEntry = 0;
            using (var src = entry.Open())
            using (var dst = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                int n;
                while ((n = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    thisEntry += n;
                    written += n;
                    if (thisEntry > entry.Length)
                        throw new InvalidDataException("A zip entry unpacks to more than the size it states.");
                    if (written > caps.MaxTotalBytes)
                        throw new InvalidDataException($"The zip unpacks to more than {caps.MaxTotalBytes} bytes in all.");
                    dst.Write(buffer, 0, n);
                }
            }
            try { File.SetLastWriteTime(target, entry.LastWriteTime.DateTime); } catch { /* as ExtractToFile: best effort */ }
        }
    }

    /// <summary>
    /// Make <paramref name="folder"/> under the unpack root one level at a time, checking each level is a real folder
    /// (not a link, not a file) before anything goes into it. <paramref name="checkedFolders"/> holds the levels
    /// already checked in this unpack, so each is looked at once.
    /// </summary>
    private static void MakePlainFolders(string root, string folder, HashSet<string> checkedFolders)
    {
        var top = Path.TrimEndingDirectorySeparator(root);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (checkedFolders.Contains(full)) return;
        var current = top;
        foreach (var part in Path.GetRelativePath(top, full).Split(
                     new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            current = Path.Combine(current, part);
            if (checkedFolders.Contains(current)) continue;
            if (FolderProblem(current) is string before)
                throw new IOException("The unpack stopped: " + before);
            Directory.CreateDirectory(current);
            if (FolderProblem(current) is string after)
                throw new IOException("The unpack stopped: " + after);
            checkedFolders.Add(current);
        }
    }

    // Null when the path does not exist yet or is a real folder; otherwise why it may not be written into.
    private static string? FolderProblem(string path)
    {
        try
        {
            var info = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
            if (!Exists(info)) return null;
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return $"{info.FullName} is a link or junction";
            if ((info.Attributes & FileAttributes.Directory) == 0) return $"{info.FullName} is a file, not a folder";
            return null;
        }
        catch (Exception)
        {
            return $"{path} could not be read";
        }
    }

    // A file or folder that is a link (a symbolic link, or a junction on Windows). A path that cannot be read counts
    // as one, so nothing is written to it.
    private static bool IsLink(string path)
    {
        try
        {
            var info = new FileInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
            return Exists(info) && (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception)
        {
            return true;
        }
    }

    // Exists is false for a link whose target is gone; its attributes are still readable then.
    private static bool Exists(FileSystemInfo info) => (int)info.Attributes != -1;

    /// <summary>
    /// Free bytes on the disk that really holds <paramref name="path"/>, or null when it cannot be read. The path is
    /// resolved through every link in it first (a server folder can be a link from C: to D:), then measured on the
    /// drive or mount that holds the resolved path.
    /// </summary>
    internal static long? FreeBytesOf(string path)
    {
        try
        {
            var mounts = DriveInfo.GetDrives().Select(d => d.Name).ToList();
            return FreeBytesOf(path, mounts, m => new DriveInfo(m).AvailableFreeSpace);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The measuring step of <see cref="FreeBytesOf(string)"/>, with the mount list and the measure passed in (tests).</summary>
    internal static long? FreeBytesOf(string path, IEnumerable<string> mounts, Func<string, long?> freeOfMount)
    {
        try
        {
            var mount = LongestMountOf(RealPath(path), mounts);
            return mount is null ? null : freeOfMount(mount);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// <paramref name="path"/> with every link in it followed to its final target (symbolic links, and junctions on
    /// Windows), from the top folder down. Parts that do not exist yet are kept as written.
    /// </summary>
    internal static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        for (var hop = 0; hop < 40; hop++)
        {
            var root = Path.GetPathRoot(full) ?? "";
            var parts = full[root.Length..].Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries);
            var current = root;
            string? moved = null;
            for (var i = 0; i < parts.Length; i++)
            {
                current = Path.Combine(current, parts[i]);
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (!info.Exists && info.LinkTarget is null) break;
                if (info.LinkTarget is null) continue;
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null) continue;
                moved = Path.GetFullPath(Path.Combine(new[] { StripDevicePrefix(target.FullName) }.Concat(parts.Skip(i + 1)).ToArray()));
                break;
            }
            if (moved is null || string.Equals(moved, full, StringComparison.Ordinal)) return full;
            full = moved;
        }
        return full;
    }

    // Windows can hand a link target back in its device form: \??\D:\x or \\?\D:\x, and \\?\UNC\server\share for a share.
    private static string StripDevicePrefix(string p)
    {
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + p[8..];
        if (p.StartsWith(@"\??\", StringComparison.Ordinal) || p.StartsWith(@"\\?\", StringComparison.Ordinal)) return p[4..];
        return p;
    }

    /// <summary>The mount (drive root on Windows) that holds <paramref name="realPath"/>: the longest one it sits under.</summary>
    internal static string? LongestMountOf(string realPath, IEnumerable<string> mounts)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var p = WithSeparator(realPath);
        string? best = null;
        foreach (var m in mounts)
        {
            if (string.IsNullOrEmpty(m)) continue;
            var mm = WithSeparator(m);
            if (p.StartsWith(mm, comparison) && (best is null || mm.Length > WithSeparator(best).Length)) best = m;
        }
        return best;
    }

    private static string WithSeparator(string p) =>
        p.EndsWith(Path.DirectorySeparatorChar) || p.EndsWith(Path.AltDirectorySeparatorChar) ? p : p + Path.DirectorySeparatorChar;
}
