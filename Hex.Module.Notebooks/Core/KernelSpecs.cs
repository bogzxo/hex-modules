using System.Text;
using System.Text.Json.Nodes;

namespace Hex.Core.Notebooks;

/// <summary>
/// A kernel that can be started, out of its kernel.json, the command line that starts it ({connection_file} in it for
/// where the ports and the key are), what it's called, its language, and whether it's interrupted by a signal (the
/// usual) or a message.
/// </summary>
internal sealed record KernelSpec(string Name, string DisplayName, string Language, IReadOnlyList<string> Argv, IReadOnlyDictionary<string, string> Env, bool InterruptByMessage, string Folder);

/// <summary>
/// Finding the kernels on this machine without asking Jupyter, which needn't be installed for a kernel to be. The
/// folders Jupyter looks in (JUPYTER_PATH, the user's, the system's, and the share/jupyter of every Python found), each
/// kernel a folder with a kernel.json. A Python that has ipykernel but never had its kernel.json written gets one made up
/// for it, and "python" at the start of a command line is the Python whose folder it was found in, as Jupyter has it.
/// </summary>
internal static class KernelSpecs
{
    private static string[] defaultWorkspaceFolders = [];

    /// <summary>Updates the workspace/notebook folders used by parameterless <see cref="Find()"/> calls.</summary>
    public static void SetDefaultWorkspaceFolders(IEnumerable<string>? folders) =>
        Volatile.Write(ref defaultWorkspaceFolders, folders is null ? [] : [.. folders.Where(f => !string.IsNullOrWhiteSpace(f))]);

    /// <summary>Every kernel found, deduplicating Python environments by normalized executable path. Slow-ish (looks at disk), off the editor's thread.</summary>
    public static List<KernelSpec> Find() => Find(Volatile.Read(ref defaultWorkspaceFolders));

    /// <summary>Every kernel found, including Python environments in <paramref name="workspaceFolders"/>.</summary>
    public static List<KernelSpec> Find(IEnumerable<string>? workspaceFolders) =>
        FindFromPythons(Pythons(workspaceFolders), includeSystemFolders: true);

    internal static List<KernelSpec> FindFromPythons(IReadOnlyList<string> pythons, IEnumerable<string>? extraKernelFolders = null, bool includeSystemFolders = true)
    {
        var found = new List<KernelSpec>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDisplayNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenPythonExes = new HashSet<string>(PlatformPaths.Comparer);

        void Add(KernelSpec spec)
        {
            bool isPython = string.Equals(spec.Language, "python", StringComparison.OrdinalIgnoreCase);
            string? exe = spec.Argv.Count > 0 ? NormalizeExecutable(spec.Argv[0]) : null;
            if (isPython && exe is not null)
            {
                if (!seenPythonExes.Add(exe))
                    return;

                string label = EnvironmentLabel(exe);
                string name = seenNames.Add(spec.Name) ? spec.Name : MakeUniqueSpecId(spec.Name, label, seenNames);
                string displayName = seenDisplayNames.Add(spec.DisplayName) ? spec.DisplayName : MakeUniqueDisplayName(spec.DisplayName, label, seenDisplayNames);
                if (name != spec.Name || displayName != spec.DisplayName)
                    spec = spec with { Name = name, DisplayName = displayName };
            }
            else
            {
                if (!seenNames.Add(spec.Name))
                    return;
                seenDisplayNames.Add(spec.DisplayName);
            }

            found.Add(spec);
        }

        string? fallbackPython = pythons.FirstOrDefault(HasIpykernel) ?? pythons.FirstOrDefault();
        IEnumerable<string> folders = includeSystemFolders
            ? [.. extraKernelFolders ?? [], .. KernelFolders(pythons)]
            : [.. extraKernelFolders ?? [], .. PythonKernelFolders(pythons)];

        foreach (string folder in folders)
        {
            if (!Directory.Exists(folder))
                continue;

            foreach (string kernel in Directory.EnumerateDirectories(folder).Order(StringComparer.OrdinalIgnoreCase))
            {
                if (Read(kernel, PythonOf(folder, pythons) ?? fallbackPython) is { } spec)
                    Add(spec);
            }
        }

        // A Python with ipykernel in it and no kernel.json of its own
        foreach (string python in pythons)
        {
            if (HasIpykernel(python))
                Add(new KernelSpec("python3", "Python 3 (ipykernel)", "python", [python, "-m", "ipykernel_launcher", "-f", "{connection_file}"], new Dictionary<string, string>(), false, Path.GetDirectoryName(python) ?? string.Empty));
        }

        return found;
    }

    private static string? NormalizeExecutable(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;
        if (!Path.IsPathRooted(command) && !command.Contains(Path.DirectorySeparatorChar) && !command.Contains(Path.AltDirectorySeparatorChar))
            return command;
        try
        {
            return Path.GetFullPath(command).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return command;
        }
    }

    private static string EnvironmentLabel(string pythonExe)
    {
        string prefix = PrefixOf(pythonExe).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? leaf = string.IsNullOrEmpty(prefix) ? null : Path.GetFileName(prefix);
        if (leaf is ".venv" or "venv" or ".conda" or "env")
        {
            string? parent = Path.GetFileName(Path.GetDirectoryName(prefix));
            if (!string.IsNullOrWhiteSpace(parent))
                return $"{parent}/{leaf}";
        }
        return !string.IsNullOrWhiteSpace(leaf) ? leaf : Path.GetFileNameWithoutExtension(pythonExe);
    }

