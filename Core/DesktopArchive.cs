using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DesktopOrganizer.Core;

// A plan describes one set of paths. Never recalculate names after the user reviewed them.
internal sealed record ArchiveMove(CatalogApp Item, string Destination, Guid FavoriteId, DateTime Created)
{
    public string Source => Item.LaunchPath;
    public string Name => Path.GetFileName(Source);
    public bool DirectoryItem => Item.Kind == EntryKind.Directory;
    public string ResultName => Path.GetFileName(Destination);
    public bool Renamed => !string.Equals(Name, ResultName, StringComparison.OrdinalIgnoreCase);
    public ManualApp Favorite => new(FavoriteId,
        Item.Kind == EntryKind.Application ? Path.GetFileNameWithoutExtension(ResultName) : ResultName,
        Destination, Kind: Item.Kind);
}

internal static class DesktopArchive
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    public static bool Inside(string path, string parent)
    {
        var relative = Path.GetRelativePath(parent, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(@"..\", StringComparison.Ordinal);
    }

    public static ArchiveMove[] Plan(string desktop, CatalogApp[] items, string destination, bool categorize)
    {
        if (!Path.IsPathFullyQualified(destination) || !Directory.Exists(desktop) || items.Length == 0)
            throw new IOException("请选择可用的收纳目录。");
        destination = Path.GetFullPath(destination);
        if (Inside(destination, desktop)) throw new IOException("请在桌面以外选择收纳目录。");
        var reserved = new HashSet<string>(Paths);
        var sources = new HashSet<string>(Paths);
        var plan = new List<ArchiveMove>();
        foreach (var item in items)
        {
            var source = item.LaunchPath;
            if (!item.IsDesktopFile || !Paths.Equals(Path.GetDirectoryName(Path.GetFullPath(source)), Path.TrimEndingDirectorySeparator(desktop))
                || !sources.Add(source)) throw new IOException("只能归档当前个人桌面上的项目。");
            var folder = item.Kind == EntryKind.Directory;
            var time = Inspect(source, folder);
            var directory = categorize ? Path.Combine(destination, DesktopFiles.Category(item)) : destination;
            if (File.Exists(directory)) throw new IOException($"目标目录与文件同名。{directory}");
            var name = Path.GetFileName(source);
            var extension = folder ? "" : Path.GetExtension(name);
            var result = Path.Combine(directory, name);
            for (var i = 2; Path.Exists(result) || !reserved.Add(result); i++)
                result = Path.Combine(directory, $"{name[..^extension.Length]} ({i}){extension}");
            if (folder && !Paths.Equals(Path.GetPathRoot(source), Path.GetPathRoot(result)))
                throw new IOException($"文件夹「{name}」请归档到同一磁盘。");
            plan.Add(new(item, result, item.ManualId ?? Guid.NewGuid(), time));
        }
        return plan.ToArray();
    }

    private static DateTime Inspect(string path, bool folder)
    {
        var flags = File.GetAttributes(path);
        if (flags.HasFlag(FileAttributes.Directory) != folder ||
            (flags & (FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden)) != 0)
            throw new IOException($"无法移动链接、隐藏项或已变化的项目「{Path.GetFileName(path)}」。");
        return File.GetCreationTimeUtc(path);
    }

    // The caller commits the new shortcuts only after all disk operations have succeeded.
    public static ArchiveMove[] Apply(ArchiveMove[] moves, bool undo, Func<bool> commit)
    {
        var transfers = moves.Select(m => (Move: m, From: undo ? m.Destination : m.Source,
            To: undo ? m.Source : m.Destination)).ToArray();
        foreach (var (move, from, to) in transfers)
        {
            if (Path.Exists(to)) throw new IOException($"已存在同名项目，未覆盖。{to}");
            if (Inspect(from, move.DirectoryItem) != move.Created)
                throw new IOException($"文件已更换，未移动。{from}");
        }
        var done = new Stack<(string From, string To, bool Folder)>();
        var result = new List<ArchiveMove>();
        try
        {
            foreach (var (move, from, to) in transfers)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                Transfer(from, to, move.DirectoryItem);
                done.Push((from, to, move.DirectoryItem));
                result.Add(move with { Created = File.GetCreationTimeUtc(to) });
            }
            if (!commit()) throw new IOException("无法保存收藏和布局。");
        }
        catch (Exception failure)
        {
            var remaining = new List<string>();
            foreach (var (from, to, folder) in done)
            {
                try { Transfer(to, from, folder); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { remaining.Add(to); }
            }
            if (remaining.Count > 0)
                throw new IOException($"部分项目无法移回，请检查以下位置。\n{string.Join("\n", remaining)}", failure);
            throw;
        }
        return result.ToArray();
    }

    private static void Transfer(string from, string to, bool folder)
    {
        if (folder) Directory.Move(from, to);
        else File.Move(from, to, overwrite: false);
    }

    public static DockState UpdateState(DockState state, ArchiveMove[] moves, bool undo)
    {
        var manual = state.Manual.ToDictionary(m => m.Id);
        var aliases = new Dictionary<string, string>();
        foreach (var move in moves)
        {
            var saved = move.Favorite;
            var oldKey = move.Item.Key;
            var newKey = AppCatalog.ManualKey(saved);
            var from = undo ? move.Destination : move.Source;
            var to = undo ? move.Source : move.Destination;
            if (manual.Values.Any(m => m.Kind != EntryKind.Website && m.Id != saved.Id && (Paths.Equals(m.SourcePath, to)
                || Paths.Equals(m.SourcePath, from))))
                throw new IOException($"该位置已关联其他收藏，请先检查。{to}");
            if (move.DirectoryItem)
            {
                // Keep references to individual documents saved inside a moved directory.
                foreach (var child in manual.Values.Where(m => m.Id != saved.Id && m.Kind != EntryKind.Website
                    && Inside(m.SourcePath, from)).ToArray())
                {
                    if (child.Kind == EntryKind.Application)
                        throw new IOException($"「{move.Name}」中有已收藏的应用，请先单独处理。");
                    manual[child.Id] = child with { SourcePath = Path.Combine(to, Path.GetRelativePath(from, child.SourcePath)) };
                }
            }
            if (undo && move.Item.ManualId is null) manual.Remove(saved.Id);
            else manual[saved.Id] = undo ? saved with { SourcePath = move.Source, Name = move.Item.Name } : saved;
            if (oldKey != newKey) aliases[undo ? newKey : oldKey] = undo ? oldKey : newKey;
        }
        return (state with { Manual = manual.Values.ToArray() }).RemapKeys(aliases);
    }
}
