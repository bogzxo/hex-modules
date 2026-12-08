using System.Text.Json.Nodes;

using Horizon.Engine.Bridge;
using Horizon.Graphics;

namespace Hex.Core;

/// <summary>Serialized <see cref="Horizon.Core.Components.IGameComponent"/> entry inside a <see cref="HorizonSceneNode"/>.</summary>
public sealed record HorizonSceneComponent(
    long Id,
    string Name,
    string Type,
    bool Enabled,
    string Kind);

/// <summary>Serialized <see cref="Horizon.Core.Entity"/> node inside a live <see cref="HorizonSceneTreeSnapshot"/>.</summary>
public sealed record HorizonSceneNode(
    long Id,
    string Name,
    string Type,
    bool Enabled,
    string Kind,
    IReadOnlyList<HorizonSceneComponent> Components,
    IReadOnlyList<HorizonSceneNode> Children);

/// <summary>Snapshot of the running Horizon scene tree returned by <c>get_scene_tree</c>.</summary>
public sealed record HorizonSceneTreeSnapshot(
    string SceneName,
    HorizonSceneNode? Root);

/// <summary>One inspectable property/field returned by <c>inspect_object</c>.</summary>
public sealed record HorizonInspectedMember(
    string Name,
    string DeclaredBy,
    string TypeName,
    string Kind,
    JsonNode? Value,
    bool Writable,
    float Min,
    float Max,
    bool HasRange,
    int ChildCount,
    IReadOnlyList<string> EnumNames,
    long? TargetId);

/// <summary>Full inspection payload for an entity, component, nested struct/class, collection, or GPU resource.</summary>
public sealed record HorizonInspectedObject(
    bool Found,
    long Id,
    string Name,
    string ObjectType,
    string Namespace,
    IReadOnlyList<string> Path,
    IReadOnlyList<HorizonInspectedMember> Members,
    string? Error);

/// <summary>Outcome of a <c>set_member</c> live mutation.</summary>
public sealed record HorizonSetMemberResult(
    long Id,
    string Member,
    bool Ok,
    string? Error,
    JsonNode? Value);

/// <summary>Outcome of <c>set_entity_enabled</c>, <c>create_entity</c>, or <c>destroy_entity</c>.</summary>
public sealed record HorizonEntityMutationResult(
    long Id,
    bool Ok,
    bool Enabled,
    long? ParentId,
    string? Name,
    string? Error);

/// <summary>One GPU timestamp pass scope reported inside <see cref="HorizonMetricsSnapshot"/>.</summary>
public readonly record struct HorizonGpuScopeMetric(
    string Name,
    double Ms,
    int Depth);

/// <summary>Engine profiler &amp; memory telemetry returned by <c>get_metrics</c>.</summary>
public sealed record HorizonMetricsSnapshot(
    double RenderFps,
    double RenderCpuMs,
    double SimRate,
    double SimTargetRate,
    double SimCpuMs,
    double LogicCpuMs,
    double PhysicsCpuMs,
    double GpuFrameMs,
    bool Paused,
    float TimeScale,
    int DrawCalls,
    int Instances,
    int Dispatches,
    long MemoryInUseBytes,
    int MemoryBlocks,
    long GcHeapBytes,
    int Textures,
    int RenderTargets,
    int Shaders,
    int Buffers,
    int Pipelines,
    IReadOnlyList<HorizonGpuScopeMetric> GpuScopes);

public sealed record HorizonContentTexture(
    long Id,
    string Name,
    int Width,
    int Height,
    string Format,
    bool Valid,
    string? SourcePath);

public sealed record HorizonContentRenderTarget(
    long Id,
    string Name,
    int Width,
    int Height,
    string Format,
    int Attachments,
    bool Valid);

public sealed record HorizonContentShader(
    long Id,
    string Name,
    long Generation,
    bool IsCompute,
    bool Valid,
    IReadOnlyList<string> Dependencies);

public sealed record HorizonContentBuffer(
    long Id,
    string Name,
    long SizeBytes,
    long CapacityBytes,
    string Usage,
    bool Valid);

