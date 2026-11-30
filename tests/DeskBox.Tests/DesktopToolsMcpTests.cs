using System.Text.Json;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// Contract tests for the <c>deskbox_desktop_*</c> MCP tool family: schema/annotation wiring,
/// inline (host-less) execution paths, and the confirm gate on destructive tools.
/// </summary>
public sealed class DesktopToolsMcpTests
{
    private static readonly string[] DesktopTools =
    [
        "deskbox_desktop_get_layout",
        "deskbox_desktop_hide_icons",
        "deskbox_desktop_show_icons",
        "deskbox_desktop_list_shortcuts",
        "deskbox_desktop_create_shortcut",
        "deskbox_desktop_organize_files",
        "deskbox_desktop_music_volume",
        "deskbox_desktop_recycle_bin",
        "deskbox_desktop_widget_delete"
    ];

    private static readonly string[] DestructiveTools =
    [
        "deskbox_desktop_create_shortcut",
        "deskbox_desktop_organize_files",
        "deskbox_desktop_recycle_bin",
        "deskbox_desktop_widget_delete"
    ];

    [Fact]
    public async Task ToolsList_ExposesDesktopTools_WithExpectedAnnotations()
    {
        string? listResp = await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""",
            pipeNameOverride: "unused");
        Assert.NotNull(listResp);

        using JsonDocument doc = JsonDocument.Parse(listResp!);
        JsonElement tools = doc.RootElement.GetProperty("result").GetProperty("tools");
        Assert.Equal(17, tools.GetArrayLength());

        var annotations = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonElement tool in tools.EnumerateArray())
        {
            Assert.False(tool.GetProperty("inputSchema").GetProperty("additionalProperties").GetBoolean());
            annotations[tool.GetProperty("name").GetString()!] = tool.GetProperty("annotations");
        }

        foreach (string name in DesktopTools)
        {
            Assert.True(annotations.ContainsKey(name), $"tools/list is missing '{name}'.");
        }

        Assert.True(annotations["deskbox_desktop_get_layout"].GetProperty("readOnlyHint").GetBoolean());
        Assert.True(annotations["deskbox_desktop_list_shortcuts"].GetProperty("readOnlyHint").GetBoolean());

        foreach (string name in DestructiveTools)
        {
            Assert.True(
                annotations[name].GetProperty("destructiveHint").GetBoolean(),
                $"'{name}' is destructive and must declare destructiveHint=true.");
        }
    }

    [Fact]
    public async Task DesktopTools_GetLayout_FailsExplicitly_WhenDesktopHostIsOffline()
    {
        string? resp = await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"deskbox_desktop_get_layout","arguments":{}}}""",
            pipeNameOverride: $"deskbox-nonexistent-pipe-{Guid.NewGuid():N}");
        Assert.NotNull(resp);

        using JsonDocument doc = JsonDocument.Parse(resp!);
        JsonElement result = doc.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("DeskBox", FirstText(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DesktopTools_ListShortcuts_RunsWithoutDesktopHost()
    {
        string? resp = await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"deskbox_desktop_list_shortcuts","arguments":{"includeTarget":false}}}""",
            pipeNameOverride: $"deskbox-nonexistent-pipe-{Guid.NewGuid():N}");
        Assert.NotNull(resp);

        using JsonDocument doc = JsonDocument.Parse(resp!);
        JsonElement result = doc.RootElement.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.Contains("\"shortcuts\"", FirstText(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DesktopTools_CreateShortcut_RejectsRelativeTarget()
    {
        string? resp = await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"deskbox_desktop_create_shortcut","arguments":{"name":"DeskBox agent test","targetPath":"notepad.exe"}}}""",
            pipeNameOverride: "unused");
        Assert.NotNull(resp);

        using JsonDocument doc = JsonDocument.Parse(resp!);
        JsonElement result = doc.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("absolute path", FirstText(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DesktopTools_CreateShortcut_RejectsPathSeparatorInName()
    {
        string targetPath = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        string requestJson =
            "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"deskbox_desktop_create_shortcut\"," +
            "\"arguments\":{\"name\":\"" + Escape("..\\evil") + "\",\"targetPath\":\"" + Escape(targetPath) + "\"}}}";

        string? resp = await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(requestJson, pipeNameOverride: "unused");
        Assert.NotNull(resp);

        using JsonDocument doc = JsonDocument.Parse(resp!);
        JsonElement result = doc.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("not allowed in a file name", FirstText(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DesktopTools_MusicVolume_RejectsOutOfRangeLevel()
    {
        string? resp = await DeskBoxAgentCliEntry.HandleMcpRpcMessageAsync(
            """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"deskbox_desktop_music_volume","arguments":{"volume":142}}}""",
            pipeNameOverride: "unused");
        Assert.NotNull(resp);

        using JsonDocument doc = JsonDocument.Parse(resp!);
        JsonElement result = doc.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("between 0 and 100", FirstText(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DesktopTools_DestructiveOperations_RequireExplicitConfirm()
    {
        using JsonDocument argsDoc = JsonDocument.Parse(
            """
            {"action":"empty"}
            """);
        string emptyBin = await DeskBoxDesktopToolOperations.HandleRecycleBinAsync(argsDoc.RootElement);
        Assert.Contains("confirm=true", ErrorOf(emptyBin), StringComparison.Ordinal);

        using JsonDocument restoreDoc = JsonDocument.Parse(
            """
            {"action":"restore","items":["C:\\Temp\\gone.txt"]}
            """);
        string restore = await DeskBoxDesktopToolOperations.HandleRecycleBinAsync(restoreDoc.RootElement);
        Assert.Contains("confirm=true", ErrorOf(restore), StringComparison.Ordinal);

        using JsonDocument organizeDoc = JsonDocument.Parse(
            """
            {"paths":["C:\\Temp\\a.txt"],"targetWidgetId":"w1"}
            """);
        string organize = await DeskBoxDesktopToolOperations.OrganizeFilesAsync(organizeDoc.RootElement, manager: null);
        Assert.Contains("confirm=true", ErrorOf(organize), StringComparison.Ordinal);

        using JsonDocument deleteDoc = JsonDocument.Parse(
            """
            {"widgetId":"w1"}
            """);
        string delete = await DeskBoxDesktopToolOperations.DeleteWidgetAsync(deleteDoc.RootElement, manager: null);
        Assert.Contains("confirm=true", ErrorOf(delete), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DesktopTools_RecycleBin_RejectsUnknownAction()
    {
        using JsonDocument argsDoc = JsonDocument.Parse(
            """
            {"action":"shred"}
            """);
        string response = await DeskBoxDesktopToolOperations.HandleRecycleBinAsync(argsDoc.RootElement);
        Assert.Contains("list, restore, empty", ErrorOf(response), StringComparison.Ordinal);
    }

    private static string FirstText(JsonElement result) =>
        result.GetProperty("content")[0].GetProperty("text").GetString() ?? string.Empty;

    private static string ErrorOf(string bridgeJson)
    {
        using JsonDocument doc = JsonDocument.Parse(bridgeJson);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        return doc.RootElement.GetProperty("error").GetString() ?? string.Empty;
    }

    private static string Escape(string value) => JsonSerializer.Serialize(value).Trim('"');
}