    private static string Slug(string label)
    {
        var sb = new StringBuilder(label.Length);
        bool lastDash = true;
        foreach (char c in label)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
                lastDash = false;
            }
            else if (!lastDash)
            {
                sb.Append('-');
                lastDash = true;
            }
        }
        string slug = sb.ToString().Trim('-');
        return slug.Length > 0 ? slug : "env";
    }

    private static string MakeUniqueSpecId(string baseName, string label, HashSet<string> seenNames)
    {
        string candidate = $"{baseName}-{Slug(label)}";
        if (seenNames.Add(candidate))
            return candidate;
        for (int suffix = 2; ; suffix++)
        {
            string numbered = $"{candidate}-{suffix}";
            if (seenNames.Add(numbered))
                return numbered;
        }
    }

    private static string MakeUniqueDisplayName(string baseDisplay, string label, HashSet<string> seenDisplayNames)
    {
        string candidate = $"{baseDisplay} ({label})";
        if (seenDisplayNames.Add(candidate))
            return candidate;
        for (int suffix = 2; ; suffix++)
        {
            string numbered = $"{baseDisplay} ({label} #{suffix})";
            if (seenDisplayNames.Add(numbered))
                return numbered;
        }
    }

    /// <summary>A kernel.json read, null when there isn't one or it says nothing that can be started.</summary>
    public static KernelSpec? Read(string folder, string? python)
    {
        string file = Path.Combine(folder, "kernel.json");
        if (!File.Exists(file))
            return null;

        try
        {
            if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject spec || spec["argv"] is not JsonArray argv || argv.Count == 0)
                return null;

            var line = argv.Select(part => part?.GetValue<string>() ?? string.Empty).ToList();
            if (python is not null && line[0] is "python" or "python3")
                line[0] = python;

            var env = new Dictionary<string, string>();
            if (spec["env"] is JsonObject vars)
            {
                foreach (var (variable, value) in vars)
                    env[variable] = value?.GetValue<string>() ?? string.Empty;
            }

            string name = Path.GetFileName(folder);
            return new KernelSpec(name, spec["display_name"]?.GetValue<string>() ?? name, spec["language"]?.GetValue<string>() ?? string.Empty,
                line, env, spec["interrupt_mode"]?.GetValue<string>() == "message", folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The kernel for a notebook, the one its metadata names, else the first of its language, else any.</summary>
    public static KernelSpec? For(IReadOnlyList<KernelSpec> specs, string? name, string? language) =>
        specs.FirstOrDefault(spec => string.Equals(spec.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? specs.FirstOrDefault(spec => string.Equals(spec.Language, language, StringComparison.OrdinalIgnoreCase))
        ?? specs.FirstOrDefault();

    private static IEnumerable<string> PythonKernelFolders(IReadOnlyList<string> pythons)
    {
        foreach (string python in pythons)
        {
            string prefix = PrefixOf(python);
            if (prefix.Length > 0)
                yield return Path.Combine(prefix, "share", "jupyter", "kernels");
        }
    }

    // The folders kernels are kept in, in the order Jupyter looks
    private static IEnumerable<string> KernelFolders(IReadOnlyList<string> pythons)
    {
        if (Environment.GetEnvironmentVariable("JUPYTER_PATH") is { Length: > 0 } extra)
        {
            foreach (string part in extra.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                yield return Path.Combine(part, "kernels");
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "jupyter", "kernels");
        else if (OperatingSystem.IsMacOS())
            yield return Path.Combine(home, "Library", "Jupyter", "kernels");
        else
            yield return Path.Combine(Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } data ? data : Path.Combine(home, ".local", "share"), "jupyter", "kernels");

        foreach (string folder in PythonKernelFolders(pythons))
            yield return folder;

        if (OperatingSystem.IsWindows())
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "jupyter", "kernels");
        else
        {
            yield return "/usr/local/share/jupyter/kernels";
            yield return "/usr/share/jupyter/kernels";
        }
    }

    // The Python a kernel folder belongs to, the one it's the share/jupyter/kernels of
    private static string? PythonOf(string folder, IReadOnlyList<string> pythons) =>
        pythons.FirstOrDefault(python => PrefixOf(python) is { Length: > 0 } prefix && PlatformPaths.Same(Path.Combine(prefix, "share", "jupyter", "kernels"), folder));

    /// <summary>Where a Python keeps its things, the folder it's in on Windows and the one over its bin elsewhere.</summary>
    public static string PrefixOf(string python)
    {
        string? folder = Path.GetDirectoryName(python);
        if (string.IsNullOrEmpty(folder))
            return string.Empty;
        if (OperatingSystem.IsWindows())
            return string.Equals(Path.GetFileName(folder), "Scripts", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(folder) ?? folder : folder;
        return Path.GetFileName(folder) == "bin" ? Path.GetDirectoryName(folder) ?? folder : folder;
    }

    // Whether ipykernel is installed into a Python, by its folder, without starting it
    private static bool HasIpykernel(string python)
    {
        string prefix = PrefixOf(python);
        if (prefix.Length == 0)
            return false;
        if (OperatingSystem.IsWindows())
            return Directory.Exists(Path.Combine(prefix, "Lib", "site-packages", "ipykernel"));

        string lib = Path.Combine(prefix, "lib");
        return Directory.Exists(lib) && Directory.EnumerateDirectories(lib, "python3*").Any(version => Directory.Exists(Path.Combine(version, "site-packages", "ipykernel")));
    }

    /// <summary>
    /// The Pythons on this machine, the ones in workspace environments and on the PATH first, then Conda, uv, pyenv,
    /// python.org's installer and Homebrew. Windows' own python.exe that only opens the Store isn't one.
    /// </summary>
    public static List<string> Pythons() => PythonDiscovery.FindPythons();

    public static List<string> Pythons(IEnumerable<string>? workspaceFolders) => PythonDiscovery.FindPythons(workspaceFolders);
}
