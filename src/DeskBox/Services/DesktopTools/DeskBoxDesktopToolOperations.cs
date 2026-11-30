using System.Text;
using System.Text.Json;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

/// <summary>
/// Execution engine for the <c>deskbox_desktop_*</c> MCP tools.
///
/// Two entry points share this code:
/// <list type="bullet">
/// <item>the desktop host through <see cref="DispatchAsync"/>, which has a live
/// <see cref="WidgetManager"/> and therefore also serves layout, file organization and
/// widget deletion;</item>
/// <item>the <c>--mcp</c> process itself for the capabilities that only need the shell, the
/// native ABI or the file system (shortcuts, media volume, Recycle Bin) — that keeps those
/// tools working while the DeskBox UI is closed instead of failing silently.</item>
/// </list>
/// Every method returns a bridge-shaped JSON document (<c>{"ok":true,"result":…}</c> or
/// <c>{"ok":false,"error":"…"}</c>).
/// </summary>
internal static class DeskBoxDesktopToolOperations
{
    internal const string OpLayout = "desktop_layout";
    internal const string OpIcons = "desktop_icons";
    internal const string OpListShortcuts = "desktop_list_shortcuts";
    internal const string OpCreateShortcut = "desktop_create_shortcut";
    internal const string OpOrganizeFiles = "desktop_organize_files";
    internal const string OpMusicVolume = "desktop_music_volume";
    internal const string OpRecycleBin = "desktop_recycle_bin";
    internal const string OpWidgetDelete = "desktop_widget_delete";

    internal static bool IsDesktopOp(string normalizedOp) => normalizedOp switch
    {
        OpLayout or OpIcons or OpListShortcuts or OpCreateShortcut or
        OpOrganizeFiles or OpMusicVolume or OpRecycleBin or OpWidgetDelete => true,
        _ => false
    };

