using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace Hex.Core;

internal sealed partial class HexLinkTree
{
    private sealed class HiddenFolderCache(HexExcludes rules)
    {
        public HexExcludes Rules { get; } = rules;
        public ConcurrentDictionary<string, bool> Folders { get; } = new(StringComparer.Ordinal);
    }

    private HiddenFolderCache? hiddenCache;

    internal bool TryRelative(string wire, [NotNullWhen(true)] out string? relative)
    {
        int prefixLength = Folder.Name.Length + 1;
        if (wire.Length > prefixLength &&
            wire.StartsWith(Folder.Name, StringComparison.Ordinal) &&
            wire[Folder.Name.Length] == '/')
        {
            relative = wire[prefixLength..];
            return true;
        }

        relative = null;
        return false;
    }

    private string[] HeldPaths(HexIgnoreFile? linkRules)
    {
        if (Holds is not { } holds)
            return [];
        var paths = new List<string>();
        foreach (HexLinkHold entry in holds.List())
        {
            if (TryRelative(entry.Path, out string? relative) && !HexLinkIgnore.Matches(linkRules, relative))
            {
                paths.Add(entry.Path);
                if (paths.Count == MaximumHoldNotices)
                    break;
            }
        }
        return paths.Count == 0 ? [] : [.. paths];
    }

    internal bool HoldsRelative(string relative) => Holds?.IsHeld(Folder.Name + "/" + relative) == true;

    internal static bool SyncArtifact(string relative)
    {
        ReadOnlySpan<char> name = relative.AsSpan(relative.LastIndexOf('/') + 1);
        return CacheArtifact(name) || HexLinkHoldStore.StoragePath(relative) || name.Contains(HexLinkSync.THEIRS, StringComparison.OrdinalIgnoreCase) ||
            (!name.IsEmpty && name[0] == '.' && name.EndsWith(".hexlink", StringComparison.OrdinalIgnoreCase)) ||
            (name.Length == 46 && name.StartsWith(".hex-save-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal));
    }

    internal static bool CacheArtifact(ReadOnlySpan<char> name) =>
        (name.Length == 72 && name.EndsWith(".hexpart", StringComparison.OrdinalIgnoreCase)) ||
        (name.Length == 75 && name.StartsWith("tree-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".cache", StringComparison.OrdinalIgnoreCase));

    internal static bool HasGitSegment(ReadOnlySpan<char> relative)
    {
        while (true)
        {
            int slash = relative.IndexOf('/');
            ReadOnlySpan<char> part = slash < 0 ? relative : relative[..slash];
            if (part.Equals(".git", StringComparison.OrdinalIgnoreCase))
                return true;
            if (slash < 0)
                return false;
            relative = relative[(slash + 1)..];
        }
    }

    internal void NoteCase(string relative)
    {
        if (PlatformPaths.Comparison == StringComparison.OrdinalIgnoreCase)
            movedCase[relative] = relative;
    }

    internal string CanonicalCase(string relative) => movedCase.TryGetValue(relative, out string? spelling) ? spelling : relative;

    internal bool IsSoleSpelling(string relative) => SoleSpelling(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)));

    private static bool SoleSpelling(string full)
    {
        string? directory = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return false;
        string name = Path.GetFileName(full);
        var options = new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = false, AttributesToSkip = 0 };
        bool found = false;
        try
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(directory, name, options))
            {
                string leaf = Path.GetFileName(path);
                if (!leaf.Equals(name, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (found || leaf != name)
                    return false;
                found = true;
            }
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }

        return found;
    }

    internal static bool OnlyCase(string a, string b) => a != b && a.Equals(b, StringComparison.OrdinalIgnoreCase);

    internal static void RenameCase(string from, string to, string expected)
    {
        string parent = Path.GetDirectoryName(from)!;
        if (!OnlyCase(from, to) || Path.GetDirectoryName(to) != parent)
            throw HexLinkException.Invalid("Link can rename the case of a file within its current directory.");

        // Use the editor/CAS publication gate for both names. Acquire in one order on case-sensitive disks.
        bool sourceFirst = string.CompareOrdinal(from, to) < 0;
        using IDisposable first = HexLinkFiles.LockForLocalWrite(sourceFirst ? from : to);
        using IDisposable? second = PlatformPaths.Comparer.Equals(from, to) ? null : HexLinkFiles.LockForLocalWrite(sourceFirst ? to : from);
        if (!SoleSpelling(from) || RegularFile(from, parent) is null || HexLinkFiles.HashOf(from) != expected)
            throw new HexLinkException(HexLinkErrors.CONFLICT, "The file changed or its name collides with another file.");
        File.Move(from, to, overwrite: false);
    }

    internal bool ExcludesSystemPath(string relative) =>
        !Folder.IncludeSystemFiles && HexLinkSystemFiles.Matches(relative);

    private bool Hidden(string relative, bool folder = false)
    {
        if (ExcludesSystemPath(relative))
            return true;
        if (!folder && HexLinkIgnore.IsRulesFile(relative))
            return false;
        HexExcludes rules = excludes();
        if (rules.Hidden(relative, folder))
            return true;
        int last = relative.LastIndexOf('/');
        return last > 0 && HiddenFolder(rules, relative.AsSpan(0, last));
    }

    // The folders a path is under, each asked of the rules once for as long as these are the rules, not again for each of its files
    private bool HiddenFolder(HexExcludes rules, ReadOnlySpan<char> folder)
    {
        HiddenFolderCache? cache = Volatile.Read(ref hiddenCache);
        if (cache is null || !ReferenceEquals(cache.Rules, rules))
        {
            var next = new HiddenFolderCache(rules);
            HiddenFolderCache? existing = Interlocked.CompareExchange(ref hiddenCache, next, cache);
            cache = existing == cache ? next : existing!;
            if (!ReferenceEquals(cache.Rules, rules))
            {
                cache = next;
                Volatile.Write(ref hiddenCache, cache);
            }
        }
        return HiddenFolderIn(cache, folder);
    }

    private static bool HiddenFolderIn(HiddenFolderCache cache, ReadOnlySpan<char> folder)
    {
        var lookup = cache.Folders.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(folder, out bool known))
            return known;
        int slash = folder.LastIndexOf('/');
        bool hidden = cache.Rules.Hidden(folder.ToString(), folder: true) || (slash > 0 && HiddenFolderIn(cache, folder[..slash]));
        if (cache.Folders.Count < 100_000)
            lookup[folder] = hidden;
        return hidden;
    }

