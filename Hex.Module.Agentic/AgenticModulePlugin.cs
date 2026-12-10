using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Hex.Core;
using Hex.Core.Modules;
using Hex.Dawn;

namespace Hex.Module.Agentic;

/// <summary>Registers the Agentic (Agents + Noon + Agent MCP) module with <see cref="DawnModuleRegistry"/>.</summary>
public sealed class AgenticModulePlugin : IHexModuleEntry
{
    public string Id => HexModuleId.Agentic;

    void IHexModuleEntry.Register() => Register();

    private sealed class AgenticStaticOps : IAgenticStaticOps
    {
        public static readonly AgenticStaticOps Instance = new();
        public HexAgentLimit ParseLimit(Horizon.HIDL.Runtime.ObjectValue obj) => HexAgentChatApi.ParseLimit(obj);
        public System.Numerics.Vector4? ToolColour(string tool, Horizon.UI.Skinning.UIPalette palette) => HexAgentRows.ToolColour(tool, palette);
    }

    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should be used in libraries",
        Justification = "Intentional self-registration hook for optional IDE modules; gated on HexModules.IsEnabled.")]
    internal static void InitializeModule()
    {
        if (HexModules.IsEnabled(HexModuleId.Agentic))
            Register();
    }

    public static void Register()
    {
        HexAgentChat.OnCleared = static id => HexAgentReviews.Shared.Forget(id);
        HexAgentChat.OnToolTold = static (id, tool) => HexAgentReviews.Shared.Told(id, tool);
        HexAgentChat.OnToolObserved = static (id, entry) => HexAgentReviews.Shared.Observe(id, entry);
        HexAgentChat.OnCompactionNote = HexAgentLimits.CompactionNote;
        HexAgentChat.OnRetryNote = HexAgentLimits.RetryNote;
        HexAgentChat.OnLimitNote = HexAgentLimits.LimitNote;
        DawnModuleRegistry.RegisterAgentic(static host => new AgenticController(host), AgenticStaticOps.Instance);
    }
}
