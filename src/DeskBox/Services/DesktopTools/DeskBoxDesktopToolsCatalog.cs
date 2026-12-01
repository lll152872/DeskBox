using System.Text.Json;

namespace DeskBox.Services;

/// <summary>
/// MCP catalog entries for the <c>deskbox_desktop_*</c> tool family: real desktop actions
/// (layout, native icons, shortcuts, file organization, media volume, Recycle Bin, widget
/// removal) exposed next to the existing "AI builds widgets" tools.
///
/// Kept out of <see cref="DeskBoxAgentCliEntry"/> so that file stays a thin dispatcher; the
/// tool contract lives here and the execution lives in <see cref="DeskBoxDesktopToolOperations"/>.
/// </summary>
internal static class DeskBoxDesktopToolsCatalog
{
    internal const string ToolGetLayout = "deskbox_desktop_get_layout";
    internal const string ToolHideIcons = "deskbox_desktop_hide_icons";
    internal const string ToolShowIcons = "deskbox_desktop_show_icons";
    internal const string ToolListShortcuts = "deskbox_desktop_list_shortcuts";
    internal const string ToolCreateShortcut = "deskbox_desktop_create_shortcut";
    internal const string ToolOrganizeFiles = "deskbox_desktop_organize_files";
    internal const string ToolMusicVolume = "deskbox_desktop_music_volume";
    internal const string ToolRecycleBin = "deskbox_desktop_recycle_bin";
    internal const string ToolWidgetDelete = "deskbox_desktop_widget_delete";

    internal static bool IsDesktopToolName(string toolName) => toolName switch
    {
        ToolGetLayout or ToolHideIcons or ToolShowIcons or ToolListShortcuts or ToolCreateShortcut or
        ToolOrganizeFiles or ToolMusicVolume or ToolRecycleBin or ToolWidgetDelete => true,
        _ => false
    };

    /// <summary>
    /// Localized descriptions are intentionally the plain English contract text: the locale
    /// tables ship outside this change's boundary, and <c>LocalizationService.T</c> returns the
    /// key verbatim for unknown keys, so the diagnostics flyout stays readable instead of blank.
    /// </summary>
    internal static IReadOnlyList<DeskBoxAgentCliEntry.McpToolSummary> Summaries =>
    [
        new(ToolGetLayout, "Read the live desktop layout: every widget on the desktop (built-in and custom) with its id, name, kind, position, size and visibility", "Read the live desktop layout"),
        new(ToolHideIcons, "Hide the native Windows desktop icons (session-scoped, restored when DeskBox exits)", "Hide native desktop icons"),
        new(ToolShowIcons, "Show the native Windows desktop icons again", "Show native desktop icons"),
        new(ToolListShortcuts, "List desktop shortcuts with their target path", "List desktop shortcuts"),
        new(ToolCreateShortcut, "Create a desktop shortcut (.lnk) pointing at a target path", "Create a desktop shortcut"),
        new(ToolOrganizeFiles, "Move files or folders into a widget's managed folder (destructive)", "Organize files into a widget"),
        new(ToolMusicVolume, "Read or set the media session / system volume (0-100)", "Read or set media volume"),
        new(ToolRecycleBin, "List, restore or empty the Windows Recycle Bin (empty is irreversible)", "Recycle Bin operations"),
        new(ToolWidgetDelete, "Delete a custom widget from the desktop (destructive)", "Delete a custom widget")
    ];