/// <summary>GPU resource inventory returned by <c>get_content</c>.</summary>
public sealed record HorizonContentSnapshot(
    IReadOnlyList<HorizonContentTexture> Textures,
    IReadOnlyList<HorizonContentRenderTarget> RenderTargets,
    IReadOnlyList<HorizonContentShader> Shaders,
    IReadOnlyList<HorizonContentBuffer> Buffers);

/// <summary>Single structured shader compile diagnostic from <c>reload_result</c>.</summary>
public sealed record HorizonShaderDiagnostic(
    string File,
    int Line,
    int Column,
    string Message);

/// <summary>Result of a live asset/shader/layout hot-reload request (<c>reload_asset</c>).</summary>
public sealed record HorizonReloadResult(
    string Path,
    string Kind,
    bool Ok,
    int ReloadedCount,
    IReadOnlyList<HorizonShaderDiagnostic> Diagnostics,
    string? Error);

/// <summary>Result of restoring captured game state after a rude-edit restart (<c>state_restored</c>).</summary>
public readonly record struct HorizonStateRestoredResult(
    bool Ok,
    int RestoredCount,
    string? Error);

/// <summary>Notification emitted by <c>HorizonHotReload</c> once runtime metadata updates settle.</summary>
public sealed record HorizonHotReloadAppliedEvent(
    IReadOnlyList<string> UpdatedTypes,
    double ElapsedMs);

/// <summary>Zero-copy Vulkan external memory handle received via <c>frame_ready</c>.</summary>
public readonly record struct HorizonExternalFrameReadyData(
    ExternalTextureHandle Handle,
    double FrameTimeMs,
    double Fps,
    long Sequence);

/// <summary>Result of a viewport entity pick (<c>entity_picked</c>).</summary>
public sealed record HorizonPickEntityResult(
    bool Found,
    long Id,
    string Name,
    string EntityType,
    double WorldX,
    double WorldY,
    double WorldZ);

/// <summary>Projected screen/world state of the selected entity transform gizmo (<c>gizmo_state</c>).</summary>
public sealed record HorizonGizmoStateResult(
    bool Found,
    long Id,
    bool Is3D,
    double ScreenX,
    double ScreenY,
    double WorldX,
    double WorldY,
    double WorldZ,
    double Rotation,
    double ScaleX,
    double ScaleY,
    double ScaleZ,
    double UnitsPerPixelX = 1.0,
    double UnitsPerPixelY = 1.0,
    double Pitch = 0.0,
    double Roll = 0.0,
    double AxisXX = 1.0,
    double AxisXY = 0.0,
    double AxisYX = 0.0,
    double AxisYY = -1.0,
    double AxisZX = -0.70710678,
    double AxisZY = 0.70710678,
    long TransformId = 0,
    double ParentRotX = 0.0,
    double ParentRotY = 0.0,
    double ParentRotZ = 0.0,
    double ParentRotW = 1.0);

/// <summary>Result of applying a gizmo transform mutation (<c>gizmo_applied</c>).</summary>
public sealed record HorizonGizmoAppliedResult(
    bool Ok,
    string? Error);

/// <summary>Registered NativeAOT-safe component type returned by <c>list_component_types</c>.</summary>
public sealed record HorizonComponentTypeItem(
    string FullName,
    string ShortName,
    string Category);

/// <summary>Result of saving an entity subtree to a <c>.prefab.hor</c> asset.</summary>
public sealed record HorizonPrefabSavedResult(
    bool Ok,
    string Path,
    string? Error);

/// <summary>Result of loading a <c>.scene.hor</c> file onto the active scene.</summary>
public sealed record HorizonSceneLoadedResult(
    bool Ok,
    string Path,
    string SceneName,
    int EntityCount,
    string? Error);

/// <summary>Result of controlling the detached 2D Scene View editor camera (<c>set_editor_camera</c>).</summary>
public sealed record HorizonEditorCameraResult(
    bool Ok,
    bool Enabled,
    double X,
    double Y,
    double Zoom,
    string? Error);

/// <summary>Result of saving a live scene to <c>.scene.hor</c> (<c>scene_saved</c>).</summary>
public sealed record HorizonSceneSavedResult(
    bool Ok,
    string Path,
    int EntityCount,
    string? Error);

