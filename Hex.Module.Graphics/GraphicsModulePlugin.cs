using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Hex.Core.Modules;
using Hex.Dawn;

namespace Hex.Module.Graphics;

/// <summary>Registers the Graphics SVG &amp; LaTeX rendering backend with <see cref="DawnModuleRegistry"/>.</summary>
public sealed class GraphicsModulePlugin : IHexModuleEntry
{
    public string Id => HexModuleId.Graphics;

    void IHexModuleEntry.Register() => Register();

    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Intentional self-registration hook for optional IDE modules; gated on HexModules.IsEnabled.")]
    internal static void InitializeModule()
    {
        if (HexModules.IsEnabled(HexModuleId.Graphics))
            Register();
    }

    public static void Register() =>
        DawnModuleRegistry.RegisterGraphics(new GraphicsRenderBackend());
}
