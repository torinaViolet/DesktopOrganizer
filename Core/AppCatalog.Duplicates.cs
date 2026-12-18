using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace DesktopOrganizer.Core;

internal static partial class AppCatalog
{
    private static string? BestShortcut(object item)
    {
        try
        {
            if (((dynamic)item).ExtendedProperty("System.AppUserModel.BestShortcut") is not byte[] { Length: >= 2 } pidl)
                return null;
            const uint fileSystemPath = 0x80058000;
            if (SHGetNameFromIDList(pidl, fileSystemPath, out var name) < 0)
                return null;
            try { return Marshal.PtrToStringUni(name); }
            finally { Marshal.FreeCoTaskMem(name); }
        }
        catch (Exception ex) when (IsComFailure(ex)) { return null; }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetNameFromIDList(byte[] pidl, uint format, out IntPtr name);

    private static void MergeInstallations(Dictionary<string, CatalogApp> apps, Dictionary<string, string> aliases)
    {
        // Inspect version resources only for automatic entries that already share a display name and filename.
        var candidates = apps.Values.Where(app => !app.IsManual && app.Executable is { Arguments.Length: 0 })
            .ToLookup(app => (app.Name.Trim().ToUpperInvariant(), Path.GetFileName(app.Executable!.Path).ToUpperInvariant()));
        foreach (var group in candidates.Where(group => group.Count() > 1))
        {
            var products = group.Select(app => (App: app, Product: ReadProduct(app.Executable!.Path)))
                .Where(item => item.Product is not null)
                .GroupBy(item => (item.Product!.CompanyName!.Trim().ToUpperInvariant(), item.Product.ProductName!.Trim().ToUpperInvariant()));
            foreach (var product in products)
            {
                var versions = product.OrderByDescending(item => new Version(item.Product!.ProductMajorPart, item.Product.ProductMinorPart,
                        item.Product.ProductBuildPart, item.Product.ProductPrivatePart))
                    .ThenByDescending(item => item.App.IsDesktop).ThenBy(item => item.App.Key, StringComparer.Ordinal).ToArray();
                var preferred = versions[0].App;
                foreach (var (older, _) in versions.Skip(1))
                {
                    apps.Remove(older.Key);
                    aliases[older.Key] = preferred.Key;
                    if (older.IsDesktop)
                        apps[preferred.Key] = preferred with { IsDesktop = true };
                }
            }
        }
        // A shortcut alias may originally have pointed to an older installation.
        foreach (var key in aliases.Keys.ToArray())
        {
            if (apps.ContainsKey(key))
                aliases.Remove(key);
            else if (aliases.TryGetValue(aliases[key], out var canonical) && apps.ContainsKey(canonical))
                aliases[key] = canonical;
        }
    }

    private static FileVersionInfo? ReadProduct(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return string.IsNullOrWhiteSpace(info.CompanyName) || string.IsNullOrWhiteSpace(info.ProductName) ? null : info;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return null; }
    }
}