/// <summary>Notification emitted by Skyline when the selected entity, component, or asset changes (<c>selection_changed</c>).</summary>
public sealed record HorizonSelectionChangedEvent(
    long Id,
    string Name,
    string ObjectType,
    string Kind);

/// <summary>Live Skyline visual debug overlay state (<c>debug_state</c>).</summary>
public readonly record struct HorizonDebugState(
    bool LayoutOutlines,
    bool PhysicsOutlines,
    int PerformanceOverlayDetail);

/// <summary>Outcome of a <c>set_debug_overlay</c> request (<c>debug_overlay_set</c>).</summary>
public sealed record HorizonDebugOverlayResult(
    bool Ok,
    bool LayoutOutlines,
    bool PhysicsOutlines,
    int PerformanceOverlayDetail,
    string? Message,
    string? Error);

/// <summary>
/// NativeAOT-safe <see cref="JsonObject"/> parsers for Horizon Phase 3 &amp; 4 IPC replies.
/// Zero reflection <c>JsonSerializer</c>.
/// </summary>
internal static class HorizonBridgeJsonParsers
{
    public static HorizonSceneTreeSnapshot ParseSceneTree(JsonObject obj)
    {
        string sceneName = HorizonBridgeProtocol.TryGetString(obj, "sceneName") ?? string.Empty;
        HorizonSceneNode? root = obj["root"] is JsonObject rootObj ? ParseSceneNode(rootObj) : null;
        return new HorizonSceneTreeSnapshot(sceneName, root);
    }

    private static HorizonSceneNode ParseSceneNode(JsonObject obj)
    {
        long id = HorizonBridgeProtocol.TryGetInt64(obj, "id") ?? 0;
        string name = HorizonBridgeProtocol.TryGetString(obj, "name") ?? string.Empty;
        string type = HorizonBridgeProtocol.TryGetString(obj, "type") ?? string.Empty;
        bool enabled = HorizonBridgeProtocol.TryGetBool(obj, "enabled", true);
        string kind = HorizonBridgeProtocol.TryGetString(obj, "kind") ?? "entity";

        var components = new List<HorizonSceneComponent>();
        if (obj["components"] is JsonArray compArr)
        {
            for (int i = 0; i < compArr.Count; i++)
            {
                if (compArr[i] is not JsonObject cObj)
                    continue;
                components.Add(new HorizonSceneComponent(
                    HorizonBridgeProtocol.TryGetInt64(cObj, "id") ?? 0,
                    HorizonBridgeProtocol.TryGetString(cObj, "name") ?? string.Empty,
                    HorizonBridgeProtocol.TryGetString(cObj, "type") ?? string.Empty,
                    HorizonBridgeProtocol.TryGetBool(cObj, "enabled", true),
                    HorizonBridgeProtocol.TryGetString(cObj, "kind") ?? "component"));
            }
        }

        var children = new List<HorizonSceneNode>();
        if (obj["children"] is JsonArray childArr)
        {
            for (int i = 0; i < childArr.Count; i++)
            {
                if (childArr[i] is JsonObject childObj)
                    children.Add(ParseSceneNode(childObj));
            }
        }

        return new HorizonSceneNode(id, name, type, enabled, kind, components, children);
    }

