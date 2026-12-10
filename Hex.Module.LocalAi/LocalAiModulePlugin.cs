using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Hex.Core;
using Hex.Core.Modules;
using Hex.Dawn;

namespace Hex.Module.LocalAi;

/// <summary>Registers the Local AI &amp; llama.cpp runtime and UI module.</summary>
public sealed class LocalAiModulePlugin : IHexModuleEntry
{
    public string Id => HexModuleId.LocalAi;

    void IHexModuleEntry.Register() => Register();

    private sealed class LocalAiStaticOps : ILocalAiStaticOps
    {
        public static readonly LocalAiStaticOps Instance = new();
        public AiEditModel? ResolveEditModel(HexSettings settings, out string? problem) => AiEditModels.Resolve(settings, out problem);
        public AiEditModel? LinkedFallback(HexSettings settings) => AiEditModels.LinkedFallback(settings);
        public LocalAiRoleModels ResolveRoles(HexSettings settings) => LocalAiRoles.Resolve(settings, LocalModelLibrary.Shared);
        public bool? KnownLlamaCppModelChats(HexSettings settings) => LlamaCppModels.OfFile(settings.LlamaCppModel)?.Chats;
    }

    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Intentional self-registration hook for optional IDE modules; gated on HexModules.IsEnabled.")]
    internal static void InitializeModule()
    {
        if (HexModules.IsEnabled(HexModuleId.LocalAi))
            Register();
    }

    public static void Register()
    {
        HexLocalAiRuntime.Register(LocalAiCoreRuntime.Instance);
        DawnModuleRegistry.RegisterLocalAi(static host => new LocalAiController(host), LocalAiStaticOps.Instance, LocalAgentProgram.Run);
    }
}
