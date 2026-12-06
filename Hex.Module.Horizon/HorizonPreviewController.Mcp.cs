using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

using Horizon.Engine.Bridge;
using Horizon.Graphics;

namespace Hex.Dawn;

internal static class HorizonMcpTools
{
    public static JsonObject SerializeGameStatus(HorizonSessionHost host, bool pausedAtBreakpoint = false)
    {
        HorizonSessionState state = host.State;
        bool inactive = state is HorizonSessionState.Stopped or HorizonSessionState.Crashed;
        return new JsonObject
        {
            ["state"] = state.ToString(),
            ["project"] = host.ActiveProject?.Name ?? string.Empty,
            ["scene"] = inactive ? string.Empty : host.SceneName,
            ["fps"] = (inactive || pausedAtBreakpoint) ? 0.0 : host.Fps,
            ["frameTimeMs"] = (inactive || pausedAtBreakpoint) ? 0.0 : host.FrameTimeMs,
            ["paused"] = !inactive && (state == HorizonSessionState.Paused || pausedAtBreakpoint),
            ["pausedAtBreakpoint"] = pausedAtBreakpoint,
            ["detachedByHotReload"] = host.DetachedByHotReload,
            ["timeScale"] = host.TimeScale,
            ["muted"] = host.Muted,
            ["transport"] = host.ActiveTransport,
            ["hdr"] = host.ActiveHdr,
            ["pid"] = inactive ? 0 : host.GameProcessId,
            ["error"] = host.CrashMessage
        };
    }
}

internal sealed partial class HorizonPreviewController
{
    public bool TryHandleMcpTool(string toolName, JsonObject arguments, out IEnumerable<McpToolResult?> result)
    {
        switch (toolName)
        {
            case "hex_game_play":
                result = McpGamePlay(arguments);
                return true;
            case "hex_game_scene_tree":
                result = McpGameSceneTree(arguments);
                return true;
            case "hex_game_inspect":
                result = McpGameInspect(arguments);
                return true;
            case "hex_game_set":
                result = McpGameSet(arguments);
                return true;
            case "hex_game_screenshot":
                result = McpGameScreenshot(arguments);
                return true;
            default:
                result = Array.Empty<McpToolResult?>();
                return false;
        }
    }

