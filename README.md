# Hex.Modules

Standalone module repository for Hex IDE optional capabilities and runtime modules. All projects target `net11.0`, preserve 100% NativeAOT compatibility (`IsAotCompatible=true`, zero reflection JSON serialization), and integrate with `Hex.Dawn` via host interfaces registered in `DawnModuleRegistry`.

## Projects

- **`Hex.Module.Horizon`** — Horizon Game Engine preview module: process launch & IPC bridge (`HorizonSessionHost`, `HorizonBridgeServer`), project detection, live Scene Hierarchy, Inspector, Tools drawer (Console / Profiler / Content), asset & C# hot reload controller (`HorizonPreviewController`), and `hex_game_*` MCP tools. Implements `IHorizonPreviewService`.
- **`Hex.Module.Graphics`** — Graphics rendering facade (`GraphicsModulePlugin`) backing `GraphicsRender` (`Svg`, `Math`, `MarkdownMath`, `MathSvg`) via `Hex.Notebooks.Render` (native `NativeLib=Shared` in Release, managed fallback in Debug). Implements `IGraphicsService`.
- **`Hex.Module.Designer`** — Visual HIDL layout designer (`HexDesigner`), canvas viewport/snapping/handles, property inspector, component palette, layer tree, inline text editor, `HexLayoutDebugger`, and `HexDesignerKind` (`.hor` layout file opener). Implements `IHexDesignerService` and `ILayoutDebuggerService`.
- **`Hex.Photos`** — Standalone image viewer face (`PhotoProgram`) invoked cleanly from Explorer/CLI with zero dependency on `Hex.Dawn`.
- **`Hex.Notebooks.Render`** — NativeAOT shared library (SkiaSharp, Svg.Skia, CSharpMath.SkiaSharp) isolating third-party CPU vector/math rendering dependencies.
- **`Hex.Link.Transport`** — Peer-to-peer Hex Link transport, DNS/discovery, and UPnP/NAT-PMP port mapping.
- **`Hex.Prediction.Runtime`** — Inline next-edit prediction, local agent loop, and LLM provider clients.

## Host Registration Contract

`Hex.Dawn` holds zero compile-time references to `Hex.Module.*`. Each extracted IDE module registers its factory/implementation in `DawnModuleRegistry` (`Hex.Dawn/Modules/`):

- `[ModuleInitializer]` registers automatically when the module assembly initializes.
- The composition root (`Hex/Program.cs` and test bootstrap `HexModulesTestBootstrap`) also invokes `<Module>Plugin.Register()` explicitly for NativeAOT trim safety.

## Building

From this repository (expects `HexRoot` defaulting to `..\` or explicit `-p:HexRoot=...` and `-p:HorizonRoot=...`):

```powershell
dotnet build Hex.Modules.sln -c Debug
```
