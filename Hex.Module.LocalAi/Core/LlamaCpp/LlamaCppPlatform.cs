using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Hex.Core;

/// <summary>The graphics card llama.cpp would run on: who made it, its name, its memory, and the CUDA its driver runs (NVIDIA's).</summary>
internal sealed record LlamaCppGpu(string Vendor, string Name, long MemoryMiB, Version? Cuda = null)
{
    public const string NVIDIA = "nvidia", AMD = "amd", APPLE = "apple", INTEL = "intel", OTHER = "other";
}

/// <summary>
/// The machine llama.cpp is set up for: its system (windows, macos, linux), its processor (x64, arm64), its memory and
/// its graphics card, null when none was found. Found once by <see cref="Detect"/>, every fact what the system says, the
/// card's from nvidia-smi for NVIDIA's and the system's list of display adapters for the rest.
/// </summary>
internal sealed partial record LlamaCppPlatform(string Os, string Arch, long MemoryMiB, LlamaCppGpu? Gpu)
{
    public const string WINDOWS = "windows", MACOS = "macos", LINUX = "linux";

    /// <summary>The memory llama.cpp can count on: a GPU's own, or on a Mac with one memory for both, the part the GPU may use.</summary>
    public long VramMiB => Gpu is { Vendor: LlamaCppGpu.APPLE } ? MemoryMiB * 2 / 3 : Gpu?.MemoryMiB ?? 0;

    /// <summary>The system this is, in llama.cpp's words.</summary>
    public static string ThisOs => OperatingSystem.IsWindows() ? WINDOWS : OperatingSystem.IsMacOS() ? MACOS : LINUX;

    /// <summary>The processor this is, x64 or arm64.</summary>
    public static string ThisArch => RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";

    /// <summary>What this machine is, asked of the system and the card's own tools. Slow (a few hundred ms), never on the editor's thread.</summary>
    public static LlamaCppPlatform Detect()
    {
        string os = ThisOs, arch = ThisArch;
        long memory = (os == MACOS ? MacosMemoryMiB() : null) ?? (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024));
        LlamaCppGpu? gpu = null;

        if (os == MACOS && arch == "arm64")
            gpu = new LlamaCppGpu(LlamaCppGpu.APPLE, "Apple silicon", memory);
        else if (Run("nvidia-smi", "--query-gpu=name,memory.total,driver_version --format=csv,noheader,nounits") is { } cards
                 && Run("nvidia-smi", string.Empty) is { } header)
            gpu = NvidiaGpu(cards, header);
        gpu ??= os == WINDOWS ? WindowsGpu() : os == LINUX ? LinuxGpu() : null;

