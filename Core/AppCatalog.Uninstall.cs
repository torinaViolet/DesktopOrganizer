using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace DesktopOrganizer.Core;

internal static partial class AppCatalog
{
    internal static UninstallIndex ReadUninstallIndex()
    {
        var index = new UninstallIndex();
        const string branch = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(branch);
                if (uninstall == null) continue;
                foreach (var key in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var entry = uninstall.OpenSubKey(key);
                        if (entry?.GetValue("DisplayName") is not string name || string.IsNullOrWhiteSpace(name)
                            || entry.GetValue("SystemComponent")?.ToString() == "1" || entry.GetValue("NoRemove")?.ToString() == "1"
                            || entry.GetValue("ParentKeyName") is string { Length: > 0 }
                            || entry.GetValue("UninstallString") is not string { Length: > 0 } line) continue;

                        var directory = NormalizeDirectory(entry.GetValue("InstallLocation") as string);
                        var icon = ParseIconExecutable(entry.GetValue("DisplayIcon") as string);
                        var command = UninstallCommand.Parse(line, key);
                        if (command != null && (!File.Exists(command.FileName)
                            || string.Equals(line.Trim(), (entry.GetValue("QuietUninstallString") as string)?.Trim(), StringComparison.OrdinalIgnoreCase)))
                            command = null;
                        index.Add(new(name.Trim(), entry.GetValue("DisplayVersion") as string,
                            entry.GetValue("Publisher") as string, command), directory, icon);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
        }
        return index;
    }

    internal sealed class UninstallIndex
    {
        private sealed record Entry(UninstallOption Option, string NormalizedName, string? Directory, string? Icon)
        {
            internal string? CommandDirectory { get; } = Option.Command is { Installer: false } cmd
                ? Path.GetDirectoryName(cmd.FileName) : null;
        }
        private readonly HashSet<Entry> _entries = [];