    private void RequireRoot() => RequireRoot(Root);

    private static void RequireRoot(string root)
    {
        FileAttributes attributes = File.GetAttributes(root);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException($"The workspace folder {root} is unavailable.");
    }

    private bool HasGitMarker()
    {
        for (DirectoryInfo? dir = new(Root); dir is not null; dir = dir.Parent)
        {
            try
            {
                File.GetAttributes(Path.Combine(dir.FullName, ".git"));
                return true;
            }
            catch (FileNotFoundException)
            {
            }
        }

        return false;
    }

    internal static void CheckCount(int count)
    {
        if (count > MOST_FILES)
            throw new HexLinkException(HexLinkErrors.TOO_BIG, $"The working tree exceeds {MOST_FILES:N0} files.");
    }

    // A path inside the folder that's a plain one, nothing of .git, no .. or a rooted one
    private static bool Plain(string relative)
    {
        if (relative.Length == 0 || relative[0] == '/' || relative.AsSpan().IndexOfAny('\\', ':') >= 0)
            return false;
        ReadOnlySpan<char> rest = relative;
        while (true)
        {
            int slash = rest.IndexOf('/');
            ReadOnlySpan<char> part = slash < 0 ? rest : rest[..slash];
            if (part.Length == 0 || part is "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase))
                return false;
            if (slash < 0)
                return true;
            rest = rest[(slash + 1)..];
        }
    }

    private static bool HasControlChar(string text)
    {
        foreach (char c in text)
        {
            if (char.IsControl(c))
                return true;
        }
        return false;
    }
}
