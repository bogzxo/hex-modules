using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Hex.Core.Modules;
using Hex.Dawn;

namespace Hex.Module.Horizon;

/// <summary>Registers the Horizon Game Engine module with <see cref="DawnModuleRegistry"/>.</summary>
public sealed class HorizonModulePlugin : IHexModuleEntry
{
    public string Id => HexModuleId.Horizon;

    void IHexModuleEntry.Register() => Register();

    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Intentional self-registration hook for optional IDE modules; gated on HexModules.IsEnabled.")]
    internal static void InitializeModule()
    {
        if (HexModules.IsEnabled(HexModuleId.Horizon))
            Register();
    }

    public static void Register() =>
        DawnModuleRegistry.RegisterHorizon(ctx => new HorizonPreviewController(
            ctx.Context,
            ctx.CenterContainer,
            ctx.InsertIndex,
            ctx.Debugger,
            ctx.WorkspaceProjects,
            ctx.RequestExclusive,
            ctx.ApplyView,
            ctx.OnShowGizmosChanged,
            ctx.McpBox,
            ctx.CaptureWindowPixels,
            ctx.ExternalDockHost));
}
