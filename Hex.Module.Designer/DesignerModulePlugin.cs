using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Hex.Core.Modules;
using Hex.Dawn;

namespace Hex.Module.Designer;

/// <summary>Registers the visual HIDL Layout Designer, Layout Debugger, and file kind with <see cref="DawnModuleRegistry"/>.</summary>
public sealed class DesignerModulePlugin : IHexModuleEntry
{
    public string Id => HexModuleId.Designer;

    void IHexModuleEntry.Register() => Register();

    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Intentional self-registration hook for optional IDE modules; gated on HexModules.IsEnabled.")]
    internal static void InitializeModule()
    {
        if (HexModules.IsEnabled(HexModuleId.Designer))
            Register();
    }

    public static void Register() =>
        DawnModuleRegistry.RegisterDesigner(
            ctx => new HexDesigner(ctx),
            stage => new HexLayoutDebugger(stage),
            openLayout => new HexDesignerKind(openLayout));
}
