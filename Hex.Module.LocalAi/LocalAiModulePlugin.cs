using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Hex.Core;
using Hex.Dawn;

namespace Hex.Module.LocalAi;

/// <summary>Registers the Local AI &amp; llama.cpp runtime and UI module.</summary>
public static class LocalAiModulePlugin
{
    private sealed class LocalAiStaticOps : ILocalAiStaticOps
    {
        public static readonly LocalAiStaticOps Instance = new();
        public AiEditModel? ResolveEditModel(HexSettings settings, out string? problem) => AiEditModels.Resolve(settings, out problem);
        public AiEditModel? LinkedFallback(HexSettings settings) => AiEditModels.LinkedFallback(settings);
        public LocalAiRoleModels ResolveRoles(HexSettings settings) => LocalAiRoles.Resolve(settings, LocalModelLibrary.Shared);
        public bool? KnownLlamaCppModelChats(HexSettings settings) => LlamaCppModels.OfFile(settings.LlamaCppModel)?.Chats;
    }

    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should be used in libraries",
        Justification = "Intentional self-registration hook for optional IDE modules; composition root also calls Register() explicitly.")]
    internal static void InitializeModule() => Register();

    public static void Register()
    {
        HexLocalAiRuntime.Register(LocalAiCoreRuntime.Instance);
        DawnModuleRegistry.RegisterLocalAi(static host => new LocalAiController(host), LocalAiStaticOps.Instance);
    }
}
