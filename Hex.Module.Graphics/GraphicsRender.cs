using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;

using Hex.Core;
using Hex.Core.Modules;
using Horizon.Graphics;

namespace Hex.Dawn;

/// <summary>
/// CPU rendering of SVG and mathematical typesetting for previews, notebooks and agent chat. Loads the optional
/// <c>Hex.Notebooks.Render</c> native library or its managed development copy when Graphics first needs a render.
/// </summary>
internal sealed unsafe partial class GraphicsRenderBackend : IGraphicsService
{
    private const string LibraryName = "Hex.Notebooks.Render";
    private const int ExpectedAbiVersion = 1;

    private static readonly BackendSlot Backend = new();
    private static NativeExports? nativeExports => Backend.Native;
    private static ManagedFallback? managedFallback => Backend.Managed;

    /// <param name="density">How many pixels a unit of the layout is, see <see cref="GraphicsRender.LeastDensity"/>.</param>
    public GraphicPixels Svg(string source, float density)
    {
        EnsureEnabled();
        if (source.Length > GraphicsRender.MaxSource)
            throw new ArgumentException("SVG output exceeds the rendering limit.");

        EnsureBackend();
        if (nativeExports is { } native)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(source);
            fixed (byte* srcPtr = utf8)
            {
                int w = 0, h = 0, pixLen = 0, errLen = 0;
                float natW = 0, natH = 0;
                byte* pixPtr = null, errPtr = null;
                int rc = native.RenderSvg(srcPtr, utf8.Length, density,
                    &w, &h, &natW, &natH, &pixPtr, &pixLen, &errPtr, &errLen);
                return UnpackBitmap(native, rc, w, h, natW, natH, pixPtr, pixLen, errPtr, errLen);
            }
        }

        if (managedFallback is { } managed)
        {
            int rc = managed.RenderSvg(source, density, out int w, out int h, out float natW, out float natH, out byte[] pixels, out string? error);
            return UnpackManagedBitmap(rc, w, h, natW, natH, pixels, error);
        }