        return new LlamaCppPlatform(os, arch, memory, gpu);
    }

    /// <summary>Total graphics memory in bytes across Windows, macOS, and Linux, 0 when unknown.</summary>
    public static long DetectVramBytes()
    {
        string os = ThisOs, arch = ThisArch;
        if (os == MACOS && arch == "arm64")
        {
            long memMiB = MacosMemoryMiB() ?? (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024));
            return (memMiB * 2 / 3) * 1024L * 1024L;
        }
        if (Run("nvidia-smi", "--query-gpu=name,memory.total,driver_version --format=csv,noheader,nounits") is { } cards
            && NvidiaGpu(cards, string.Empty) is { MemoryMiB: > 0 } nvidia)
            return nvidia.MemoryMiB * 1024L * 1024L;
        LlamaCppGpu? gpu = os == WINDOWS ? WindowsGpu() : os == LINUX ? LinuxGpu() : null;
        return (gpu?.MemoryMiB ?? 0) * 1024L * 1024L;
    }

    /// <summary>
    /// The biggest NVIDIA card nvidia-smi lists (name, memory in MiB, driver per line) and the CUDA its driver runs, from
    /// the header of nvidia-smi on its own ("CUDA Version: 12.4", newer drivers "CUDA UMD Version: 13.5"). Null with no card.
    /// </summary>
    public static LlamaCppGpu? NvidiaGpu(string cards, string header)
    {
        LlamaCppGpu? best = null;
        foreach (string line in cards.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] parts = line.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 2 || !long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long mib))
                continue;
            if (best is null || mib > best.MemoryMiB)
                best = new LlamaCppGpu(LlamaCppGpu.NVIDIA, parts[0], mib);
        }

        if (best is null)
            return null;
        Match cuda = CudaVersion().Match(header);
        return cuda.Success && Version.TryParse(cuda.Groups[1].Value, out Version? version) ? best with { Cuda = version } : best;
    }

    [GeneratedRegex(@"CUDA (?:UMD )?Version:\s*([0-9]+\.[0-9]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CudaVersion();

    /// <summary>Who made a display adapter, by its name, as the vendors name their cards.</summary>
    public static string VendorOf(string name) => name.ToLowerInvariant() switch
    {
        var n when n.Contains("nvidia") || n.Contains("geforce") || n.Contains("quadro") || n.Contains("rtx") => LlamaCppGpu.NVIDIA,
        var n when n.Contains("amd") || n.Contains("radeon") => LlamaCppGpu.AMD,
        var n when n.Contains("intel") || n.Contains("arc") || n.Contains("iris") => LlamaCppGpu.INTEL,
        _ => LlamaCppGpu.OTHER,
    };

    private static string VendorOfPciId(uint vendorId) => vendorId switch
    {
        0x10DE => LlamaCppGpu.NVIDIA,
        0x1002 => LlamaCppGpu.AMD,
        0x8086 => LlamaCppGpu.INTEL,
        _ => LlamaCppGpu.OTHER,
    };

    private static LlamaCppGpu? WindowsGpu() => WindowsDxgiGpu() ?? WindowsRegistryGpu() ?? WindowsWmiGpu();

    // DXGI gives exact 64-bit DedicatedVideoMemory (> 4 GiB) without spawning PowerShell
    private static unsafe LlamaCppGpu? WindowsDxgiGpu()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        nint factory = 0;
        try
        {
            Guid iid = new(0x770aae78, 0xf26f, 0x4dba, 0xa8, 0x29, 0x25, 0x3c, 0x83, 0xd1, 0xb3, 0x87);
            if (CreateDXGIFactory1(&iid, &factory) != 0 || factory == 0)
                return null;

            LlamaCppGpu? best = null;
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(nint**)factory)[12];
            const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
            const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2;

            for (uint i = 0; ; i++)
            {
                nint adapter = 0;
                int hr = enumAdapters1(factory, i, &adapter);
                if (hr == DXGI_ERROR_NOT_FOUND || hr != 0 || adapter == 0)
                    break;
                try
                {
                    DxgiAdapterDesc1 desc = default;
                    var getDesc1 = (delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc1*, int>)(*(nint**)adapter)[10];
                    if (getDesc1(adapter, &desc) != 0 || (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0)
                        continue;

                    ReadOnlySpan<char> span = new(desc.Description, 128);
                    int nul = span.IndexOf('\0');
                    string name = (nul >= 0 ? span[..nul] : span).ToString().Trim();
                    string vendor = VendorOfPciId(desc.VendorId) is { } known && known != LlamaCppGpu.OTHER ? known : VendorOf(name);
                    if (vendor == LlamaCppGpu.OTHER && name.Contains("Basic", StringComparison.OrdinalIgnoreCase))
                        continue;

                    long mib = (long)((ulong)desc.DedicatedVideoMemory / (1024 * 1024));
                    var card = new LlamaCppGpu(vendor, name, mib);
                    if (best is null || Rank(card) > Rank(best))
                        best = card;
                }
                finally
                {
                    ReleaseCom(adapter);
                }
            }
            return best;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            if (factory != 0)
                ReleaseCom(factory);
        }
    }

    private static unsafe void ReleaseCom(nint instance)
    {
        if (instance != 0)
            ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)instance)[2])(instance);
    }

    [LibraryImport("dxgi.dll")]
    private static unsafe partial int CreateDXGIFactory1(Guid* riid, nint* factory);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DxgiAdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    // Registry HardwareInformation.qwMemorySize holds 64-bit VRAM size without the 32-bit WMI AdapterRAM cap
    private static LlamaCppGpu? WindowsRegistryGpu()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            using Microsoft.Win32.RegistryKey? displayClass = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (displayClass is null)
                return null;
            LlamaCppGpu? best = null;
            foreach (string sub in displayClass.GetSubKeyNames())
            {
                if (sub.Length != 4 || !sub.All(char.IsAsciiDigit))
                    continue;
                using Microsoft.Win32.RegistryKey? adapter = displayClass.OpenSubKey(sub);
                if (adapter is null)
                    continue;
                string? name = RegistryString(adapter.GetValue("HardwareInformation.AdapterString"))
                    ?? RegistryString(adapter.GetValue("DriverDesc"));
                long? bytes = RegistryBytes(adapter.GetValue("HardwareInformation.qwMemorySize"))
                    ?? RegistryBytes(adapter.GetValue("HardwareInformation.MemorySize"));
                if (ParseWindowsRegistryGpu(name, bytes) is { } card && (best is null || Rank(card) > Rank(best)))
                    best = card;
            }
            return best;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return null;
        }
    }

    internal static LlamaCppGpu? ParseWindowsRegistryGpu(string? name, long? memoryBytes)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        string trimmed = name.Trim();
        string vendor = VendorOf(trimmed);
        if (vendor == LlamaCppGpu.OTHER && trimmed.Contains("Basic", StringComparison.OrdinalIgnoreCase))
            return null;
        long mib = memoryBytes is > 0 ? memoryBytes.Value / (1024 * 1024) : 0;
        return new LlamaCppGpu(vendor, trimmed, mib);
    }

    internal static string? RegistryString(object? raw) => raw switch
    {
        string text when !string.IsNullOrWhiteSpace(text) => text.TrimEnd('\0').Trim(),
        byte[] bytes when bytes.Length >= 2 => System.Text.Encoding.Unicode.GetString(bytes).TrimEnd('\0').Trim(),
        _ => null,
    };

    internal static long? RegistryBytes(object? raw) => raw switch
    {
        long qword when qword > 0 => qword,
        ulong uqword when uqword > 0 => (long)Math.Min(uqword, long.MaxValue),
        int dword when dword != 0 => unchecked((uint)dword),
        uint udword when udword > 0 => udword,
        byte[] { Length: >= 8 } qbytes => BitConverter.ToInt64(qbytes, 0),
        byte[] { Length: >= 4 } dbytes => BitConverter.ToUInt32(dbytes, 0),
        _ => null,
    };

    // Last-resort WMI fallback when neither DXGI nor registry returns an adapter
    private static LlamaCppGpu? WindowsWmiGpu()
    {
        string? said = Run("powershell", "-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_VideoController | ForEach-Object { $_.Name + '|' + $_.AdapterRAM }\"");
        if (said is null)
            return null;
        LlamaCppGpu? best = null;
        foreach (string line in said.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] parts = line.Split('|');
            string vendor = VendorOf(parts[0]);
            if (vendor == LlamaCppGpu.OTHER && parts[0].Contains("Basic", StringComparison.OrdinalIgnoreCase))
                continue;
            long mib = parts.Length > 1 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long bytes) ? bytes / (1024 * 1024) : 0;
            var card = new LlamaCppGpu(vendor, parts[0], mib);
            if (best is null || Rank(card) > Rank(best))
                best = card;
        }
        return best;
    }

    private static long? MacosMemoryMiB() => ParseSysctlMemsize(Run("sysctl", "-n hw.memsize"));

    internal static long? ParseSysctlMemsize(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;
        string trimmed = output.Trim();
        int colon = trimmed.LastIndexOf(':');
        if (colon >= 0)
            trimmed = trimmed[(colon + 1)..].Trim();
        return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long bytes) && bytes > 0
            ? bytes / (1024 * 1024)
            : null;
    }

    // Linux reads DRM sysfs mem_info_vram_total for AMD/Intel VRAM and pairs it with lspci adapter names
    private static LlamaCppGpu? LinuxGpu() => LinuxGpuFrom("/sys/class/drm", Run("lspci", string.Empty));

    internal static LlamaCppGpu? LinuxGpuFrom(string drmRoot, string? lspciOutput)
    {
        LlamaCppGpu? best = null;
        if (Directory.Exists(drmRoot))
        {
            string[] cards;
            try { cards = Directory.GetDirectories(drmRoot, "card*"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { cards = []; }

            foreach (string cardDir in cards)
            {
                if (!IsDrmCardDirectory(Path.GetFileName(cardDir)))
                    continue;
                string deviceDir = Path.Combine(cardDir, "device");
                string vramPath = Path.Combine(deviceDir, "mem_info_vram_total");
                if (!File.Exists(vramPath))
                    continue;
                string? rawVram = TryReadText(vramPath);
                if (!long.TryParse(rawVram?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long bytes) || bytes <= 0)
                    continue;
                long mib = bytes / (1024 * 1024);
                string vendor = ParsePciVendor(TryReadText(Path.Combine(deviceDir, "vendor")));
                string name = LspciNameForVendor(lspciOutput, vendor) ?? vendor switch
                {
                    LlamaCppGpu.AMD => "AMD GPU",
                    LlamaCppGpu.INTEL => "Intel GPU",
                    LlamaCppGpu.NVIDIA => "NVIDIA GPU",
                    _ => "GPU",
                };
                var card = new LlamaCppGpu(vendor, name, mib);
                if (best is null || Rank(card) > Rank(best))
                    best = card;
            }
        }
        return best ?? ParseLspciGpu(lspciOutput);
    }

    private static bool IsDrmCardDirectory(string name)
    {
        if (!name.StartsWith("card", StringComparison.Ordinal) || name.Length <= 4)
            return false;
        for (int i = 4; i < name.Length; i++)
            if (!char.IsAsciiDigit(name[i]))
                return false;
        return true;
    }

    private static string ParsePciVendor(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "0x1002" => LlamaCppGpu.AMD,
        "0x10de" => LlamaCppGpu.NVIDIA,
        "0x8086" => LlamaCppGpu.INTEL,
        _ => LlamaCppGpu.OTHER,
    };

    private static string? LspciNameForVendor(string? lspciOutput, string vendor)
    {
        if (string.IsNullOrEmpty(lspciOutput))
            return null;
        foreach (string line in lspciOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!IsDisplayControllerLine(line))
                continue;
            int colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon < 0)
                continue;
            string name = line[(colon + 2)..].Trim();
            if (VendorOf(name) == vendor)
                return name;
        }
        return null;
    }

    private static LlamaCppGpu? ParseLspciGpu(string? lspciOutput)
    {
        if (string.IsNullOrEmpty(lspciOutput))
            return null;
        LlamaCppGpu? best = null;
        foreach (string line in lspciOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!IsDisplayControllerLine(line))
                continue;
            int colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon < 0)
                continue;
            string name = line[(colon + 2)..].Trim();
            var card = new LlamaCppGpu(VendorOf(name), name, 0);
            if (best is null || Rank(card) > Rank(best))
                best = card;
        }
        return best;
    }

    private static bool IsDisplayControllerLine(string line) =>
        line.Contains("VGA", StringComparison.Ordinal)
        || line.Contains("3D controller", StringComparison.Ordinal)
        || line.Contains("Display controller", StringComparison.Ordinal);

    private static string? TryReadText(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // A discrete card before a built-in one
    private static int Rank(LlamaCppGpu card) => card.Vendor switch
    {
        LlamaCppGpu.NVIDIA => 3,
        LlamaCppGpu.AMD => 2,
        LlamaCppGpu.INTEL => 1,
        _ => 0,
    } * 1_000_000 + (int)Math.Min(card.MemoryMiB, 999_999);

    // What a program prints, null when it isn't there, fails or takes more than five seconds
    private static string? Run(string program, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            });
            if (process is null)
                return null;
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                return null;
            }
            return process.ExitCode == 0 ? output.GetAwaiter().GetResult() : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