        // A new registration can make an existing match ambiguous. Reuse scores only
        // when the entire set of normalized candidates and commands still matches.
        internal string Fingerprint() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(_entries)));

        internal void Add(UninstallOption option, string? directory, string? icon)
        {
            _entries.Add(new(option, NormalizeAppName(option.Name), directory, icon));
        }

        internal UninstallOption? Find(string name, ExecutableTarget? target)
        {
            var normalized = NormalizeAppName(name);
            var targetDirectory = Path.GetDirectoryName(target?.Path);
            var best = 0;
            UninstallOption? winner = null;
            var ambiguous = false;
            foreach (var entry in _entries)
            {
                var named = normalized.Length >= 2 && normalized.Equals(entry.NormalizedName, StringComparison.OrdinalIgnoreCase);
                var score = named ? 1 : 0;
                if (target != null)
                {
                    var byIcon = target.Path.Equals(entry.Icon, StringComparison.OrdinalIgnoreCase);
                    var inDirectory = entry.Directory != null && Under(target.Path, entry.Directory);
                    var sameDirectory = entry.CommandDirectory != null
                        && string.Equals(entry.CommandDirectory, targetDirectory, StringComparison.OrdinalIgnoreCase);
                    // A suite may install several programs in one folder. A folder or label on its
                    // own is a hint for the fallback UI, never permission to run its command.
                    if (byIcon && (named || string.IsNullOrWhiteSpace(target.Arguments))) score = 4;
                    else if (named && (inDirectory || (entry.Directory == null && sameDirectory))) score = 3;
                    else if (byIcon || inDirectory) score = 1;
                    if (score > 1 && entry.Option.Command is { Installer: false } removal && !sameDirectory)
                    {
                        var commandDir = NormalizeDirectory(Path.GetDirectoryName(removal.FileName));
                        var programDir = NormalizeDirectory(Path.GetDirectoryName(target.Path));
                        if (!(inDirectory && Under(removal.FileName, entry.Directory!))
                            && !(commandDir != null && Under(target.Path, commandDir))
                            && !(programDir != null && Under(removal.FileName, programDir)))
                            score = 1;
                    }
                }
                if (score == 0 || score < best) continue;
                if (score == best)
                {
                    if (winner != entry.Option) ambiguous = true;
                    continue;
                }
                best = score;
                winner = entry.Option;
                ambiguous = false;
            }
            if (winner == null) return null;
            if (ambiguous || best < 3) return new(name);
            return winner;
        }

        private static bool Under(string path, string directory) =>
            path.Length > directory.Length && path[directory.Length] == Path.DirectorySeparatorChar
                && path.StartsWith(directory, StringComparison.OrdinalIgnoreCase);
    }

    // Only offer the actual Shell verb on a verified package. In particular, an exclamation
    // mark in a Win32 app ID or a translated display name is not a package identity.
    private static UninstallOption? PackageOption(object item, string id, string name)
    {
        try
        {
            return IsPackage(item, id) && FindPackageVerb(item, invoke: false) ? new(name, PackageId: id) : null;
        }
        catch (Exception ex) when (IsComFailure(ex)) { return null; }
    }

    private static bool IsPackage(object item, string id) =>
        ((dynamic)item).ExtendedProperty("System.AppUserModel.PackageFamilyName") is string { Length: > 0 } family
        && id.StartsWith(family + "!", StringComparison.OrdinalIgnoreCase);

    private static bool FindPackageVerb(object item, bool invoke)
    {
        object? verbs = null;
        try
        {
            verbs = ((dynamic)item).Verbs();
            if (verbs == null) return false;
            int count = ((dynamic)verbs).Count;
            for (var i = 0; i < count; i++)
            {
                object? verb = null;
                try
                {
                    verb = ((dynamic)verbs).Item(i);
                    if (verb == null || ((dynamic)verb).Name is not string title) continue;
                    var label = title.Replace("(&U)", "", StringComparison.OrdinalIgnoreCase).Replace("&", "").Trim().TrimEnd('.', '…');
                    if (label != "卸载" && !label.Equals("Uninstall", StringComparison.OrdinalIgnoreCase)) continue;
                    if (invoke) ((dynamic)verb).DoIt();
                    return true;
                }
                finally { ReleaseCom(verb); }
            }
            return false;
        }
        finally { ReleaseCom(verbs); }
    }

    internal static bool StillRegistered(CatalogApp app, UninstallOption option, UninstallIndex index) =>
        app is { Kind: EntryKind.Application, IsMissing: false } && app.Uninstall == option && option.Command != null
        && index.Find(app.Name, app.Executable) == option;

    internal static ProcessStartInfo PrepareUninstall(CatalogApp app, UninstallOption option, UninstallIndex index)
    {
        if (!StillRegistered(app, option, index) || !File.Exists(app.Executable?.Path)
            || option.Command is not { } command || !File.Exists(command.FileName))
            throw new InvalidOperationException("应用的安装信息已变更，请刷新应用列表后重试。");
        return command.StartInfo();
    }

    // Called on a Shell STA only after a user confirms the displayed product and destination.
    internal static Process? StartUninstall(CatalogApp app, UninstallOption option)
    {
        const string changed = "应用的安装信息已变更，请刷新应用列表后重试。";
        if (app.Uninstall != option || app.Kind != EntryKind.Application || app.IsMissing)
            throw new InvalidOperationException(changed);
        if (option.Command != null)
            return Process.Start(PrepareUninstall(app, option, ReadUninstallIndex()));
        if (option.PackageId is not { } id || id != app.ShellId || !IsPackagedUninstallable(id))
            throw new InvalidOperationException(changed);

        object? shell = null, folder = null, item = null;
        try
        {
            shell = CreateCom("Shell.Application") ?? throw new InvalidOperationException("Windows 应用库不可用。");
            folder = ((dynamic)shell).NameSpace("shell:AppsFolder");
            if (folder == null) throw new InvalidOperationException(changed);
            item = ((dynamic)folder).ParseName(id);
            if (item == null || !string.Equals((string)((dynamic)item).Path, id, StringComparison.OrdinalIgnoreCase)
                || !IsPackage(item, id) || !FindPackageVerb(item, invoke: true))
                throw new InvalidOperationException(changed);
            return null;
        }
        catch (Exception ex) when (IsComFailure(ex)) { throw new InvalidOperationException("无法调用此应用的系统卸载操作。", ex); }
        finally
        {
            ReleaseCom(item);
            ReleaseCom(folder);
            ReleaseCom(shell);
        }
    }
}