        throw BackendUnavailableException();
    }

    /// <param name="density">How many pixels a unit of the layout is, see <see cref="GraphicsRender.LeastDensity"/>.</param>
    public GraphicPixels Math(string source, float density, bool prose = false, bool transparent = false, float width = 600, float zoom = 1)
    {
        EnsureEnabled();
        if (source.Length > 32_000)
            throw new ArgumentException("Math output exceeds the rendering limit.");

        EnsureBackend();
        if (nativeExports is { } native)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(source);
            fixed (byte* srcPtr = utf8)
            {
                int w = 0, h = 0, pixLen = 0, errLen = 0;
                float natW = 0, natH = 0;
                byte* pixPtr = null, errPtr = null;
                int rc = native.RenderMath(srcPtr, utf8.Length, density, prose ? 1 : 0, transparent ? 1 : 0, width, zoom,
                    &w, &h, &natW, &natH, &pixPtr, &pixLen, &errPtr, &errLen);
                return UnpackBitmap(native, rc, w, h, natW, natH, pixPtr, pixLen, errPtr, errLen);
            }
        }

        if (managedFallback is { } managed)
        {
            int rc = managed.RenderMath(source, density, prose, transparent, width, zoom, out int w, out int h, out float natW, out float natH, out byte[] pixels, out string? error);
            return UnpackManagedBitmap(rc, w, h, natW, natH, pixels, error);
        }

        throw BackendUnavailableException();
    }

    private static InvalidOperationException BackendUnavailableException() =>
        new(Backend.Error ?? "Graphics rendering library is not installed.");

    private static void EnsureEnabled()
    {
        if (!HexModules.IsEnabled(HexModuleId.Graphics))
            throw new InvalidOperationException("Graphics module is off.");
    }

    private static GraphicPixels UnpackBitmap(
        NativeExports native, int rc,
        int w, int h, float natW, float natH,
        byte* pixPtr, int pixLen, byte* errPtr, int errLen)
    {
        try
        {
            if (rc == 0)
            {
                byte[] pixels = new byte[pixLen];
                if (pixLen > 0 && pixPtr != null)
                    new ReadOnlySpan<byte>(pixPtr, pixLen).CopyTo(pixels);
                return new GraphicPixels(new ImagePixels(w, h, pixels), new Vector2(natW, natH));
            }

            string message = errPtr != null && errLen > 0
                ? Encoding.UTF8.GetString(new ReadOnlySpan<byte>(errPtr, errLen))
                : "Graphic rendering failed.";
            throw rc == 1 ? new ArgumentException(message) : new InvalidOperationException(message);
        }
        finally
        {
            if (pixPtr != null) native.Free(pixPtr);
            if (errPtr != null) native.Free(errPtr);
        }
    }

    private static GraphicPixels UnpackManagedBitmap(int rc, int w, int h, float natW, float natH, byte[] pixels, string? error)
    {
        if (rc == 0)
            return new GraphicPixels(new ImagePixels(w, h, pixels), new Vector2(natW, natH));
        string message = string.IsNullOrEmpty(error) ? "Graphic rendering failed." : error;
        throw rc == 1 ? new ArgumentException(message) : new InvalidOperationException(message);
    }

    private static void EnsureBackend() =>
        Backend.Ensure(
            static () =>
            {
                var exports = TryLoadNative(out string? err);
                return (exports, err);
            },
            static () =>
            {
                var fallback = TryLoadManagedFallback(out string? err);
                return (fallback, err);
            },
            static () => HexNativeModule.ExistsOnDisk(LibraryName),
            static message =>
            {
                Horizon.Logging.Log.Error($"[Graphics] {message}");
                Console.Error.WriteLine($"Hex: {message}");
            });

    internal sealed class BackendSlot
    {
        private readonly Lock gate = new();
        private bool initialized;
        private NativeExports? native;
        private ManagedFallback? managed;
        private string? error;
        private string? loggedError;

        public bool IsInitialized => Volatile.Read(ref initialized);
        public NativeExports? Native => Volatile.Read(ref native);
        public ManagedFallback? Managed => Volatile.Read(ref managed);
        public string? Error => Volatile.Read(ref error);

        public void Ensure(
            Func<(NativeExports? Exports, string? Error)> loadNative,
            Func<(ManagedFallback? Fallback, string? Error)> loadManaged,
            Func<bool> nativeExistsOnDisk,
            Action<string> logError)
        {
            if (Volatile.Read(ref initialized))
                return;

            lock (gate)
            {
                if (initialized)
                    return;

                (NativeExports? loadedNative, string? nativeError) = loadNative();
                if (loadedNative is not null)
                {
                    Volatile.Write(ref native, loadedNative);
                    Volatile.Write(ref managed, null);
                    Volatile.Write(ref error, null);
                    loggedError = null;
                    Volatile.Write(ref initialized, true);
                    return;
                }

                // A development build carries the managed module. Try it whenever the native module is unavailable.
                (ManagedFallback? loadedManaged, string? managedError) = loadManaged();
                if (loadedManaged is not null)
                {
                    if (nativeError is not null && nativeExistsOnDisk())
                        LogOnce(nativeError, logError);
                    Volatile.Write(ref native, null);
                    Volatile.Write(ref managed, loadedManaged);
                    Volatile.Write(ref error, null);
                    Volatile.Write(ref initialized, true);
                    return;
                }

                string combined = CombineBackendErrors(nativeError, managedError);
                Volatile.Write(ref error, combined);
                LogOnce(combined, logError);
            }
        }

        private void LogOnce(string message, Action<string> logError)
        {
            if (string.Equals(loggedError, message, StringComparison.Ordinal))
                return;
            loggedError = message;
            logError(message);
        }
    }

    internal static string CombineBackendErrors(string? nativeError, string? managedError)
    {
        if (string.IsNullOrWhiteSpace(nativeError))
            return string.IsNullOrWhiteSpace(managedError) ? "Graphics rendering library is not installed." : managedError;
        if (string.IsNullOrWhiteSpace(managedError))
            return nativeError;
        return $"{nativeError} Fallback failed: {managedError}";
    }

    private static NativeExports? TryLoadNative(out string? error) =>
        TryLoadNativeModule(HexNativeModule.TryLoad(LibraryName), ExpectedAbiVersion, out error);

    internal static NativeExports? TryLoadNativeModule(HexNativeModule module, int expectedAbiVersion, out string? error) =>
        ValidateNativeExports(
            module.IsLoaded,
            module.ResolvedPath,
            module.LoadError,
            symbol => module.TryGetExport(symbol, out nint addr) ? addr : null,
            expectedAbiVersion,
            out error);

    internal static NativeExports? ValidateNativeExports(
        bool isLoaded,
        string? resolvedPath,
        string? loadError,
        Func<string, nint?> getExport,
        int expectedAbiVersion,
        out string? error)
    {
        if (!isLoaded)
        {
            error = !string.IsNullOrWhiteSpace(loadError)
                ? loadError
                : $"Failed to load native graphics library '{resolvedPath ?? LibraryName}'.";
            return null;
        }

        string location = resolvedPath ?? LibraryName;
        if (getExport("hex_nb_abi_version") is not { } verAddr)
        {
            error = $"Native graphics library '{location}' is missing required export 'hex_nb_abi_version'.";
            return null;
        }
        if (getExport("hex_nb_free") is not { } freeAddr)
        {
            error = $"Native graphics library '{location}' is missing required export 'hex_nb_free'.";
            return null;
        }
        if (getExport("hex_nb_render_svg") is not { } svgAddr)
        {
            error = $"Native graphics library '{location}' is missing required export 'hex_nb_render_svg'.";
            return null;
        }
        if (getExport("hex_nb_render_math") is not { } mathAddr)
        {
            error = $"Native graphics library '{location}' is missing required export 'hex_nb_render_math'.";
            return null;
        }
        if (getExport("hex_nb_render_markdown_math") is not { } mdMathAddr)
        {
            error = $"Native graphics library '{location}' is missing required export 'hex_nb_render_markdown_math'.";
            return null;
        }
        if (getExport("hex_nb_render_math_svg") is not { } mathSvgAddr)
        {
            error = $"Native graphics library '{location}' is missing required export 'hex_nb_render_math_svg'.";
            return null;
        }

        var abiVersion = (delegate* unmanaged[Cdecl]<int>)verAddr;
        int actualAbiVersion = abiVersion();
        if (actualAbiVersion != expectedAbiVersion)
        {
            error = $"Native graphics library '{location}' has ABI version {actualAbiVersion}, expected {expectedAbiVersion}.";
            return null;
        }

        error = null;
        return new NativeExports(freeAddr, svgAddr, mathAddr, mdMathAddr, mathSvgAddr);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The managed renderer is an external, untrimmed development module. NativeAOT rejects managed assembly loading.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "The managed renderer is an external, untrimmed development module. NativeAOT rejects managed assembly loading.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "NativeAOT rejects managed assembly loading, and the fallback reports the exception.")]
    private static ManagedFallback? TryLoadManagedFallback(out string? error)
    {
        string? dllPath = null;
        try
        {
            dllPath = FindManagedModulePath();
            if (dllPath is null)
            {
                error = null;
                return null;
            }

            var alc = new NotebookManagedLoadContext(dllPath);
            Assembly assembly = alc.LoadFromAssemblyPath(dllPath);
            Type type = assembly.GetType("Hex.Notebooks.Render.NotebookRenderNative", throwOnError: true)!;
            MethodInfo Export(string name) =>
                type.GetMethod(name, BindingFlags.Public | BindingFlags.Static)
                ?? throw new MissingMethodException(type.FullName, name);

            error = null;
            return new ManagedFallback(
                Export("RenderSvgManaged").CreateDelegate<RenderSvgDelegate>(),
                Export("RenderMathManaged").CreateDelegate<RenderMathDelegate>(),
                Export("RenderMarkdownMathManaged").CreateDelegate<RenderMarkdownMathDelegate>(),
                Export("RenderMathSvgManaged").CreateDelegate<RenderMathSvgDelegate>());
        }
        catch (Exception e)
        {
            error = $"Could not load the managed graphics renderer ({dllPath ?? LibraryName}): {e.Message}";
            Horizon.Logging.Log.Error($"[Graphics] {error}");
            Console.Error.WriteLine($"Hex: {error} {e}");
            return null;
        }
    }

    private static string? FindManagedModulePath()
    {
        string[] roots = [AppContext.BaseDirectory, HexHost.ProgramFolder];
        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
                continue;
            string nested = Path.Combine(root, "modules", LibraryName, LibraryName + ".dll");
            if (File.Exists(nested))
                return nested;
            string direct = Path.Combine(root, "modules", LibraryName + ".dll");
            if (File.Exists(direct))
                return direct;
        }
        return null;
    }

    internal sealed class NativeExports(nint freeAddr, nint svgAddr, nint mathAddr, nint mdMathAddr, nint mathSvgAddr)
    {
        public readonly delegate* unmanaged[Cdecl]<byte*, void> Free = (delegate* unmanaged[Cdecl]<byte*, void>)freeAddr;

        public readonly delegate* unmanaged[Cdecl]<byte*, int, float, int*, int*, float*, float*, byte**, int*, byte**, int*, int> RenderSvg =
            (delegate* unmanaged[Cdecl]<byte*, int, float, int*, int*, float*, float*, byte**, int*, byte**, int*, int>)svgAddr;

        public readonly delegate* unmanaged[Cdecl]<byte*, int, float, int, int, float, float, int*, int*, float*, float*, byte**, int*, byte**, int*, int> RenderMath =
            (delegate* unmanaged[Cdecl]<byte*, int, float, int, int, float, float, int*, int*, float*, float*, byte**, int*, byte**, int*, int>)mathAddr;

        public readonly delegate* unmanaged[Cdecl]<byte*, int, byte*, int, float, float, float, int*, int*, float*, float*, byte**, int*, byte**, int*, int> RenderMarkdownMath =
            (delegate* unmanaged[Cdecl]<byte*, int, byte*, int, float, float, float, int*, int*, float*, float*, byte**, int*, byte**, int*, int>)mdMathAddr;

        public readonly delegate* unmanaged[Cdecl]<byte*, int, int, byte**, int*, float*, float*, float*, int> RenderMathSvg =
            (delegate* unmanaged[Cdecl]<byte*, int, int, byte**, int*, float*, float*, float*, int>)mathSvgAddr;
    }

    internal delegate int RenderSvgDelegate(string source, float density, out int width, out int height, out float natW, out float natH, out byte[] pixels, out string? error);
    internal delegate int RenderMathDelegate(string source, float density, bool prose, bool transparent, float width, float zoom, out int outW, out int outH, out float natW, out float natH, out byte[] pixels, out string? error);
    internal delegate int RenderMarkdownMathDelegate(string source, string? fontsDir, float density, float width, float zoom, out int outW, out int outH, out float natW, out float natH, out byte[] pixels, out string? error);
    internal delegate bool RenderMathSvgDelegate(string tex, bool display, out string? svg, out float width, out float height, out float descent);

    internal sealed record ManagedFallback(
        RenderSvgDelegate RenderSvg,
        RenderMathDelegate RenderMath,
        RenderMarkdownMathDelegate RenderMarkdownMath,
        RenderMathSvgDelegate RenderMathSvg);

    private sealed class NotebookManagedLoadContext(string pluginPath) : AssemblyLoadContext("Hex.Notebooks.Render", isCollectible: false)
    {
        private readonly AssemblyDependencyResolver resolver = new(pluginPath);

        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "This load context resolves dependencies of the external managed development module.")]
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string? path = resolver.ResolveAssemblyToPath(assemblyName);
            return path is not null ? LoadFromAssemblyPath(path) : null;
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName)
        {
            string? path = resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path is not null ? LoadUnmanagedDllFromPath(path) : nint.Zero;
        }
    }
}
