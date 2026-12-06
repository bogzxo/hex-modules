using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Hex.Dawn;

namespace Hex.Module.Designer;

/// <summary>Registers the visual HIDL Layout Designer, Layout Debugger, and file kind with <see cref="DawnModuleRegistry"/>.</summary>
public static class DesignerModulePlugin
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Intentional self-registration hook for optional IDE modules; composition root also calls Register() explicitly.")]
    internal static void InitializeModule() => Register();

    public static void Register() =>
        DawnModuleRegistry.RegisterDesigner(
            ctx => new HexDesigner(ctx),
            stage => new HexLayoutDebugger(stage),
            openLayout => new HexDesignerKind(openLayout));
}