    public static HorizonInspectedObject ParseInspectedObject(JsonObject obj)
    {
        bool found = HorizonBridgeProtocol.TryGetBool(obj, "found", false);
        long id = HorizonBridgeProtocol.TryGetInt64(obj, "id") ?? 0;
        string name = HorizonBridgeProtocol.TryGetString(obj, "name") ?? string.Empty;
        string objectType = HorizonBridgeProtocol.TryGetString(obj, "objectType") ?? string.Empty;
        string ns = HorizonBridgeProtocol.TryGetString(obj, "namespace") ?? string.Empty;
        string? error = HorizonBridgeProtocol.TryGetString(obj, "error");
        string[] path = HorizonBridgeProtocol.ReadStringArray(obj, "path");

        var members = new List<HorizonInspectedMember>();
        if (obj["members"] is JsonArray membersArr)
        {
            for (int i = 0; i < membersArr.Count; i++)
            {
                if (membersArr[i] is not JsonObject mObj)
                    continue;

                mObj.TryGetPropertyValue("value", out JsonNode? valNode);
                string[] enumNames = HorizonBridgeProtocol.ReadStringArray(mObj, "enumNames");
                long? targetId = HorizonBridgeProtocol.TryGetInt64(mObj, "targetId");

                members.Add(new HorizonInspectedMember(
                    HorizonBridgeProtocol.TryGetString(mObj, "name") ?? string.Empty,
                    HorizonBridgeProtocol.TryGetString(mObj, "declaredBy") ?? string.Empty,
                    HorizonBridgeProtocol.TryGetString(mObj, "typeName") ?? string.Empty,
                    HorizonBridgeProtocol.TryGetString(mObj, "kind") ?? "readonly",
                    valNode?.DeepClone(),
                    HorizonBridgeProtocol.TryGetBool(mObj, "writable", false),
                    HorizonBridgeProtocol.TryGetSingle(mObj, "min") ?? 0.0f,
                    HorizonBridgeProtocol.TryGetSingle(mObj, "max") ?? 0.0f,
                    HorizonBridgeProtocol.TryGetBool(mObj, "hasRange", false),
                    HorizonBridgeProtocol.TryGetInt32(mObj, "childCount") ?? 0,
                    enumNames,
                    targetId));
            }
        }

        return new HorizonInspectedObject(found, id, name, objectType, ns, path, members, error);
    }

    public static HorizonSetMemberResult ParseSetMemberResult(JsonObject obj)
    {
        obj.TryGetPropertyValue("value", out JsonNode? valNode);
        return new HorizonSetMemberResult(
            HorizonBridgeProtocol.TryGetInt64(obj, "id") ?? 0,
            HorizonBridgeProtocol.TryGetString(obj, "member") ?? string.Empty,
            HorizonBridgeProtocol.TryGetBool(obj, "ok", false),
            HorizonBridgeProtocol.TryGetString(obj, "error"),
            valNode?.DeepClone());
    }

    public static HorizonEntityMutationResult ParseEntityMutationResult(JsonObject obj) => new(
        HorizonBridgeProtocol.TryGetInt64(obj, "id") ?? 0,
        HorizonBridgeProtocol.TryGetBool(obj, "ok", false),
        HorizonBridgeProtocol.TryGetBool(obj, "enabled", true),
        HorizonBridgeProtocol.TryGetInt64(obj, "parentId"),
        HorizonBridgeProtocol.TryGetString(obj, "name"),
        HorizonBridgeProtocol.TryGetString(obj, "error"));

