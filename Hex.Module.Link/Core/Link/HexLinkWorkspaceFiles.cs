using System.Buffers;
using System.Text.Json.Nodes;

namespace Hex.Core;

/// <summary>
/// Workspace path-jail resolution and filtered directory listing for <see cref="HexLinkFiles"/>.
/// </summary>
internal static class HexLinkWorkspaceFiles
{
    public const int MOST_LISTED = HexLinkFiles.MOST_LISTED;
    public const int MOST_PATH = HexLinkFiles.MOST_PATH;

    private static readonly SearchValues<char> InvalidNameChars = SearchValues.Create("<>\"|?*");

    // Windows' names for devices, a file of which name opens the device whatever its folder or extension
    private static readonly HashSet<string> DEVICES = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³"
    };
    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> DeviceLookup =
        DEVICES.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>
    /// A wire path made a full path inside one of the workspace's folders, or refused (not allowed) with why. The full
    /// path is the real one, every link along it followed, which is what's then read or written.
    /// </summary>
    public static string Resolve(IReadOnlyList<HexLinkFolder> folders, string wire, HexExcludes? excludes = null,
        bool respectLinkIgnore = false)
    {
        if (string.IsNullOrEmpty(wire) || wire.Length > MOST_PATH)
            throw Refused(wire, "it's empty or too long");
        if (wire.Contains('\\'))
            throw Refused(wire, "a link's paths use forward slashes");
        if (wire.Contains(':'))
            throw Refused(wire, "a colon is a drive or a stream");
        if (wire[0] == '/')
            throw Refused(wire, "it's rooted, a path starts with the name of a workspace folder");
        foreach (char c in wire)
        {
            if (char.IsControl(c))
                throw Refused(wire, "it has a control character in it");
        }

        ReadOnlySpan<char> trimmed = wire.AsSpan().TrimEnd('/');
        int firstSlash = trimmed.IndexOf('/');
        ReadOnlySpan<char> folderName = firstSlash < 0 ? trimmed : trimmed[..firstSlash];
        HexLinkFolder? folder = null;
        for (int i = 0; i < folders.Count; i++)
        {
            if (folderName.Equals(folders[i].Name, PlatformPaths.Comparison))
            {
                folder = folders[i];
                break;
            }
        }
        if (folder is null)
            throw Refused(wire, $"the workspace has no folder called {folderName.ToString()}");

        ReadOnlySpan<char> rest = firstSlash < 0 ? default : trimmed[(firstSlash + 1)..];
        if (firstSlash >= 0)
        {
            ReadOnlySpan<char> scan = rest;
            while (true)
            {
                int slash = scan.IndexOf('/');
                ReadOnlySpan<char> part = slash < 0 ? scan : scan[..slash];
                Check(wire, part);
                if (slash < 0)
                    break;
                scan = scan[(slash + 1)..];
            }
        }

        string root = Real(Path.GetFullPath(folder.Path));
        string at = root;
        if (firstSlash >= 0)
        {
            ReadOnlySpan<char> walk = rest;
            while (true)
            {
                int slash = walk.IndexOf('/');
                ReadOnlySpan<char> part = slash < 0 ? walk : walk[..slash];
                at = Real(Path.Join(at, part));
                // Followed as it goes, a link at any step (a folder that's a junction to C:\) leaving the folder refused there
                if (!PlatformPaths.IsUnder(at, root))
                    throw Refused(wire, "it leads out of its folder");
                if (slash < 0)
                    break;
                walk = walk[(slash + 1)..];
            }
        }

        // Somewhere a link led to inside the folder, still not .git
        string inside = Path.GetRelativePath(root, at);
        ReadOnlySpan<char> insideSpan = inside;
        while (!insideSpan.IsEmpty)
        {
            int sep = insideSpan.IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            ReadOnlySpan<char> part = sep < 0 ? insideSpan : insideSpan[..sep];
            if (part.Equals(".git", StringComparison.OrdinalIgnoreCase))
                throw Refused(wire, "git's own folder is never shared");
            if (HexLinkTree.CacheArtifact(part) || HexLinkHoldStore.StorageArtifact(part))
                throw Refused(wire, "Link's cache and staging files are never shared");
            if (sep < 0)
                break;
            insideSpan = insideSpan[(sep + 1)..];
        }

        if (firstSlash >= 0)
        {
            string requested = rest.ToString();
            string real = inside.Replace('\\', '/');
            if (!folder.IncludeSystemFiles && (HexLinkSystemFiles.Matches(requested) || HexLinkSystemFiles.Matches(real)))
                throw Refused(wire, "Link excludes operating system metadata in this folder");
            if (respectLinkIgnore)
            {
                HexIgnoreFile? rules = HexLinkIgnore.ForRoot(root).Read();
                if (rules is not null)
                {
                    bool directory = Directory.Exists(at);
                    if (HexLinkIgnore.Matches(rules, requested, directory) || HexLinkIgnore.Matches(rules, real, directory))
                        throw Refused(wire, "the folder's .hex-link-ignore excludes it");
                }
            }
            bool rulesFile = respectLinkIgnore && HexLinkIgnore.IsRulesFile(requested) && HexLinkIgnore.IsRulesFile(real);
            if (excludes is not null && !rulesFile)
            {
                bool directory = Directory.Exists(at);
                if (Excluded(excludes, requested, directory) || Excluded(excludes, real, directory))
                    throw Refused(wire, "the workspace excludes it");
            }
        }

        return at;
    }

    private static bool Excluded(HexExcludes excludes, string relative, bool directory)
    {
        for (int slash = relative.IndexOf('/'); slash >= 0; slash = relative.IndexOf('/', slash + 1))
        {
            if (excludes.Hidden(relative[..slash], folder: true))
                return true;
        }
        return excludes.Hidden(relative, directory);
    }

    internal static bool MayReach(IReadOnlyList<HexLinkFolder> folders, string wire, HexExcludes excludes)
    {
        try
        {
            Resolve(folders, wire, excludes);
            return true;
        }
        catch (HexLinkException)
        {
            return false;
        }
    }

    // A name along a wire path, refused when it isn't a plain one
    internal static void Check(string wire, string part) => Check(wire, part.AsSpan());

    internal static void Check(string wire, ReadOnlySpan<char> part)
    {
        if (part.Length == 0 || part is "." or "..")
            throw Refused(wire, "it has an empty, . or .. part");
        if (part.TrimEnd(". ").Equals(".git", StringComparison.OrdinalIgnoreCase))
            throw Refused(wire, "git's own folder is never shared");
        // Windows takes "name." and "name " as "name", which would get round every check of a name
        if (part[^1] is '.' or ' ')
            throw Refused(wire, "a name ends in a dot or a space");
        if (part.IndexOfAny(InvalidNameChars) >= 0)
            throw Refused(wire, "a name has a character Windows won't take");
        int dot = part.IndexOf('.');
        ReadOnlySpan<char> stem = (dot < 0 ? part : part[..dot]).TrimEnd(' ');
        if (DeviceLookup.Contains(stem))
            throw Refused(wire, $"{stem.ToString()} is a device on Windows");
        // An 8.3 short name (GIT~1 is .git) reaches a file by a name nobody checked
        int tilde = part.IndexOf('~');
        if (OperatingSystem.IsWindows() && tilde >= 0 && tilde + 1 < part.Length && char.IsAsciiDigit(part[tilde + 1]))
            throw Refused(wire, "a short name like GIT~1 isn't taken");
    }

    // Where a path really is, its last part followed when it's a link (to the end of a chain), as it is otherwise
    private static string Real(string path)
    {
        try
        {
            var file = new FileInfo(path);
            FileAttributes attributes = file.Attributes;
            if (attributes == (FileAttributes)(-1) || (attributes & FileAttributes.ReparsePoint) == 0)
                return path;
            FileSystemInfo info = (attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(path) : file;
            return info.LinkTarget is not null && info.ResolveLinkTarget(true) is { } target
                ? Path.GetFullPath(target.FullName) : path;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A link that can't be followed (a loop, a target gone) is no way in
            throw new HexLinkException(HexLinkErrors.NOT_ALLOWED, "A link along that path can't be followed.", new JsonObject { ["needs"] = "a path inside the workspace" });
        }
    }

    private static HexLinkException Refused(string wire, string why) =>
        new(HexLinkErrors.NOT_ALLOWED, $"{(wire.Length > 200 ? wire[..200] + "..." : wire)} isn't a path a link may reach, {why}.",
            new JsonObject { ["needs"] = "a path inside the workspace" });

    /// <summary>
    /// What's in a folder of the workspace, its entries {name, kind (file or folder), size}, folders first. The empty
    /// path lists the workspace's folders themselves. Entries outside the jail and excluded entries are left out.
    /// </summary>
    public static JsonObject List(IReadOnlyList<HexLinkFolder> folders, string wire, HexExcludes? excludes = null)
    {
        var entries = new JsonArray();
        if (string.IsNullOrEmpty(wire))
        {
            foreach (HexLinkFolder folder in folders)
                entries.Add((JsonNode)new JsonObject { ["name"] = folder.Name, ["kind"] = "folder", ["size"] = 0 });
            return new JsonObject { ["path"] = string.Empty, ["entries"] = entries, ["more"] = false };
        }

        excludes ??= HexExcludes.Usual;
        string full = Resolve(folders, wire, excludes);
        if (!Directory.Exists(full))
            throw HexLinkException.NotFound($"There's no folder {wire}.");

        string prefix = wire.TrimEnd('/') + "/";
        var found = new DirectoryInfo(full).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0, ReturnSpecialDirectories = false })
            .Where(info => MayReach(folders, prefix + info.Name, excludes))
            .Take(MOST_LISTED + 1)
            .ToList();
        bool more = found.Count > MOST_LISTED;
        foreach (FileSystemInfo info in found.Take(MOST_LISTED).OrderBy(info => info is FileInfo).ThenBy(info => info.Name, StringComparer.OrdinalIgnoreCase))
        {
            entries.Add((JsonNode)new JsonObject
            {
                ["name"] = info.Name,
                ["kind"] = info is DirectoryInfo ? "folder" : "file",
                ["size"] = info is FileInfo file ? file.Length : 0
            });
        }

        return new JsonObject { ["path"] = wire, ["entries"] = entries, ["more"] = more };
    }
}