    /// <summary>Host-side entry point used by the agent bridge dispatch switch.</summary>
    internal static async Task<string> DispatchAsync(string normalizedOp, JsonElement root, WidgetManager? manager)
    {
        try
        {
            return normalizedOp switch
            {
                OpLayout => BuildLayoutJson(manager),
                OpIcons => ApplyDesktopIcons(root),
                OpListShortcuts => await Task.Run(() => BuildShortcutsJson(root)).ConfigureAwait(false),
                OpCreateShortcut => await Task.Run(() => CreateShortcut(root)).ConfigureAwait(false),
                OpOrganizeFiles => await OrganizeFilesAsync(root, manager).ConfigureAwait(false),
                OpMusicVolume => HandleMusicVolume(root),
                OpRecycleBin => await HandleRecycleBinAsync(root).ConfigureAwait(false),
                OpWidgetDelete => await DeleteWidgetAsync(root, manager).ConfigureAwait(false),
                _ => DeskBoxAgentBridgeServer.BuildErrorJson($"Unsupported operation '{normalizedOp}'.")
            };
        }
        catch (Exception ex)
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson(ex.Message);
        }
    }

    // ---------------------------------------------------------------- layout

    internal static string BuildLayoutJson(WidgetManager? manager)
    {
        if (manager is null)
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson("DeskBox WidgetManager is still initializing.");
        }

        IReadOnlyList<GlanceWidgetInstanceInfo> instances = manager.GetCustomWidgetInstances();
        var rows = new List<(GlanceWidgetInstanceInfo Instance, WidgetConfig? Config)>(instances.Count);
        foreach (GlanceWidgetInstanceInfo instance in instances)
        {
            rows.Add((instance, manager.ResolveCustomWidgetConfig(instance.Id, allowTemplateMetadataFallback: false)));
        }

        return DeskBoxAgentBridgeServer.BuildSuccessJson(writer =>
        {
            bool iconsHidden;
            try
            {
                iconsHidden = DesktopIconVisibilityService.IsHiddenByDeskBox;
            }
            catch
            {
                iconsHidden = false;
            }

            writer.WriteNumber("widgetCount", rows.Count);
            writer.WriteBoolean("desktopIconsHidden", iconsHidden);
            writer.WriteStartArray("widgets");
            foreach ((GlanceWidgetInstanceInfo instance, WidgetConfig? config) in rows)
            {
                writer.WriteStartObject();
                writer.WriteString("widgetId", instance.Id);
                writer.WriteString("name", string.IsNullOrWhiteSpace(config?.Name) ? instance.Name : config!.Name);
                writer.WriteBoolean("enabled", instance.IsEnabled);
                writer.WriteBoolean("visible", config is { IsVisible: true } and { IsDisabled: false });
                writer.WriteBoolean("collapsed", config?.IsCollapsed == true);
                writer.WriteNumber("x", config?.X ?? 0);
                writer.WriteNumber("y", config?.Y ?? 0);
                writer.WriteNumber("width", config?.Width ?? 0);
                writer.WriteNumber("height", config?.Height ?? 0);
                if (!string.IsNullOrWhiteSpace(config?.MappedFolderPath))
                {
                    writer.WriteString("mappedFolderPath", config!.MappedFolderPath!);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        });
    }

    // ----------------------------------------------------------- desktop icons

    internal static string ApplyDesktopIcons(JsonElement root)
    {
        bool hidden = ReadBool(root, "hidden");
        bool before;
        try
        {
            before = DesktopIconVisibilityService.IsHiddenByDeskBox;
        }
        catch (Exception ex)
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson($"Desktop icon state is unavailable: {ex.Message}");
        }

        bool after = before;
        if (before != hidden)
        {
            // Toggle is the only switch on the service: it flips the Explorer list view,
            // persists the preference and installs the process-exit restore hook.
            after = DesktopIconVisibilityService.Toggle();
        }

        bool applied = after == hidden;
        string? detail = applied
            ? null
            : "The Explorer desktop icon host is not available yet (the shell may still be rebuilding). Retry in a moment.";

        return DeskBoxAgentBridgeServer.BuildSuccessJson(writer =>
        {
            writer.WriteBoolean("hidden", after);
            writer.WriteBoolean("applied", applied);
            writer.WriteBoolean("changed", after != before);
            if (detail is not null)
            {
                writer.WriteString("detail", detail);
            }
        });
    }

    // --------------------------------------------------------------- shortcuts

    internal static string BuildShortcutsJson(JsonElement root)
    {
        bool includeTarget = !root.TryGetProperty("includeTarget", out JsonElement incEl) ||
                             incEl.ValueKind != JsonValueKind.False;

        var rows = new List<(string Path, string Name, string Kind, string? Target, string? Arguments, string? Icon, string? Error)>();
        foreach (string directory in EnumerateDesktopDirectories())
        {
            if (!Directory.Exists(directory))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(directory);
            }
            catch (Exception ex)
            {
                rows.Add((directory, Path.GetFileName(directory), "directory", null, null, null, ex.Message));
                continue;
            }

            foreach (string file in files)
            {
                string ext = Path.GetExtension(file);
                bool isLnk = string.Equals(ext, ".lnk", StringComparison.OrdinalIgnoreCase);
                bool isUrl = string.Equals(ext, ".url", StringComparison.OrdinalIgnoreCase);
                if (!isLnk && !isUrl)
                {
                    continue;
                }

                string name = Path.GetFileNameWithoutExtension(file);
                if (!includeTarget)
                {
                    rows.Add((file, name, isLnk ? "lnk" : "url", null, null, null, null));
                    continue;
                }

                if (isUrl)
                {
                    TryReadUrlShortcut(file, out string? urlTarget, out string? urlError);
                    rows.Add((file, name, "url", urlTarget, null, null, urlError));
                    continue;
                }

                ShortcutNativeCallResult read = ShortcutNativeBackend.ReadStoredRaw(file);
                if (read.Success)
                {
                    rows.Add((
                        file,
                        name,
                        "lnk",
                        read.Metadata!.TargetPath,
                        string.IsNullOrWhiteSpace(read.Metadata.Arguments) ? null : read.Metadata.Arguments,
                        string.IsNullOrWhiteSpace(read.Metadata.IconLocation) ? null : read.Metadata.IconLocation,
                        null));
                }
                else
                {
                    // PIDL / AppX targets have no IShellLink path; the shortcut is still real.
                    rows.Add((file, name, "lnk", null, null, null, read.Detail));
                }
            }
        }

        return DeskBoxAgentBridgeServer.BuildSuccessJson(writer =>
        {
            writer.WriteStartArray("shortcuts");
            foreach (var row in rows)
            {
                writer.WriteStartObject();
                writer.WriteString("name", row.Name);
                writer.WriteString("path", row.Path);
                writer.WriteString("kind", row.Kind);
                if (row.Target is not null)
                {
                    writer.WriteString("targetPath", row.Target);
                }

                if (row.Arguments is not null)
                {
                    writer.WriteString("arguments", row.Arguments);
                }

                if (row.Icon is not null)
                {
                    writer.WriteString("iconLocation", row.Icon);
                }

                if (row.Error is not null)
                {
                    writer.WriteString("targetError", row.Error);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteNumber("count", rows.Count);
        });
    }

    internal static string CreateShortcut(JsonElement root)
    {
        string name = ReadString(root, "name").Trim();
        string targetPath = ReadString(root, "targetPath").Trim();
        if (name.Length == 0)
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson("name is required.");
        }

        if (targetPath.Length == 0)
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson("targetPath is required.");
        }

        if (!Path.IsPathFullyQualified(targetPath))
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson("targetPath must be an absolute path.");
        }

        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            if (name.Contains(invalid))
            {
                return DeskBoxAgentBridgeServer.BuildErrorJson("name contains characters that are not allowed in a file name.");
            }
        }

        bool overwrite = ReadBool(root, "overwrite");
        string fileName = name
            .Replace(Path.DirectorySeparatorChar, '_')
            .Replace(Path.AltDirectorySeparatorChar, '_');
        if (!fileName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            fileName += ".lnk";
        }

        string desktopDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(desktopDirectory))
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson("The desktop folder could not be resolved for this user.");
        }

        string shortcutPath = Path.Combine(desktopDirectory, fileName);
        if (File.Exists(shortcutPath) && !overwrite)
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson(
                $"A shortcut named '{fileName}' already exists on the desktop. Pass overwrite=true to replace it.");
        }

        string workingDirectory = ReadString(root, "workingDirectory");
        if (workingDirectory.Length == 0)
        {
            try
            {
                workingDirectory = Path.GetDirectoryName(targetPath) ?? string.Empty;
            }
            catch
            {
                workingDirectory = string.Empty;
            }
        }

        var metadata = new ShortcutInfo(
            targetPath,
            ReadString(root, "description"),
            ReadString(root, "arguments"),
            workingDirectory,
            ReadString(root, "iconPath"),
            ReadInt(root, "iconIndex"));

        ShortcutNativeWriteCallResult write = ShortcutNativeBackend.WriteShortcut(shortcutPath, metadata);
        if (!write.Success)
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson($"Shortcut write failed: {write.Detail}");
        }

        return DeskBoxAgentBridgeServer.BuildSuccessJson(writer =>
        {
            writer.WriteString("shortcutPath", shortcutPath);
            writer.WriteString("name", Path.GetFileNameWithoutExtension(shortcutPath));
            writer.WriteString("targetPath", targetPath);
            writer.WriteBoolean("overwritten", overwrite);
        });
    }

    // ------------------------------------------------------------ organize files

    internal static async Task<string> OrganizeFilesAsync(JsonElement root, WidgetManager? manager)
    {
        if (!ReadBool(root, "confirm"))
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson(
                "deskbox_desktop_organize_files moves files out of their current location. Re-issue with confirm=true.");
        }

        if (manager is null)
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson("DeskBox WidgetManager is still initializing.");
        }

        string widgetId = ReadString(root, "targetWidgetId").Trim();
        if (widgetId.Length == 0)
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson("targetWidgetId is required.");
        }

        var sourcePaths = new List<string>();
        if (root.TryGetProperty("paths", out JsonElement pathsEl) && pathsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in pathsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    sourcePaths.Add(item.GetString()!.Trim());
                }
            }
        }

        if (sourcePaths.Count == 0)
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson("paths must contain at least one absolute file or folder path.");
        }

        WidgetConfig? config = manager.ResolveCustomWidgetConfig(widgetId, allowTemplateMetadataFallback: false);
        if (config is null)
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson($"Custom widget '{widgetId}' not found.");
        }

        string? destinationFolder = config.MappedFolderPath;
        if (string.IsNullOrWhiteSpace(destinationFolder))
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson(
                $"Widget '{config.Name}' has no mapped folder, so it cannot receive files. " +
                "Pick a file widget whose 'mappedFolderPath' is reported by deskbox_desktop_get_layout.");
        }

        (List<(string SourcePath, string DestinationPath)> moved, List<(string SourcePath, string Error)> failed) =
            await Task.Run(() => MoveIntoFolder(sourcePaths, destinationFolder!)).ConfigureAwait(false);

        if (moved.Count == 0)
        {
            var detail = new StringBuilder($"No item was moved into '{destinationFolder}'.");
            foreach ((string sourcePath, string error) in failed)
            {
                detail.Append(' ').Append(sourcePath).Append(": ").Append(error).Append(';');
            }

            return DeskBoxAgentBridgeServer.BuildErrorJson(detail.ToString());
        }

        return DeskBoxAgentBridgeServer.BuildSuccessJson(writer =>
        {
            writer.WriteString("targetWidgetId", config.Id);
            writer.WriteString("targetWidgetName", config.Name);
            writer.WriteString("destinationFolder", destinationFolder);
            writer.WriteNumber("requestedCount", sourcePaths.Count);
            writer.WriteNumber("movedCount", moved.Count);
            writer.WriteStartArray("moved");
            foreach ((string sourcePath, string destinationPath) in moved)
            {
                writer.WriteStartObject();
                writer.WriteString("sourcePath", sourcePath);
                writer.WriteString("destinationPath", destinationPath);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("failed");
            foreach ((string sourcePath, string error) in failed)
            {
                writer.WriteStartObject();
                writer.WriteString("sourcePath", sourcePath);
                writer.WriteString("error", error);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        });
    }

    /// <summary>
    /// Moves each source into <paramref name="destinationFolder"/>, keeping an existing destination
    /// entry by renaming the incoming one ("name (2).ext") instead of overwriting it. Runs on a
    /// worker thread; the widget's folder watchers pick the new items up from the file system.
    /// </summary>
    private static (List<(string SourcePath, string DestinationPath)> Moved, List<(string SourcePath, string Error)> Failed)
        MoveIntoFolder(IReadOnlyList<string> sourcePaths, string destinationFolder)
    {
        var moved = new List<(string SourcePath, string DestinationPath)>();
        var failed = new List<(string SourcePath, string Error)>();
        string destinationRoot = Path.GetFullPath(destinationFolder);
        try
        {
            Directory.CreateDirectory(destinationRoot);
        }
        catch (Exception ex)
        {
            failed.Add((destinationRoot, ex.Message));
            return (moved, failed);
        }

        foreach (string rawSource in sourcePaths)
        {
            try
            {
                string source = Path.GetFullPath(rawSource);
                bool isDirectory = Directory.Exists(source);
                if (!isDirectory && !File.Exists(source))
                {
                    failed.Add((rawSource, "Source path was not found."));
                    continue;
                }

                if (IsSameOrInside(source, destinationRoot) || IsSameOrInside(destinationRoot, source))
                {
                    failed.Add((rawSource, "Source is already inside the destination folder, or the destination is inside the source."));
                    continue;
                }

                string destination = ResolveUniqueDestinationPath(source, destinationRoot, isDirectory);
                if (isDirectory)
                {
                    Directory.Move(source, destination);
                }
                else
                {
                    File.Move(source, destination);
                }

                moved.Add((source, destination));
            }
            catch (Exception ex)
            {
                failed.Add((rawSource, ex.Message));
            }
        }

        return (moved, failed);
    }

    private static bool IsSameOrInside(string candidatePath, string folderPath)
    {
        string normalizedCandidate = candidatePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalizedFolder = folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (normalizedCandidate.Length == 0 || normalizedFolder.Length == 0)
        {
            return false;
        }

        if (string.Equals(normalizedCandidate, normalizedFolder, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return normalizedCandidate.StartsWith(
            normalizedFolder + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveUniqueDestinationPath(string sourcePath, string destinationFolder, bool isDirectory)
    {
        string name = Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string candidate = Path.Combine(destinationFolder, name);
        if (!File.Exists(candidate) && !Directory.Exists(candidate))
        {
            return candidate;
        }

        string stem = isDirectory ? name : Path.GetFileNameWithoutExtension(name);
        string extension = isDirectory ? string.Empty : Path.GetExtension(name);
        for (int index = 2; index < 10_000; index++)
        {
            candidate = Path.Combine(destinationFolder, $"{stem} ({index}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new IOException($"No free destination name for '{name}'.");
    }

    // ----------------------------------------------------------- music volume

    internal static string HandleMusicVolume(JsonElement root)
    {
        double? requestedPercent = ReadNullableDouble(root, "volume");
        if (requestedPercent is { } raw && (!double.IsFinite(raw) || raw < 0 || raw > 100))
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson("volume must be a number between 0 and 100.");
        }

        string appId = ReadString(root, "appUserModelId").Trim();
        string appName = ReadString(root, "appName").Trim();
        bool sessionScoped = appId.Length > 0 || appName.Length > 0;

        MusicVolumeNativeCallResult result;
        if (requestedPercent is { } percent)
        {
            double normalized = Math.Clamp(percent, 0, 100) / 100.0;
            result = sessionScoped
                ? MusicVolumeNativeBackend.SetSessionVolume(appId, appName, normalized)
                : MusicVolumeNativeBackend.SetSystemVolume(normalized);
        }
        else
        {
            result = sessionScoped
                ? MusicVolumeNativeBackend.GetSnapshot(appId, appName)
                : MusicVolumeNativeBackend.GetSystemVolume();
        }

        if (!result.Success)
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson($"Media volume operation failed: {result.Detail}");
        }

        return DeskBoxAgentBridgeServer.BuildSuccessJson(writer =>
        {
            writer.WriteBoolean("sessionScoped", sessionScoped);
            writer.WriteNumber("systemVolumePercent", Math.Round(result.SystemVolume * 100.0, 1));
            if (result.HasSessionVolume)
            {
                writer.WriteNumber("sessionVolumePercent", Math.Round(result.SessionVolume * 100.0, 1));
            }

            if (requestedPercent is { } applied)
            {
                writer.WriteNumber("requestedVolumePercent", Math.Round(applied, 1));
                writer.WriteBoolean("applied", true);
            }
            else
            {
                writer.WriteBoolean("applied", false);
            }
        });
    }

    // ------------------------------------------------------------- recycle bin

    internal static async Task<string> HandleRecycleBinAsync(JsonElement root)
    {
        string action = ReadString(root, "action").Trim().ToLowerInvariant();
        switch (action)
        {
            case "list":
            {
                bool queried = ShellRecycleBinInterop.TryQueryTotalItemCount(out long totalItems);
                if (!queried)
                {
                    return DeskBoxAgentBridgeServer.BuildErrorJson("The Recycle Bin could not be queried.");
                }

                return DeskBoxAgentBridgeServer.BuildSuccessJson(writer =>
                {
                    writer.WriteNumber("itemCount", totalItems);
                    writer.WriteBoolean("hasItems", totalItems > 0);
                    // The frozen native ABI (2) only exposes per-item restore by
                    // (originalParent, originalName); there is no C# enumerator for bin
                    // entries, so 'list' reports aggregate counts instead of a silent
                    // empty array pretending the bin is empty.
                    writer.WriteString("enumeratedItems", "unavailable");
                    writer.WriteString(
                        "detail",
                        "The DeskBox native ABI does not expose Recycle Bin item enumeration; item counts are reported instead.");
                });
            }

            case "restore":
            {
                if (!ReadBool(root, "confirm"))
                {
                    return DeskBoxAgentBridgeServer.BuildErrorJson(
                        "action='restore' moves items back onto the file system. Re-issue with confirm=true.");
                }

                var items = new List<(string ParentDirectory, string ItemName)>();
                var rejected = new List<string>();
                if (root.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in itemsEl.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        string originalPath = (item.GetString() ?? string.Empty).Trim();
                        if (originalPath.Length == 0)
                        {
                            continue;
                        }

                        string? parent = Path.GetDirectoryName(originalPath);
                        string name = Path.GetFileName(originalPath);
                        if (string.IsNullOrWhiteSpace(parent) ||
                            name.Length == 0 ||
                            !Path.IsPathFullyQualified(originalPath))
                        {
                            rejected.Add(originalPath);
                            continue;
                        }

                        items.Add((parent, name));
                    }
                }

                if (items.Count == 0)
                {
                    return DeskBoxAgentBridgeServer.BuildErrorJson(
                        rejected.Count > 0
                            ? $"No restorable item: {string.Join(", ", rejected)} must be original absolute paths."
                            : "items must list the original absolute paths of the deleted entries.");
                }

                string culture = LocalizationService.ResolvePersistedOrAmbientCultureName();
                int restored = await CustomWidgetRecycleBinService.Shared
                    .RestoreBatchAsync(items, culture)
                    .ConfigureAwait(false);

                if (restored == 0)
                {
                    return DeskBoxAgentBridgeServer.BuildErrorJson(
                        "No item was restored. The Recycle Bin no longer contains those original paths.");
                }

                return DeskBoxAgentBridgeServer.BuildSuccessJson(writer =>
                {
                    writer.WriteNumber("requestedCount", items.Count);
                    writer.WriteNumber("restoredCount", restored);
                    writer.WriteStartArray("rejected");
                    foreach (string value in rejected)
                    {
                        writer.WriteStringValue(value);
                    }

                    writer.WriteEndArray();
                });
            }

            case "empty":
            {
                if (!ReadBool(root, "confirm"))
                {
                    return DeskBoxAgentBridgeServer.BuildErrorJson(
                        "action='empty' permanently deletes every Recycle Bin item. Re-issue with confirm=true.");
                }

                ShellRecycleBinInterop.TryQueryTotalItemCount(out long itemCountBefore);
                bool emptied = await CustomWidgetRecycleBinService.Shared
                    .EmptyAllBinsConfirmedAsync(IntPtr.Zero)
                    .ConfigureAwait(false);
                if (!emptied)
                {
                    return DeskBoxAgentBridgeServer.BuildErrorJson("The Recycle Bin could not be emptied.");
                }

                return DeskBoxAgentBridgeServer.BuildSuccessJson(writer =>
                {
                    writer.WriteBoolean("emptied", true);
                    writer.WriteNumber("itemCountBefore", itemCountBefore);
                });
            }

            default:
                return DeskBoxAgentBridgeServer.BuildErrorJson("action must be one of: list, restore, empty.");
        }
    }

    // ----------------------------------------------------------- widget delete

    internal static async Task<string> DeleteWidgetAsync(JsonElement root, WidgetManager? manager)
    {
        if (!ReadBool(root, "confirm"))
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson(
                "deskbox_desktop_widget_delete removes the widget from the desktop. Re-issue with confirm=true.");
        }

        if (manager is null)
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson("DeskBox WidgetManager is still initializing.");
        }

        string widgetId = ReadString(root, "widgetId").Trim();
        if (widgetId.Length == 0)
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson("widgetId is required.");
        }

        WidgetConfig? config = manager.ResolveCustomWidgetConfig(widgetId, allowTemplateMetadataFallback: false);
        if (config is null)
        {
            return DeskBoxAgentBridgeServer.BuildErrorJson($"Custom widget '{widgetId}' not found.");
        }

        string deletedId = config.Id;
        string deletedName = config.Name;
        // RemoveWidgetOnly: the widget window goes away, the managed folder and the files
        // inside it stay on disk (no data loss behind an agent tool).
        await manager.RemoveCustomWidgetAsync(deletedId).ConfigureAwait(false);

        return DeskBoxAgentBridgeServer.BuildSuccessJson(writer =>
        {
            writer.WriteString("deletedWidgetId", deletedId);
            writer.WriteString("deletedWidgetName", deletedName);
            writer.WriteBoolean("folderPreserved", true);
        });
    }

    // ------------------------------------------------------------------ helpers

    private static IReadOnlyList<string> EnumerateDesktopDirectories()
    {
        var directories = new List<string>(2);
        try
        {
            string userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrWhiteSpace(userDesktop))
            {
                directories.Add(userDesktop);
            }
        }
        catch
        {
        }

        try
        {
            string commonDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            if (!string.IsNullOrWhiteSpace(commonDesktop) &&
                !directories.Contains(commonDesktop, StringComparer.OrdinalIgnoreCase))
            {
                directories.Add(commonDesktop);
            }
        }
        catch
        {
        }

        return directories;
    }

    private static void TryReadUrlShortcut(string path, out string? target, out string? error)
    {
        target = null;
        error = null;
        try
        {
            foreach (string line in File.ReadLines(path, Encoding.UTF8))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                if (line[..eq].Trim().Equals("URL", StringComparison.OrdinalIgnoreCase))
                {
                    target = line[(eq + 1)..].Trim();
                    return;
                }
            }

            error = "The .url shortcut has no URL= entry.";
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
    }

    private static string ReadString(JsonElement root, string propertyName) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty(propertyName, out JsonElement el) &&
        el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;

    private static bool ReadBool(JsonElement root, string propertyName) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty(propertyName, out JsonElement el) &&
        el.ValueKind == JsonValueKind.True;

    private static int ReadInt(JsonElement root, string propertyName) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty(propertyName, out JsonElement el) &&
        el.ValueKind == JsonValueKind.Number &&
        el.TryGetInt32(out int value)
            ? value
            : 0;

    private static double? ReadNullableDouble(JsonElement root, string propertyName)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(propertyName, out JsonElement el) ||
            el.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        return el.TryGetDouble(out double value) ? value : null;
    }
}