    public static HorizonMetricsSnapshot ParseMetrics(JsonObject obj)
    {
        var scopes = new List<HorizonGpuScopeMetric>();
        if (obj["gpuScopes"] is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject sObj)
                    continue;
                scopes.Add(new HorizonGpuScopeMetric(
                    HorizonBridgeProtocol.TryGetString(sObj, "name") ?? string.Empty,
                    HorizonBridgeProtocol.TryGetDouble(sObj, "ms") ?? 0.0,
                    HorizonBridgeProtocol.TryGetInt32(sObj, "depth") ?? 0));
            }
        }

        return new HorizonMetricsSnapshot(
            HorizonBridgeProtocol.TryGetDouble(obj, "renderFps") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "renderCpuMs") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "simRate") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "simTargetRate") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "simCpuMs") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "logicCpuMs") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "physicsCpuMs") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "gpuFrameMs") ?? 0.0,
            HorizonBridgeProtocol.TryGetBool(obj, "paused", false),
            HorizonBridgeProtocol.TryGetSingle(obj, "timeScale") ?? 1.0f,
            HorizonBridgeProtocol.TryGetInt32(obj, "drawCalls") ?? 0,
            HorizonBridgeProtocol.TryGetInt32(obj, "instances") ?? 0,
            HorizonBridgeProtocol.TryGetInt32(obj, "dispatches") ?? 0,
            HorizonBridgeProtocol.TryGetInt64(obj, "memoryInUseBytes") ?? 0,
            HorizonBridgeProtocol.TryGetInt32(obj, "memoryBlocks") ?? 0,
            HorizonBridgeProtocol.TryGetInt64(obj, "gcHeapBytes") ?? 0,
            HorizonBridgeProtocol.TryGetInt32(obj, "textures") ?? 0,
            HorizonBridgeProtocol.TryGetInt32(obj, "renderTargets") ?? 0,
            HorizonBridgeProtocol.TryGetInt32(obj, "shaders") ?? 0,
            HorizonBridgeProtocol.TryGetInt32(obj, "buffers") ?? 0,
            HorizonBridgeProtocol.TryGetInt32(obj, "pipelines") ?? 0,
            scopes);
    }

    public static HorizonContentSnapshot ParseContent(JsonObject obj)
    {
        var textures = new List<HorizonContentTexture>();
        if (obj["textures"] is JsonArray tArr)
        {
            for (int i = 0; i < tArr.Count; i++)
            {
                if (tArr[i] is not JsonObject item)
                    continue;
                textures.Add(new HorizonContentTexture(
                    HorizonBridgeProtocol.TryGetInt64(item, "id") ?? 0,
                    HorizonBridgeProtocol.TryGetString(item, "name") ?? string.Empty,
                    HorizonBridgeProtocol.TryGetInt32(item, "width") ?? 0,
                    HorizonBridgeProtocol.TryGetInt32(item, "height") ?? 0,
                    HorizonBridgeProtocol.TryGetString(item, "format") ?? string.Empty,
                    HorizonBridgeProtocol.TryGetBool(item, "valid", false),
                    HorizonBridgeProtocol.TryGetString(item, "sourcePath")));
            }
        }

        var targets = new List<HorizonContentRenderTarget>();
        if (obj["renderTargets"] is JsonArray rtArr)
        {
            for (int i = 0; i < rtArr.Count; i++)
            {
                if (rtArr[i] is not JsonObject item)
                    continue;
                targets.Add(new HorizonContentRenderTarget(
                    HorizonBridgeProtocol.TryGetInt64(item, "id") ?? 0,
                    HorizonBridgeProtocol.TryGetString(item, "name") ?? string.Empty,
                    HorizonBridgeProtocol.TryGetInt32(item, "width") ?? 0,
                    HorizonBridgeProtocol.TryGetInt32(item, "height") ?? 0,
                    HorizonBridgeProtocol.TryGetString(item, "format") ?? string.Empty,
                    HorizonBridgeProtocol.TryGetInt32(item, "attachments") ?? 0,
                    HorizonBridgeProtocol.TryGetBool(item, "valid", false)));
            }
        }

        var shaders = new List<HorizonContentShader>();
        if (obj["shaders"] is JsonArray sArr)
        {
            for (int i = 0; i < sArr.Count; i++)
            {
                if (sArr[i] is not JsonObject item)
                    continue;
                shaders.Add(new HorizonContentShader(
                    HorizonBridgeProtocol.TryGetInt64(item, "id") ?? 0,
                    HorizonBridgeProtocol.TryGetString(item, "name") ?? string.Empty,
                    HorizonBridgeProtocol.TryGetInt64(item, "generation") ?? 0,
                    HorizonBridgeProtocol.TryGetBool(item, "isCompute", false),
                    HorizonBridgeProtocol.TryGetBool(item, "valid", false),
                    HorizonBridgeProtocol.ReadStringArray(item, "dependencies")));
            }
        }

        var buffers = new List<HorizonContentBuffer>();
        if (obj["buffers"] is JsonArray bArr)
        {
            for (int i = 0; i < bArr.Count; i++)
            {
                if (bArr[i] is not JsonObject item)
                    continue;
                buffers.Add(new HorizonContentBuffer(
                    HorizonBridgeProtocol.TryGetInt64(item, "id") ?? 0,
                    HorizonBridgeProtocol.TryGetString(item, "name") ?? string.Empty,
                    HorizonBridgeProtocol.TryGetInt64(item, "sizeBytes") ?? 0,
                    HorizonBridgeProtocol.TryGetInt64(item, "capacityBytes") ?? 0,
                    HorizonBridgeProtocol.TryGetString(item, "usage") ?? string.Empty,
                    HorizonBridgeProtocol.TryGetBool(item, "valid", false)));
            }
        }

        return new HorizonContentSnapshot(textures, targets, shaders, buffers);
    }

    public static HorizonReloadResult ParseReloadResult(JsonObject obj)
    {
        var diagnostics = new List<HorizonShaderDiagnostic>();
        if (obj["diagnostics"] is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject item)
                    continue;
                diagnostics.Add(new HorizonShaderDiagnostic(
                    HorizonBridgeProtocol.TryGetString(item, "file") ?? string.Empty,
                    HorizonBridgeProtocol.TryGetInt32(item, "line") ?? 1,
                    HorizonBridgeProtocol.TryGetInt32(item, "column") ?? 1,
                    HorizonBridgeProtocol.TryGetString(item, "message") ?? string.Empty));
            }
        }

        return new HorizonReloadResult(
            HorizonBridgeProtocol.TryGetString(obj, "path") ?? string.Empty,
            HorizonBridgeProtocol.TryGetString(obj, "kind") ?? string.Empty,
            HorizonBridgeProtocol.TryGetBool(obj, "ok", false),
            HorizonBridgeProtocol.TryGetInt32(obj, "reloadedCount") ?? 0,
            diagnostics,
            HorizonBridgeProtocol.TryGetString(obj, "error"));
    }

    public static HorizonSelectionChangedEvent ParseSelectionChanged(JsonObject obj) => new(
        HorizonBridgeProtocol.TryGetInt64(obj, "id") ?? 0,
        HorizonBridgeProtocol.TryGetString(obj, "name") ?? string.Empty,
        HorizonBridgeProtocol.TryGetString(obj, "objectType") ?? string.Empty,
        HorizonBridgeProtocol.TryGetString(obj, "kind") ?? "entity");

    public static HorizonDebugState ParseDebugState(JsonObject obj) => new(
        HorizonBridgeProtocol.TryGetBool(obj, "layoutOutlines", false),
        HorizonBridgeProtocol.TryGetBool(obj, "physicsOutlines", false),
        HorizonBridgeProtocol.TryGetInt32(obj, "performanceOverlayDetail") ?? 0);

    public static HorizonDebugOverlayResult ParseDebugOverlayResult(JsonObject obj) => new(
        HorizonBridgeProtocol.TryGetBool(obj, "ok", false),
        HorizonBridgeProtocol.TryGetBool(obj, "layoutOutlines", false),
        HorizonBridgeProtocol.TryGetBool(obj, "physicsOutlines", false),
        HorizonBridgeProtocol.TryGetInt32(obj, "performanceOverlayDetail") ?? 0,
        HorizonBridgeProtocol.TryGetString(obj, "message"),
        HorizonBridgeProtocol.TryGetString(obj, "error"));

    public static HorizonGizmoStateResult ParseGizmoStateResult(JsonObject obj, long fallbackEntityId = 0)
    {
        double uppX = HorizonBridgeProtocol.TryGetDouble(obj, "unitsPerPixelX") ?? 1.0;
        double uppY = HorizonBridgeProtocol.TryGetDouble(obj, "unitsPerPixelY") ?? 1.0;
        return new HorizonGizmoStateResult(
            HorizonBridgeProtocol.TryGetBool(obj, "found", false),
            HorizonBridgeProtocol.TryGetInt64(obj, "id") ?? fallbackEntityId,
            HorizonBridgeProtocol.TryGetBool(obj, "is3D", false),
            HorizonBridgeProtocol.TryGetDouble(obj, "screenX") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "screenY") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "worldX") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "worldY") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "worldZ") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "rotation") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "scaleX") ?? 1.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "scaleY") ?? 1.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "scaleZ") ?? 1.0,
            double.IsFinite(uppX) && Math.Abs(uppX) > 1e-9 ? uppX : 1.0,
            double.IsFinite(uppY) && Math.Abs(uppY) > 1e-9 ? uppY : 1.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "pitch") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "roll") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "axisXX") ?? 1.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "axisXY") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "axisYX") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "axisYY") ?? -1.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "axisZX") ?? -0.70710678,
            HorizonBridgeProtocol.TryGetDouble(obj, "axisZY") ?? 0.70710678,
            HorizonBridgeProtocol.TryGetInt64(obj, "transformId") ?? 0,
            HorizonBridgeProtocol.TryGetDouble(obj, "parentRotX") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "parentRotY") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "parentRotZ") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(obj, "parentRotW") ?? 1.0);
    }
}
