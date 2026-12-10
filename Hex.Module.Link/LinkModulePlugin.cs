using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Hex.Core.Modules;
using Hex.Dawn;

namespace Hex.Module.Link;

/// <summary>Registers the Link collaboration module with <see cref="DawnModuleRegistry"/>.</summary>
public sealed class LinkModulePlugin : IHexModuleEntry
{
    public string Id => HexModuleId.Link;

    void IHexModuleEntry.Register() => Register();

    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Intentional self-registration hook for optional IDE modules; gated on HexModules.IsEnabled.")]
    internal static void InitializeModule()
    {
        if (HexModules.IsEnabled(HexModuleId.Link))
            Register();
    }

    public static void Register()
    {
        DawnModuleRegistry.RegisterLink(static host => new LinkController(host));
    }
}
