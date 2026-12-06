using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Hex.Dawn;

namespace Hex.Module.Link;

/// <summary>Registers the Link collaboration module with <see cref="DawnModuleRegistry"/>.</summary>
public static class LinkModulePlugin
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should be used in libraries",
        Justification = "Intentional self-registration hook for optional IDE modules; composition root also calls Register() explicitly.")]
    internal static void InitializeModule() => Register();

    public static void Register()
    {
        DawnModuleRegistry.RegisterLink(static host => new LinkController(host));
    }
}
