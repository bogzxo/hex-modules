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
            case "hex_game_logs":
                result = McpGameLogs(arguments);
                return true;
            case "hex_game_input":
                result = McpGameInput(arguments);
                return true;
            case "hex_game_spawn":
                result = McpGameSpawn(arguments);
                return true;
            case "hex_game_delete":
                result = McpGameDelete(arguments);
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

    private IEnumerable<McpToolResult?> McpGameLogs(JsonObject arguments)
    {
        int most = Math.Clamp(arguments.Integer("most") ?? 100, 1, 500);
        string? level = arguments.String("level")?.Trim();
        List<HorizonLogEntry> all = host.SnapshotLogs();
        IEnumerable<HorizonLogEntry> filtered = string.IsNullOrEmpty(level)
            ? all
            : all.Where(entry => entry.Level.Contains(level, StringComparison.OrdinalIgnoreCase));
        HorizonLogEntry[] tail = [.. filtered.TakeLast(most)];
        if (tail.Length == 0)
        {
            yield return McpToolResult.Text("No matching game logs.");
            yield break;
        }
        var sb = new System.Text.StringBuilder();
        foreach (HorizonLogEntry entry in tail)
            sb.Append($"[{entry.Timestamp:HH:mm:ss.fff}] [{entry.Level}] {entry.Message}\n");
        yield return McpToolResult.Text(sb.ToString().TrimEnd());
    }

    private IEnumerable<McpToolResult?> McpGameInput(JsonObject arguments)
    {
        if (!TryGetActiveBridge(out HorizonBridgeServer? bridge, out string? error))
        {
            yield return McpToolResult.Error(error!);
            yield break;
        }

        string action = (arguments.String("action") ?? string.Empty).Trim().ToLowerInvariant();
        Horizon.Input.InputEvent[]? events = BuildGameInputEvents(action, arguments, out string? parseError);
        if (parseError is not null || events is null || events.Length == 0)
        {
            yield return McpToolResult.Error(parseError ?? $"Unsupported action '{action}'.");
            yield break;
        }

        if (!bridge!.SendInput(events))
        {
            yield return McpToolResult.Error("Failed to enqueue synthetic input on the game bridge.");
            yield break;
        }

        yield return McpToolResult.Text($"Sent {action} ({events.Length} input event{(events.Length == 1 ? string.Empty : "s")}) to the running Horizon game.");
    }

    private IEnumerable<McpToolResult?> McpGameSpawn(JsonObject arguments)
    {
        if (!TryGetActiveBridge(out HorizonBridgeServer? bridge, out string? error))
        {
            yield return McpToolResult.Error(error!);
            yield break;
        }

        string? name = arguments.String("name")?.Trim();
        if (string.IsNullOrEmpty(name))
            name = null;
        long? parentId = arguments["parent_id"] is JsonValue pv && pv.TryGetValue<long>(out long pid) && pid > 0
            ? pid
            : arguments.Integer("parent_id") is { } pidInt && pidInt > 0 ? pidInt : null;
        string? preset = arguments.String("preset")?.Trim();

        Task<HorizonEntityMutationResult> createTask = !string.IsNullOrEmpty(preset)
            ? bridge!.CreateEntityPresetAsync(parentId, preset, name)
            : Task.Run(async () =>
            {
                JsonObject reply = await bridge!.SendRequestAsync(reqId =>
                    HorizonBridgeProtocol.CreateEntity(parentId, name, reqId)).ConfigureAwait(false);
                return HorizonBridgeJsonParsers.ParseEntityMutationResult(reply);
            });
        while (!createTask.IsCompleted)
            yield return null;

        if (!createTask.IsCompletedSuccessfully)
        {
            yield return McpToolResult.Error(createTask.Exception?.InnerException?.Message ?? "Failed to spawn entity.");
            yield break;
        }

        HorizonEntityMutationResult created = createTask.Result;
        if (!created.Ok)
        {
            yield return McpToolResult.Error(created.Error ?? "Entity creation failed.");
            yield break;
        }

        var attached = new JsonArray();
        string[] components = HorizonBridgeProtocol.ReadStringArray(arguments, "components");
        foreach (string comp in components)
        {
            if (string.IsNullOrWhiteSpace(comp))
                continue;
            Task<HorizonEntityMutationResult> addTask = bridge!.AddComponentAsync(created.Id, comp.Trim());
            while (!addTask.IsCompleted)
                yield return null;
            if (addTask.IsCompletedSuccessfully && addTask.Result.Ok)
            {
                attached.Add((JsonNode)new JsonObject
                {
                    ["type"] = comp.Trim(),
                    ["id"] = addTask.Result.Id,
                    ["ok"] = true
                });
            }
            else
            {
                attached.Add((JsonNode)new JsonObject
                {
                    ["type"] = comp.Trim(),
                    ["ok"] = false,
                    ["error"] = addTask.IsCompletedSuccessfully
                        ? (addTask.Result.Error ?? "Failed to add component.")
                        : (addTask.Exception?.InnerException?.Message ?? "Failed to add component.")
                });
            }
        }

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["id"] = created.Id,
            ["name"] = created.Name ?? name ?? string.Empty,
            ["parentId"] = created.ParentId,
            ["preset"] = preset ?? "Empty",
            ["components"] = attached
        };
        yield return McpToolResult.Text(payload.ToJsonString(), payload);
    }

    private IEnumerable<McpToolResult?> McpGameDelete(JsonObject arguments)
    {
        if (!TryGetActiveBridge(out HorizonBridgeServer? bridge, out string? error))
        {
            yield return McpToolResult.Error(error!);
            yield break;
        }

        long id = arguments["id"] is JsonValue idVal && idVal.TryGetValue<long>(out long parsed)
            ? parsed
            : arguments.Integer("id") ?? 0;
        if (id <= 0)
        {
            yield return McpToolResult.Error("Entity 'id' must be a positive integer.");
            yield break;
        }

        Task<HorizonEntityMutationResult> destroyTask = bridge!.DestroyEntityAsync(id);
        while (!destroyTask.IsCompleted)
            yield return null;

        if (!destroyTask.IsCompletedSuccessfully)
        {
            yield return McpToolResult.Error(destroyTask.Exception?.InnerException?.Message ?? "Failed to delete entity.");
            yield break;
        }

        HorizonEntityMutationResult res = destroyTask.Result;
        var payload = new JsonObject
        {
            ["ok"] = res.Ok,
            ["id"] = id,
            ["error"] = res.Error
        };
        yield return res.Ok
            ? McpToolResult.Text(payload.ToJsonString(), payload)
            : McpToolResult.Error(res.Error ?? $"Failed to delete entity {id}.", payload);
    }

    internal static Horizon.Input.InputEvent[]? BuildGameInputEvents(string action, JsonObject arguments, out string? error)
    {
        error = null;
        long ts = System.Diagnostics.Stopwatch.GetTimestamp();
        Vector2 pos = new((float)(arguments.Number("x") ?? 0.0), (float)(arguments.Number("y") ?? 0.0));
        Horizon.Input.MouseButton button = (arguments.String("button") ?? "left").Trim().ToLowerInvariant() switch
        {
            "right" => Horizon.Input.MouseButton.Right,
            "middle" => Horizon.Input.MouseButton.Middle,
            _ => Horizon.Input.MouseButton.Left
        };

        switch (action)
        {
            case "key_down":
            case "key_up":
            case "key_tap":
            {
                string? keyName = arguments.String("key")?.Trim();
                if (string.IsNullOrEmpty(keyName) || !Enum.TryParse(keyName, ignoreCase: true, out Horizon.Input.Key key))
                {
                    error = $"Invalid or missing Horizon.Input.Key '{keyName ?? string.Empty}'.";
                    return null;
                }
                if (action == "key_tap")
                    return [Horizon.Input.InputEvent.KeyChange(key, down: true), Horizon.Input.InputEvent.KeyChange(key, down: false)];
                return [Horizon.Input.InputEvent.KeyChange(key, down: action == "key_down")];
            }

            case "text":
            {
                string text = arguments.String("text") ?? string.Empty;
                if (text.Length == 0)
                {
                    error = "text must be non-empty for action='text'.";
                    return null;
                }
                return [Horizon.Input.InputEvent.Typed(text)];
            }

            case "mouse_move":
                return [new Horizon.Input.InputEvent { Kind = Horizon.Input.InputEventKind.PointerMove, Position = pos, PointerKind = Horizon.Input.PointerKind.Mouse, Timestamp = ts }];

            case "mouse_down":
                return [new Horizon.Input.InputEvent { Kind = Horizon.Input.InputEventKind.PointerDown, Position = pos, Button = button, PointerKind = Horizon.Input.PointerKind.Mouse, Timestamp = ts }];

            case "mouse_up":
                return [new Horizon.Input.InputEvent { Kind = Horizon.Input.InputEventKind.PointerUp, Position = pos, Button = button, PointerKind = Horizon.Input.PointerKind.Mouse, Timestamp = ts }];

            case "click":
                return
                [
                    new Horizon.Input.InputEvent { Kind = Horizon.Input.InputEventKind.PointerMove, Position = pos, PointerKind = Horizon.Input.PointerKind.Mouse, Timestamp = ts },
                    new Horizon.Input.InputEvent { Kind = Horizon.Input.InputEventKind.PointerDown, Position = pos, Button = button, PointerKind = Horizon.Input.PointerKind.Mouse, Timestamp = ts },
                    new Horizon.Input.InputEvent { Kind = Horizon.Input.InputEventKind.PointerUp, Position = pos, Button = button, PointerKind = Horizon.Input.PointerKind.Mouse, Timestamp = ts }
                ];

            case "scroll":
                return [new Horizon.Input.InputEvent { Kind = Horizon.Input.InputEventKind.Scroll, Position = pos, ScrollY = (float)(arguments.Number("scroll_y") ?? -1.0), Timestamp = ts }];

            default:
                error = $"Unknown input action '{action}'.";
                return null;
        }
    }
}
