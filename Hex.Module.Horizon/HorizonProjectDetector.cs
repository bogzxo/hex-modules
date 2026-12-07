using System.Xml.Linq;

using Hex.Core.Projects;

namespace Hex.Core;

/// <summary>A runnable Horizon game project detected in the workspace.</summary>
public sealed record HorizonGameProject(
    string ProjectPath,
    string Name,
    string WorkingDirectory,
    string? TargetFramework);

/// <summary>
/// Inspects workspace <c>.csproj</c> files to find runnable Horizon game projects
/// (<c>OutputType</c> is <c>Exe</c> or <c>WinExe</c> and references <c>Horizon.csproj</c> or <c>bogzxo.Horizon.Engine</c>).
/// </summary>
public static class HorizonProjectDetector
{
    private const string HORIZON_PACKAGE_ID = "bogzxo.Horizon.Engine";

    private static readonly HashSet<string> IdeProjectNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Hex",
        "Hex.Dawn",
        "Hex.Dusk",
        "Hex.Photos"
    };

    /// <summary>Checks whether <paramref name="projectPath"/> is a runnable Horizon game project.</summary>
    public static bool IsHorizonGameProject(string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
            return false;
        string stem = Path.GetFileNameWithoutExtension(projectPath);
        if (IdeProjectNames.Contains(stem))
            return false;
        return TryInspect(projectPath, out HorizonGameProject? game) && game is not null && !IdeProjectNames.Contains(game.Name);
    }

    /// <summary>
    /// Inspects <paramref name="projectPath"/> and returns metadata when it is a runnable Horizon project.
    /// </summary>
    public static bool TryInspect(string projectPath, out HorizonGameProject? gameProject)
    {
        gameProject = null;
        if (string.IsNullOrWhiteSpace(projectPath) || !File.Exists(projectPath))
            return false;

        try
        {
            XDocument doc = XDocument.Load(projectPath, LoadOptions.None);
            XElement? root = doc.Root;
            if (root is null)
                return false;

            string? outputType = null;
            string? targetFramework = null;
            string? assemblyName = null;
            bool referencesHorizon = false;

            foreach (XElement element in root.Descendants())
            {
                string localName = element.Name.LocalName;
                if (localName.Equals("OutputType", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(element.Value))
                        outputType = element.Value.Trim();
                }
                else if (localName.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(element.Value))
                        targetFramework = element.Value.Trim();
                }
                else if (localName.Equals("TargetFrameworks", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(targetFramework))
                {
                    string[] split = element.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (split.Length > 0)
                        targetFramework = split[0];
                }
                else if (localName.Equals("AssemblyName", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(element.Value))
                        assemblyName = element.Value.Trim();
                }
                else if (localName.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase))
                {
                    string? include = element.Attribute("Include")?.Value;
                    if (!string.IsNullOrWhiteSpace(include) && IsHorizonProjectReference(include))
                        referencesHorizon = true;
                }
                else if (localName.Equals("PackageReference", StringComparison.OrdinalIgnoreCase))
                {
                    string? include = element.Attribute("Include")?.Value;
                    if (!string.IsNullOrWhiteSpace(include) && include.Equals(HORIZON_PACKAGE_ID, StringComparison.OrdinalIgnoreCase))
                        referencesHorizon = true;
                }
            }

            if (!referencesHorizon)
                return false;

            if (outputType is null ||
                (!outputType.Equals("Exe", StringComparison.OrdinalIgnoreCase) &&
                 !outputType.Equals("WinExe", StringComparison.OrdinalIgnoreCase)))
                return false;

            string fullPath = Path.GetFullPath(projectPath);
            string projectName = assemblyName ?? Path.GetFileNameWithoutExtension(fullPath);
            string workingDir = Path.GetDirectoryName(fullPath) ?? Environment.CurrentDirectory;
            gameProject = new HorizonGameProject(fullPath, projectName, workingDir, targetFramework);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Scans workspace folders (or pre-discovered project paths) for runnable Horizon game projects.
    /// Excludes Hex's own executable projects (<c>Hex</c>, <c>Hex.Dawn</c>, <c>Hex.Dusk</c>, <c>Hex.Photos</c>)
    /// when a monorepo contains both Horizon/Hex and game projects.
    /// </summary>
    public static List<HorizonGameProject> FindInWorkspace(
        IEnumerable<string> workspaceFolders,
        IEnumerable<string>? knownProjects = null,
        string? activeFile = null,
        bool includeIdeProjects = false)
    {
        var seen = new HashSet<string>(PlatformPaths.Comparer);
        var found = new List<HorizonGameProject>();

        if (knownProjects is not null)
        {
            foreach (string path in knownProjects)
                TryAdd(path, seen, found, includeIdeProjects);
        }

        foreach (string folder in workspaceFolders)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                continue;

            try
            {
                foreach (string csproj in EnumerateCsprojFiles(folder))
                    TryAdd(csproj, seen, found, includeIdeProjects);
            }
            catch
            {
            }
        }

        string? activeDir = string.IsNullOrWhiteSpace(activeFile) ? null : Path.GetDirectoryName(Path.GetFullPath(activeFile));
        found.Sort((a, b) =>
        {
            if (activeDir is not null)
            {
                bool aNear = PlatformPaths.IsUnder(activeDir, a.WorkingDirectory) || PlatformPaths.IsUnder(a.WorkingDirectory, activeDir);
                bool bNear = PlatformPaths.IsUnder(activeDir, b.WorkingDirectory) || PlatformPaths.IsUnder(b.WorkingDirectory, activeDir);
                if (aNear != bNear)
                    return aNear ? -1 : 1;
            }
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        return found;
    }

    private static void TryAdd(
        string csprojPath,
        HashSet<string> seen,
        List<HorizonGameProject> found,
        bool includeIdeProjects)
    {
        if (string.IsNullOrWhiteSpace(csprojPath))
            return;

        string fullPath;
        try { fullPath = Path.GetFullPath(csprojPath); }
        catch { return; }

        if (!seen.Add(fullPath))
            return;

        string fileStem = Path.GetFileNameWithoutExtension(fullPath);
        if (!includeIdeProjects && IdeProjectNames.Contains(fileStem))
            return;

        if (TryInspect(fullPath, out HorizonGameProject? game) && game is not null)
        {
            if (!includeIdeProjects && IdeProjectNames.Contains(game.Name))
                return;
            found.Add(game);
        }
    }

    private static bool IsHorizonProjectReference(string include)
    {
        string normalized = include.Replace('\\', '/').Trim();
        string fileName = Path.GetFileName(normalized);
        return fileName.Equals("Horizon.csproj", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> EnumerateCsprojFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            string[] files;
            try { files = Directory.GetFiles(dir, "*.csproj", SearchOption.TopDirectoryOnly); }
            catch { continue; }

            for (int i = 0; i < files.Length; i++)
                yield return files[i];

            string[] subdirs;
            try { subdirs = Directory.GetDirectories(dir); }
            catch { continue; }

            for (int i = 0; i < subdirs.Length; i++)
            {
                string name = Path.GetFileName(subdirs[i]);
                if (name.Equals("bin", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                    || name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                    || name.Equals(".vs", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
                    continue;
                stack.Push(subdirs[i]);
            }
        }
    }
}
