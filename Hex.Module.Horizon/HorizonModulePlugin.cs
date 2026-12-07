using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Hex.Dawn;

namespace Hex.Module.Horizon;

/// <summary>Registers the Horizon Game Engine module with <see cref="DawnModuleRegistry"/>.</summary>
public static class HorizonModulePlugin
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Intentional self-registration hook for optional IDE modules; composition root also calls Register() explicitly.")]
    internal static void InitializeModule() => Register();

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