    /// <summary>
    /// Appends the nine desktop tool definitions to the MCP <c>tools/list</c> array. The caller has
    /// already opened the array.
    /// </summary>
    internal static void WriteCatalog(Utf8JsonWriter writer)
    {
        WriteTool(
            writer,
            ToolGetLayout,
            "Read the live DeskBox desktop layout: every widget on the desktop with its widgetId, name, kind, " +
            "position (physical pixels), size (logical pixels), visibility and mapped folder, plus whether the " +
            "native desktop icons are currently hidden. Each row carries source=\"builtin\" (File surfaces, " +
            "Clipboard, Glance, Search, Todo, ...) or source=\"custom\" (declarative native widgets); built-in " +
            "rows report kind from widgetKind and enabled from featureWidgetEnabledStates. Requires the DeskBox " +
            "desktop host to be running.",
            writeProperties: static _ => { },
            readOnly: true,
            destructive: false,
            idempotent: true);

        WriteTool(
            writer,
            ToolHideIcons,
            "Hide the native Windows desktop icons so only DeskBox widgets remain visible. The mode is session " +
            "scoped: DeskBox restores the icons when it exits or on the next start.",
            writeProperties: static _ => { },
            readOnly: false,
            destructive: false,
            idempotent: true);

        WriteTool(
            writer,
            ToolShowIcons,
            "Show the native Windows desktop icons again (inverse of deskbox_desktop_hide_icons).",
            writeProperties: static _ => { },
            readOnly: false,
            destructive: false,
            idempotent: true);

        WriteTool(
            writer,
            ToolListShortcuts,
            "List the shortcuts (.lnk / .url) that currently sit on the desktop, with display name, file path, " +
            "target path, arguments and icon location. Works with or without the DeskBox desktop host.",
            writer2 =>
            {
                WriteProperty(writer2, "includeTarget", "boolean", "Defaults to true. Set false to skip the native target resolution.");
            },
            readOnly: true,
            destructive: false,
            idempotent: true);

        WriteTool(
            writer,
            ToolCreateShortcut,
            "Create a desktop shortcut (.lnk) that points at targetPath. Refuses to overwrite an existing shortcut " +
            "unless overwrite=true. Only the current user's desktop folder is written.",
            writer2 =>
            {
                WriteProperty(writer2, "name", "string", "Shortcut display name without the .lnk extension.");
                WriteProperty(writer2, "targetPath", "string", "Absolute path of the executable, document or folder the shortcut opens.");
                WriteProperty(writer2, "arguments", "string", "Optional command-line arguments passed to the target.");
                WriteProperty(writer2, "workingDirectory", "string", "Optional working directory for the target process.");
                WriteProperty(writer2, "iconPath", "string", "Optional icon source (exe/dll/ico path).");
                WriteProperty(writer2, "description", "string", "Optional shortcut tooltip/description text.");
                WriteProperty(writer2, "overwrite", "boolean", "Defaults to false. Set true to replace an existing shortcut with the same name.");
            },
            readOnly: false,
            destructive: true,
            idempotent: false,
            required: ["name", "targetPath"]);

        WriteTool(
            writer,
            ToolOrganizeFiles,
            "Move the given files or folders into a widget's managed folder so DeskBox lists them inside that widget. " +
            "Destructive: the source paths disappear from their current location. Requires confirm=true.",
            writer2 =>
            {
                writer2.WriteStartObject("paths");
                writer2.WriteString("type", "array");
                writer2.WriteString("description", "Absolute source paths of the files or folders to move into the widget.");
                writer2.WriteStartObject("items");
                writer2.WriteString("type", "string");
                writer2.WriteEndObject();
                writer2.WriteEndObject();
                WriteProperty(writer2, "targetWidgetId", "string", "Target widget (widgetId from deskbox_desktop_get_layout / deskbox_list_widgets) whose managed folder receives the items.");
                WriteProperty(writer2, "confirm", "boolean", "Must be true. Confirms moving the items out of their current location.");
            },
            readOnly: false,
            destructive: true,
            idempotent: false,
            required: ["paths", "targetWidgetId"]);

        WriteTool(
            writer,
            ToolMusicVolume,
            "Read or set the current media volume as a percentage. Without 'volume' it reports the current level; " +
            "with 'volume' it applies the new level. Pass appUserModelId/appName to target one media session " +
            "instead of the system media volume.",
            writer2 =>
            {
                writer2.WriteStartObject("volume");
                writer2.WriteString("type", "number");
                writer2.WriteString("description", "Optional new volume percentage (0-100). Omit to read the current volume.");
                writer2.WriteNumber("minimum", 0);
                writer2.WriteNumber("maximum", 100);
                writer2.WriteEndObject();
                WriteProperty(writer2, "appUserModelId", "string", "Optional media session AppUserModelId; selects a single session instead of the system volume.");
                WriteProperty(writer2, "appName", "string", "Optional media session display name, used when no AppUserModelId is given.");
            },
            readOnly: false,
            destructive: false,
            idempotent: true);

        WriteTool(
            writer,
            ToolRecycleBin,
            "Windows Recycle Bin operations: 'list' reports item counts, 'restore' puts the given deleted items back " +
            "at their original paths, 'empty' permanently deletes everything (IRREVERSIBLE, requires confirm=true).",
            writer2 =>
            {
                writer2.WriteStartObject("action");
                writer2.WriteString("type", "string");
                writer2.WriteStartArray("enum");
                writer2.WriteStringValue("list");
                writer2.WriteStringValue("restore");
                writer2.WriteStringValue("empty");
                writer2.WriteEndArray();
                writer2.WriteString("description", "Required. 'list', 'restore' or 'empty'.");
                writer2.WriteEndObject();
                writer2.WriteStartObject("items");
                writer2.WriteString("type", "array");
                writer2.WriteString("description", "For action='restore': the original absolute paths of the deleted items to restore.");
                writer2.WriteStartObject("items");
                writer2.WriteString("type", "string");
                writer2.WriteEndObject();
                writer2.WriteEndObject();
                WriteProperty(writer2, "confirm", "boolean", "Required for action='restore' and action='empty'.");
            },
            readOnly: false,
            destructive: true,
            idempotent: false,
            required: ["action"]);

        WriteTool(
            writer,
            ToolWidgetDelete,
            "Delete a custom widget from the desktop. Its managed folder and the files inside it are left untouched. " +
            "Requires confirm=true.",
            writer2 =>
            {
                WriteProperty(writer2, "widgetId", "string", "widgetId of the custom widget to delete.");
                WriteProperty(writer2, "confirm", "boolean", "Must be true. Confirms removing the widget from the desktop.");
            },
            readOnly: false,
            destructive: true,
            idempotent: false,
            required: ["widgetId"]);
    }