    private IEnumerable<McpToolResult?> McpGamePlay(JsonObject arguments)
    {
        string action = (arguments.String("action") ?? "status").Trim().ToLowerInvariant();
        if (arguments.Number("time_scale") is { } timeScale)
        {
            if (!double.IsFinite(timeScale) || timeScale <= 0.0)
            {
                yield return McpToolResult.Error("'time_scale' must be a positive finite number.");
                yield break;
            }
            host.SetTimeScale((float)timeScale);
        }

        switch (action)
        {
            case "status":
                yield return McpToolResult.Text(HorizonMcpTools.SerializeGameStatus(host, debugger.DebugStopped).ToJsonString());
                yield break;

            case "play":
            case "debug":
                PlayInPreview(debug: action == "debug");
                long deadline = Environment.TickCount64 + 60_000;
                while (Environment.TickCount64 < deadline
                    && host.State is HorizonSessionState.Building or HorizonSessionState.Starting)
                {
                    yield return null;
                }
                yield return McpToolResult.Text(HorizonMcpTools.SerializeGameStatus(host, debugger.DebugStopped).ToJsonString());
                yield break;

            case "stop":
                StopPreview();
                yield return McpToolResult.Text(HorizonMcpTools.SerializeGameStatus(host, debugger.DebugStopped).ToJsonString());
                yield break;

            case "pause":
                if (!TryGetActiveBridge(out HorizonBridgeServer? pauseBridge, out string? pauseErr))
                {
                    yield return McpToolResult.Error(pauseErr!);
                    yield break;
                }
                pauseBridge!.SendControl(BridgeControlAction.Pause);
                long pauseDeadline = Environment.TickCount64 + 400;
                while (Environment.TickCount64 < pauseDeadline
                    && host.State == HorizonSessionState.Running)
                {
                    yield return null;
                }
                yield return McpToolResult.Text(HorizonMcpTools.SerializeGameStatus(host, debugger.DebugStopped).ToJsonString());
                yield break;

            case "resume":
                if (!TryGetActiveBridge(out HorizonBridgeServer? resumeBridge, out string? resumeErr))
                {
                    yield return McpToolResult.Error(resumeErr!);
                    yield break;
                }
                resumeBridge!.SendControl(BridgeControlAction.Resume);
                long resumeDeadline = Environment.TickCount64 + 400;
                while (Environment.TickCount64 < resumeDeadline
                    && host.State == HorizonSessionState.Paused)
                {
                    yield return null;
                }
                yield return McpToolResult.Text(HorizonMcpTools.SerializeGameStatus(host, debugger.DebugStopped).ToJsonString());
                yield break;

            case "step":
                if (!TryGetActiveBridge(out _, out string? stepErr) || !host.StepFrame())
                {
                    yield return McpToolResult.Error(stepErr ?? "No active Horizon game preview is running.");
                    yield break;
                }
                long stepDeadline = Environment.TickCount64 + 120;
                while (Environment.TickCount64 < stepDeadline)
                    yield return null;
                yield return McpToolResult.Text(HorizonMcpTools.SerializeGameStatus(host, debugger.DebugStopped).ToJsonString());
                yield break;

            case "overlay":
            {
                if (host.Bridge is not { IsConnected: true })
                {
                    yield return McpToolResult.Error("No active Horizon game preview is running.");
                    yield break;
                }

                string? overlayName = arguments.String("overlay");
                if (string.IsNullOrWhiteSpace(overlayName))
                {
                    yield return McpToolResult.Error("'overlay' is required when action is 'overlay'.");
                    yield break;
                }

                bool? enabled = arguments["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out bool eb) ? eb : null;
                int? detail = arguments.Integer("detail") is { } d ? (int)d : null;
                Task<HorizonDebugOverlayResult> overlayTask = host.SetDebugOverlayAsync(overlayName, enabled, detail);
                while (!overlayTask.IsCompleted)
                    yield return null;

                if (!overlayTask.IsCompletedSuccessfully)
                {
                    yield return McpToolResult.Error(overlayTask.Exception?.InnerException?.Message ?? "Failed to update debug overlay.");
                    yield break;
                }

                HorizonDebugOverlayResult res = overlayTask.Result;
                if (!res.Ok)
                {
                    yield return McpToolResult.Error(res.Error ?? "Debug overlay update failed.");
                    yield break;
                }

                var debugStateJson = new JsonObject
                {
                    ["ok"] = true,
                    ["layoutOutlines"] = res.LayoutOutlines,
                    ["physicsOutlines"] = res.PhysicsOutlines,
                    ["performanceOverlayDetail"] = res.PerformanceOverlayDetail
                };
                if (!string.IsNullOrEmpty(res.Message))
                    debugStateJson["message"] = res.Message;
                yield return McpToolResult.Text(debugStateJson.ToJsonString());
                yield break;
            }

            default:
                yield return McpToolResult.Error($"Unknown game action '{action}'.");
                yield break;
        }
    }

    private bool TryGetActiveBridge(out HorizonBridgeServer? bridge, out string? error)
    {
        bridge = null;
        if (host.State == HorizonSessionState.Crashed)
        {
            error = string.IsNullOrWhiteSpace(host.CrashMessage)
                ? "Horizon game preview crashed."
                : $"Horizon game preview crashed: {host.CrashMessage}";
            return false;
        }

        if (debugger.DebugStopped)
        {
            error = "Game is stopped at a debugger breakpoint; resume execution before querying the live bridge.";
            return false;
        }

        if (host.State == HorizonSessionState.Stopped || host.Bridge is not { IsConnected: true } active)
        {
            error = "No active Horizon game preview is running.";
            return false;
        }

        bridge = active;
        error = null;
        return true;
    }

    private IEnumerable<McpToolResult?> McpGameSceneTree(JsonObject arguments)
    {
        if (!TryGetActiveBridge(out HorizonBridgeServer? bridge, out string? err))
        {
            yield return McpToolResult.Error(err!);
            yield break;
        }

        Task<JsonObject> req = bridge!.SendRequestAsync(id => HorizonBridgeProtocol.CreateGetSceneTree(id));
        while (!req.IsCompleted)
            yield return null;

        yield return req.IsCompletedSuccessfully
            ? McpToolResult.Text(req.Result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }))
            : McpToolResult.Error(req.Exception?.InnerException?.Message ?? "Failed to fetch scene tree.");
    }

    private IEnumerable<McpToolResult?> McpGameInspect(JsonObject arguments)
    {
        if (!TryGetActiveBridge(out HorizonBridgeServer? bridge, out string? err))
        {
            yield return McpToolResult.Error(err!);
            yield break;
        }

        long objId = arguments["id"] is JsonValue idVal && idVal.TryGetValue<long>(out long parsed)
            ? parsed
            : arguments.Integer("id") ?? 0;
        if (objId <= 0)
        {
            yield return McpToolResult.Error("Object 'id' must be a positive integer.");
            yield break;
        }

        string[] path = HorizonBridgeProtocol.ReadStringArray(arguments, "path");
        Task<JsonObject> req = bridge!.SendRequestAsync(reqId => HorizonBridgeProtocol.CreateInspectObject(objId, path, reqId));
        while (!req.IsCompleted)
            yield return null;

        yield return req.IsCompletedSuccessfully
            ? McpToolResult.Text(req.Result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }))
            : McpToolResult.Error(req.Exception?.InnerException?.Message ?? "Failed to inspect object.");
    }

    private IEnumerable<McpToolResult?> McpGameSet(JsonObject arguments)
    {
        if (!TryGetActiveBridge(out HorizonBridgeServer? bridge, out string? err))
        {
            yield return McpToolResult.Error(err!);
            yield break;
        }

        long objId = arguments["id"] is JsonValue idVal && idVal.TryGetValue<long>(out long parsed)
            ? parsed
            : arguments.Integer("id") ?? 0;
        string? member = arguments.String("member");
        if (objId <= 0 || string.IsNullOrWhiteSpace(member))
        {
            yield return McpToolResult.Error("Both 'id' and 'member' are required.");
            yield break;
        }

        string[] path = HorizonBridgeProtocol.ReadStringArray(arguments, "path");
        if (!arguments.TryGetPropertyValue("value", out JsonNode? valNode))
        {
            yield return McpToolResult.Error("'value' is required.");
            yield break;
        }
        JsonNode? clonedVal = valNode?.DeepClone();

        Task<JsonObject> req = bridge!.SendRequestAsync(reqId =>
            HorizonBridgeProtocol.CreateSetMember(objId, member, clonedVal, path, reqId));
        while (!req.IsCompleted)
            yield return null;

        if (!req.IsCompletedSuccessfully)
        {
            yield return McpToolResult.Error(req.Exception?.InnerException?.Message ?? "Failed to set member.");
            yield break;
        }

        bool ok = HorizonBridgeProtocol.TryGetBool(req.Result, "ok", false);
        yield return ok
            ? McpToolResult.Text(req.Result.ToJsonString())
            : McpToolResult.Error(HorizonBridgeProtocol.TryGetString(req.Result, "error") ?? "Member update failed.");
    }

    private IEnumerable<McpToolResult?> McpGameScreenshot(JsonObject arguments)
    {
        if (host.State is HorizonSessionState.Stopped or HorizonSessionState.Crashed)
        {
            string why = host.State == HorizonSessionState.Crashed && !string.IsNullOrWhiteSpace(host.CrashMessage)
                ? $" ({host.CrashMessage})"
                : string.Empty;
            yield return McpToolResult.Error($"Cannot capture game screenshot while preview is {host.State}{why}.");
            yield break;
        }

        if (!IsPreviewShown)
        {
            yield return McpToolResult.Error("Game Preview tab is hidden; switch to Game Preview to capture a viewport screenshot.");
            yield break;
        }

        float scale = (float)Math.Clamp(arguments.Number("scale") ?? 1.0, 0.1, 1.0);
        if (viewport.TryCopyCachedFramePixels(out byte[] rgba, out int width, out int height))
        {
            Task<(byte[] Png, int Width, int Height)> encoded = Task.Run(() =>
                HexPictures.Cut(new ImagePixels(width, height, rgba), 0, 0, width, height, scale));
            while (!encoded.IsCompleted)
                yield return null;

            var (png, outW, outH) = encoded.Result;
            yield return McpToolResult.Image(png,
                $"Horizon preview frame {width}x{height} (shown {outW}x{outH}, transport={host.ActiveTransport}{(host.ActiveHdr ? " hdr" : string.Empty)}).");
            yield break;
        }

        // In vulkan_shared mode or before shared memory upload, capture the live rendered surface region cleanly.
        HorizonViewportView.HorizonViewportSurface surface = viewport.Surface;
        UIRect surfaceBounds = surface.Bounds;
        if (!IsPreviewShown || surfaceBounds.IsEmpty || surface.Module is not { } surfaceModule
            || mcpBox is null || captureWindowPixels is null)
        {
            yield return McpToolResult.Error("No rendered preview frame is available yet.");
            yield break;
        }

        Vector4 box = mcpBox(surfaceModule, surfaceBounds);
        Task<ImagePixels> capture = captureWindowPixels();
        while (!capture.IsCompleted)
            yield return null;

        ImagePixels windowPixels = capture.Result;
        int rx = Math.Clamp((int)MathF.Floor(box.X), 0, Math.Max(0, windowPixels.Width - 1));
        int ry = Math.Clamp((int)MathF.Floor(box.Y), 0, Math.Max(0, windowPixels.Height - 1));
        int rw = Math.Clamp((int)MathF.Ceiling(box.Z), 1, windowPixels.Width - rx);
        int rh = Math.Clamp((int)MathF.Ceiling(box.W), 1, windowPixels.Height - ry);

        Task<(byte[] Png, int Width, int Height)> cutTask = Task.Run(() =>
            HexPictures.Cut(windowPixels, rx, ry, rw, rh, scale));
        while (!cutTask.IsCompleted)
            yield return null;

        var (winPng, winOutW, winOutH) = cutTask.Result;
        yield return McpToolResult.Image(winPng,
            $"Horizon preview surface {rw}x{rh} (shown {winOutW}x{winOutH}, transport={host.ActiveTransport}{(host.ActiveHdr ? " hdr" : string.Empty)}).");
    }
}
