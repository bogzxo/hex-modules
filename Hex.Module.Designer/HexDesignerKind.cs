using Hex.Core.Modules;

namespace Hex.Dawn;

/// <summary>
/// The designer as the built-in extension it is (Assets/hex/extensions/designer), the .hor files that say #define layout
/// opened on a canvas rather than as their code. Switched off in the extensions or via the Designer module gate and a
/// layout is the HIDL it is, the code only, the way any other file of HIDL opens.
/// </summary>
internal sealed class HexDesignerKind(Func<string, string, bool> openLayout) : IHexFileKind
{
    public const string ID = HexDesignerDefaults.KIND_ID;

    public string Id => ID;

    public bool Opens(string path, string source) =>
        HexModules.IsEnabled(HexModuleId.Designer)
        && Path.GetExtension(path).Equals(".hor", StringComparison.OrdinalIgnoreCase)
        && Horizon.HIDL.Preprocessing.HIDLPreprocessor.IsLayout(source);

    public bool Open(string path, string source) => openLayout(path, source);
}
