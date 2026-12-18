using System;
using System.Collections.Generic;
using System.Linq;

namespace DesktopOrganizer.Core;

internal sealed partial record DockState
{
    public DockState RemapKeys(IReadOnlyDictionary<string, string> aliases)
    {
        if (aliases.Count == 0) return this;
        var active = RemapCurrent(aliases);
        Workspace[]? profiles = null;
        for (var i = 0; i < OtherWorkspaces.Length; i++)
        {
            var source = Apply(OtherWorkspaces[i]);
            var migrated = source.RemapCurrent(aliases);
            if (ReferenceEquals(source, migrated)) continue;
            profiles ??= (Workspace[])OtherWorkspaces.Clone();
            profiles[i] = migrated.Snapshot();
        }
        return profiles is null ? active : active with { OtherWorkspaces = profiles };
    }

    private DockState RemapCurrent(IReadOnlyDictionary<string, string> aliases)
    {
        if (!Pinned.Concat(LayoutOrder).Concat(HiddenApps).Concat(Usage.Keys).Concat(Preferences.Keys)
            .Concat(Tabs.SelectMany(tab => tab.AppKeys)).Concat(Folders.SelectMany(folder => folder.AppKeys)).Any(aliases.ContainsKey))
            return this;

        string Key(string old) => aliases.GetValueOrDefault(old, old);
        string[] Remap(string[] keys) => keys.Select(Key).Distinct(StringComparer.Ordinal).ToArray();
        var usage = new Dictionary<string, AppUsage>(StringComparer.Ordinal);
        foreach (var (old, entry) in Usage)
        {
            var key = Key(old);
            if (usage.TryGetValue(key, out var existing))
                usage[key] = new(existing.Count + Math.Min(long.MaxValue - existing.Count, entry.Count),
                    existing.LastUsed > entry.LastUsed ? existing.LastUsed : entry.LastUsed);
            else
                usage.Add(key, entry);
        }

        var preferences = new Dictionary<string, AppPreference>(StringComparer.Ordinal);
        foreach (var (old, entry) in Preferences.OrderBy(pair => aliases.ContainsKey(pair.Key)))
        {
            var key = Key(old);
            preferences[key] = preferences.TryGetValue(key, out var preferred)
                ? new(preferred.Alias ?? entry.Alias, preferred.Script ?? entry.Script) : entry;
        }

        var assigned = new HashSet<string>(StringComparer.Ordinal);
        var folders = Folders.Select(folder => folder with { AppKeys = folder.AppKeys.Select(Key).Where(assigned.Add).ToArray() })
            .Where(folder => folder.AppKeys.Length > 0).ToArray();
        var folderKeys = folders.Select(folder => $"folder:{folder.Id:N}").ToHashSet(StringComparer.Ordinal);
        return this with
        {
            Pinned = Remap(Pinned), HiddenApps = Remap(HiddenApps),
            LayoutOrder = Remap(LayoutOrder).Where(key => !key.StartsWith("folder:", StringComparison.Ordinal) || folderKeys.Contains(key)).ToArray(),
            Usage = usage, Preferences = preferences,
            Tabs = Tabs.Select(tab => tab with { AppKeys = Remap(tab.AppKeys) }).ToArray(),
            Folders = folders
        };
    }
}
