using System;
using System.Collections.Generic;
using System.Linq;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Ui;

internal sealed record SearchHit(LauncherItem Item, string Detail, int Score, long Count, DateTimeOffset LastUsed)
{
    public string Glyph => Item.FallbackGlyph;
}

internal sealed partial class DockController
{
    public bool HasMissing => VisibleCards().Values.Any(c => c.App.IsMissing);

    public SearchHit[] Search(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var query = new PinyinSearch.Query(text);
        var results = new List<SearchHit>();
        foreach (var card in VisibleCards().Values)
        {
            var score = card.Score(query);
            if (score == 0) continue;
            var key = card.App.Key;
            _state.Usage.TryGetValue(key, out var usage);
            var parts = new List<string>();
            if (card.App.IsMissing) parts.Add("目标不可用");
            if (card.IsPinned) parts.Add("已固定");
            if (FolderOf(key) is { } folder) parts.Add(folder.Name);
            parts.AddRange(_state.Tabs.Where(tab => tab.AppKeys.Contains(key)).Select(tab => tab.Name));
            if (card.App.Kind == EntryKind.SystemPlace) parts.Add("Windows 系统");
            else if (card.App.Kind != EntryKind.Application) parts.Add(card.App.LaunchPath);
            else if (card.Name != card.App.Name) parts.Add(card.App.Name);
            if (parts.Count == 0) parts.Add(card.App.IsDesktop ? "桌面" : card.App.IsManual ? "收藏" : "应用库");
            results.Add(new(card, string.Join("  ·  ", parts), card.App.IsMissing ? -1 : score,
                usage?.Count ?? 0, usage?.LastUsed ?? DateTimeOffset.MinValue));
        }

        // A folder is a result only when its own name matches. Its members are always launchable directly.
        foreach (var folder in Cards(LauncherScope.All, null, "").OfType<FolderCard>())
        {
            var score = query.Score(folder.Name, null, null);
            if (score > 0) results.Add(new(folder, $"文件夹  ·  {folder.Apps.Length} 个项目", score - 3, 0, default));
        }

        return results.OrderByDescending(hit => hit.Score)
            .ThenByDescending(hit => hit.Count).ThenByDescending(hit => hit.LastUsed)
            .ThenBy(hit => hit.Item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}
