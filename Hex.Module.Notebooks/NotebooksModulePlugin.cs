using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Hex.Core.Modules;
using Hex.Dawn;

namespace Hex.Module.Notebooks;

/// <summary>Registers the Notebooks &amp; Markdown module with <see cref="DawnModuleRegistry"/>.</summary>
public sealed class NotebooksModulePlugin : IHexModuleEntry
{
    public string Id => HexModuleId.Notebooks;

    void IHexModuleEntry.Register() => Register();

    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Intentional self-registration hook for optional IDE modules; gated on HexModules.IsEnabled.")]
    internal static void InitializeModule()
    {
        if (HexModules.IsEnabled(HexModuleId.Notebooks))
            Register();
    }

    public static void Register() =>
        DawnModuleRegistry.RegisterNotebooks(static host => new NotebookController(host));
}