    private static void WriteTool(
        Utf8JsonWriter writer,
        string name,
        string description,
        Action<Utf8JsonWriter> writeProperties,
        bool readOnly,
        bool destructive,
        bool idempotent,
        string[]? required = null)
    {
        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WriteString("description", description);
        writer.WritePropertyName("inputSchema");
        writer.WriteStartObject();
        writer.WriteString("type", "object");
        writer.WriteBoolean("additionalProperties", false);
        if (required is { Length: > 0 })
        {
            writer.WriteStartArray("required");
            foreach (string item in required)
            {
                writer.WriteStringValue(item);
            }
            writer.WriteEndArray();
        }

        writer.WriteStartObject("properties");
        writeProperties(writer);
        writer.WriteEndObject();
        writer.WriteEndObject();
        // Same shape as DeskBoxAgentCliEntry.WriteToolAnnotations: WritePropertyName +
        // WriteStartObject (never WriteStartObject("annotations")) so contract regexes that scan
        // inputSchema property objects cannot match the annotations block.
        writer.WritePropertyName("annotations");
        writer.WriteStartObject();
        writer.WriteBoolean("readOnlyHint", readOnly);
        writer.WriteBoolean("destructiveHint", destructive);
        writer.WriteBoolean("idempotentHint", idempotent);
        writer.WriteBoolean("openWorldHint", false);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteProperty(Utf8JsonWriter writer, string name, string type, string description)
    {
        writer.WriteStartObject(name);
        writer.WriteString("type", type);
        writer.WriteString("description", description);
        writer.WriteEndObject();
    }
}
