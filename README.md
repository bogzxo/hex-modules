# Hex.Modules

Standalone first-party module repository for [Hex](https://github.com/bogzxo/hex). All projects target `net11.0`, preserve 100% NativeAOT compatibility (`IsAotCompatible=true`, zero reflection JSON serialization), and integrate with `Hex.Dawn` via host interfaces registered in `DawnModuleRegistry` so modules can evolve rapidly without merge conflicts in core Hex.

## Projects

- **`Hex.Module.Horizon`** — Horizon Game Engine preview module: project detection, process launch & duplex IPC bridge (`HorizonSessionHost`, `HorizonBridgeServer`), `DockWorkspace`-powered Scene Hierarchy, live Inspector, Tools drawer (Console / Profiler / Content) with persistent layout & reactive `UISkin.Tokens`, asset & C# hot reload (`HorizonPreviewController`), and `hex_game_*` MCP tools. Implements `IHorizonPreviewService`.
- **`Hex.Module.Agentic`** — Multi-agent orchestration (`Agents` panel & `Noon` workspace), provider cards/systems with reactive skinning, chat persistence, review/plan UI, `hex_agent_*` / `hex_plan_*` / `hex_ask` MCP tools, and agentic self-tests. Implements `IAgenticModuleService`.
- **`Hex.Module.Link`** — Peer-to-peer Hex Link workspace sharing, fleet/chat sync, remote approvals, holds, worktrees, `hex_link_*` MCP tools, and Link self-tests. Implements `ILinkModuleService`.
- **`Hex.Link.Transport`** — Low-level Hex Link peer transport, encryption/identity, DNS/discovery, and UPnP/NAT-PMP port mapping.
- **`Hex.Module.LocalAi`** — Local AI model library, `llama.cpp` server lifecycle & setup UI, GGUF management, model pickers, and `LocalAgentProgram`. Implements `ILocalAiModuleService`.
- **`Hex.Prediction.Runtime`** — Inline next-edit prediction, local agent loop, and LLM provider clients.
- **`Hex.Module.Notebooks`** — Jupyter notebook editing, kernel execution, cell views, Markdown preview, CSV/table panels, HTML export, and notebook MCP tools. Implements `INotebookModuleService`.
- **`Hex.Notebooks.Render`** — NativeAOT shared library (`SkiaSharp`, `Svg.Skia`, `CSharpMath.SkiaSharp`) isolating CPU vector/math rendering dependencies.
- **`Hex.Module.Designer`** — Visual HIDL layout designer (`HexDesigner`), canvas viewport/snapping/handles, property inspector, component palette, layer tree, inline text editor, `HexLayoutDebugger`, and `HexDesignerKind`. Implements `IHexDesignerService` and `ILayoutDebuggerService`.
- **`Hex.Module.Graphics`** — Graphics rendering backend (`Svg`, `Math`, `MarkdownMath`, `MathSvg`) backed by `Hex.Notebooks.Render`. Implements `IGraphicsService`.
- **`Hex.Photos`** — Standalone image viewer face (`PhotoProgram`) with zero dependency on `Hex.Dawn`.

## Host Registration Contract

`Hex.Dawn` holds zero compile-time `ProjectReference`s to `Hex.Modules/*`. Each extracted IDE module registers its implementation in `DawnModuleRegistry` (`Hex.Dawn/Modules/`):

- `[ModuleInitializer]` registers automatically when the module assembly loads.
- Composition roots (`Hex/Program.cs` and `Hex.Tests/HexModulesTestBootstrap.cs`) also invoke `<Module>Plugin.Register()` explicitly for NativeAOT trim safety.

## Building

Cloned as the `Hex.Modules` submodule inside `hex/` (or pass `-p:HexRoot=...` and `-p:HorizonRoot=...`):

```powershell
dotnet build Hex.Modules.sln -c Debug
```
