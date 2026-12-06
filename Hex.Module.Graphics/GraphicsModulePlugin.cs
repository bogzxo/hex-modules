using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Hex.Dawn;

namespace Hex.Module.Graphics;

/// <summary>Registers the Graphics SVG &amp; LaTeX rendering backend with <see cref="DawnModuleRegistry"/>.</summary>
public static class GraphicsModulePlugin
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Intentional self-registration hook for optional IDE modules; composition root also calls Register() explicitly.")]
    internal static void InitializeModule() => Register();

    public static void Register() =>
        DawnModuleRegistry.RegisterGraphics(new GraphicsRenderBackend());
}
