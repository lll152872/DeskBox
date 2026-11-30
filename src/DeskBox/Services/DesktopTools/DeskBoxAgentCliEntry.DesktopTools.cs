using System.Text.Json;

namespace DeskBox.Services;

/// <summary>
/// MCP <c>tools/call</c> side of the <c>deskbox_desktop_*</c> family.
///
/// Split out of <see cref="DeskBoxAgentCliEntry"/> so the dispatcher stays a thin switch. Tools
/// that only need the shell / native ABI / file system run inline in the <c>--mcp</c> process and
/// therefore keep working while the DeskBox UI is closed; tools that need the live
/// <see cref="WidgetManager"/> go through the agent bridge and return an explicit error (never an
/// empty success) when the desktop host is unreachable.
/// </summary>
public static partial class DeskBoxAgentCliEntry
{
    private static async Task<string> HandleDesktopToolCallAsync(
        string toolName,
        JsonElement argsEl,
        JsonElement idEl,
        string? pipeNameOverride,
        CancellationToken cancellationToken,
        Func<Action<Utf8JsonWriter>, CancellationToken, Task<string?>>? directBridgeSender)
    {
        JsonElement args = NormalizeDesktopToolArguments(argsEl);
        switch (toolName)
        {
            case DeskBoxDesktopToolsCatalog.ToolGetLayout:
                return await ForwardDesktopOpToBridgeAsync(
                    idEl,
                    DeskBoxDesktopToolOperations.OpLayout,
                    static _ => { },
                    "The live desktop layout can only be read from a running DeskBox desktop host. Start DeskBox and retry.",
                    pipeNameOverride,
                    cancellationToken,
                    directBridgeSender);

            case DeskBoxDesktopToolsCatalog.ToolHideIcons:
                return await ForwardDesktopOpToBridgeAsync(
                    idEl,
                    DeskBoxDesktopToolOperations.OpIcons,
                    static w => w.WriteBoolean("hidden", true),
                    "Hiding the native desktop icons requires the running DeskBox desktop host (Explorer is driven from that session). Start DeskBox and retry.",
                    pipeNameOverride,
                    cancellationToken,
                    directBridgeSender);

            case DeskBoxDesktopToolsCatalog.ToolShowIcons:
                return await ForwardDesktopOpToBridgeAsync(
                    idEl,
                    DeskBoxDesktopToolOperations.OpIcons,
                    static w => w.WriteBoolean("hidden", false),
                    "Showing the native desktop icons requires the running DeskBox desktop host (Explorer is driven from that session). Start DeskBox and retry.",
                    pipeNameOverride,
                    cancellationToken,
                    directBridgeSender);

            case DeskBoxDesktopToolsCatalog.ToolListShortcuts:
                return BuildMcpBridgeResult(idEl, DeskBoxDesktopToolOperations.BuildShortcutsJson(args));

            case DeskBoxDesktopToolsCatalog.ToolCreateShortcut:
                return BuildMcpBridgeResult(idEl, DeskBoxDesktopToolOperations.CreateShortcut(args));

            case DeskBoxDesktopToolsCatalog.ToolMusicVolume:
                return BuildMcpBridgeResult(idEl, DeskBoxDesktopToolOperations.HandleMusicVolume(args));

            case DeskBoxDesktopToolsCatalog.ToolRecycleBin:
                return BuildMcpBridgeResult(idEl, await DeskBoxDesktopToolOperations.HandleRecycleBinAsync(args));

            case DeskBoxDesktopToolsCatalog.ToolOrganizeFiles:
                return await ForwardDesktopOpToBridgeAsync(
                    idEl,
                    DeskBoxDesktopToolOperations.OpOrganizeFiles,
                    w => WriteDesktopArguments(w, args, "paths", "targetWidgetId", "confirm"),
                    "Moving files into a widget's managed folder requires the running DeskBox desktop host. Start DeskBox and retry.",
                    pipeNameOverride,
                    cancellationToken,
                    directBridgeSender);

            case DeskBoxDesktopToolsCatalog.ToolWidgetDelete:
                return await ForwardDesktopOpToBridgeAsync(
                    idEl,
                    DeskBoxDesktopToolOperations.OpWidgetDelete,
                    w => WriteDesktopArguments(w, args, "widgetId", "confirm"),
                    "Deleting a desktop widget requires the running DeskBox desktop host. Start DeskBox and retry.",
                    pipeNameOverride,
                    cancellationToken,
                    directBridgeSender);

            default:
                return BuildJsonRpcError(idEl, -32602, $"Unknown tool '{toolName}'.");
        }
    }

    private static async Task<string> ForwardDesktopOpToBridgeAsync(
        JsonElement idEl,
        string op,
        Action<Utf8JsonWriter> writeOpArguments,
        string offlineMessage,
        string? pipeNameOverride,
        CancellationToken cancellationToken,
        Func<Action<Utf8JsonWriter>, CancellationToken, Task<string?>>? directBridgeSender)
    {
        string? bridgeResp = await SendToBridgeEnsuringAppAsync(
            w =>
            {
                w.WriteString("op", op);
                writeOpArguments(w);
            },
            pipeNameOverride,
            autoLaunchAppIfOffline: false,
            cancellationToken,
            directBridgeSender);

        if (bridgeResp is null)
        {
            return BuildMcpTextToolResult(idEl, offlineMessage, isError: true);
        }

        return BuildMcpBridgeResult(idEl, bridgeResp);
    }

    private static JsonElement NormalizeDesktopToolArguments(JsonElement argsEl)
    {
        if (argsEl.ValueKind == JsonValueKind.Object)
        {
            return argsEl;
        }

        using JsonDocument empty = JsonDocument.Parse("{}");
        return empty.RootElement.Clone();
    }

    private static void WriteDesktopArguments(Utf8JsonWriter writer, JsonElement args, params string[] propertyNames)
    {
        foreach (string propertyName in propertyNames)
        {
            if (args.TryGetProperty(propertyName, out JsonElement value) &&
                value.ValueKind != JsonValueKind.Null &&
                value.ValueKind != JsonValueKind.Undefined)
            {
                writer.WritePropertyName(propertyName);
                value.WriteTo(writer);
            }
        }
    }
}
