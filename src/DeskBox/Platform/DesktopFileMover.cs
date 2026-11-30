using System;
using System.Collections.Generic;
using System.IO;

namespace DeskBox.Platform;

/// <summary>
/// 桌面收纳用的"移动到文件夹"机制包装。
///
/// ⚠️ 为什么这几个方法必须待在 <c>DeskBox.Platform</c>（不能留在 DesktopTools 里）：
/// <c>ModuleBoundaryContractTests.DestructiveFileOperations_StayInsideOwnedDomains</c>
/// 只允许 <c>File|Directory.Move/Delete/Copy/Replace</c> 出现在
/// <c>DeskBox.FileSafety</c> / <c>DeskBox.Core.Persistence</c> / <c>DeskBox.Platform</c>
/// 三个命名空间里，其余一律算违规（且违规清单是只能缩不能涨的 ratchet）。
/// 护栏自己的提示语就是 "Route new file mutation through the file-safety kernel"。
///
/// 语义保证（与调用方 <c>deskbox_desktop_organize_files</c> 的契约一致）：
///   · **不覆盖**：目标重名时把来者改名成 "name (2).ext" / "name (2)"；
///   · **不搬自己**：源与目标相同、或互为父子目录时直接判失败；
///   · **逐条兜底**：单条失败只记进 Failed，不影响其余条目。
/// </summary>
internal static class DesktopFileMover
{
    /// <summary>
    /// 把每个源移动到 <paramref name="destinationFolder"/>。已存在的同名项不覆盖，
    /// 而是把来者改名成 <c>name (2).ext</c>。返回成功与失败两栏，供调用方汇总报给模型。
    /// </summary>
    internal static (List<(string SourcePath, string DestinationPath)> Moved, List<(string SourcePath, string Error)> Failed)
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
}