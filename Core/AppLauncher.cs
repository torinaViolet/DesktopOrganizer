using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopOrganizer.Core;

internal sealed record ScriptResult(bool Success, string Details, IReadOnlyDictionary<string, string?>? Environment = null);

internal static class AppLauncher
{
    private const int ErrorElevationRequired = 740;

    public static Task LaunchAsync(CatalogApp app, IReadOnlyDictionary<string, string?>? environment = null) =>
        AppCatalog.OnShellThread(() =>
        {
            if (app.Kind == EntryKind.SystemPlace)
                WindowsApps.OpenSystemPlace(app.Key);
            else if (app.Kind == EntryKind.Website)
            {
                if (!DockStore.IsWebAddress(app.LaunchPath)) throw new InvalidOperationException("网址无效。");
                using var browser = Process.Start(new ProcessStartInfo(app.LaunchPath) { UseShellExecute = true });
            }
            else if (app.Kind == EntryKind.Directory)
            {
                if (!Directory.Exists(app.LaunchPath)) throw new DirectoryNotFoundException("文件夹已移动或不可用。");
                WindowsApps.Open(app.LaunchPath, app.LaunchPath);
            }
            else if (environment is not null)
                LaunchExecutable(app, environment);
            else if (app.ShellId is not null)
            {
                try { WindowsApps.OpenShellApp(app.ShellId); }
                catch (Win32Exception) when (app.Executable is { Path: var path } && File.Exists(path))
                {
                    LaunchExecutable(app, new Dictionary<string, string?>());
                }
            }
            else
            {
                if (!File.Exists(app.LaunchPath))
                    throw new FileNotFoundException("找不到程序或快捷方式。", app.LaunchPath);
                WindowsApps.Open(app.LaunchPath, app.SourcePath ?? app.LaunchPath);
            }
            return true;
        });

    private static void LaunchExecutable(CatalogApp app, IReadOnlyDictionary<string, string?> environment)
    {
        var target = app.Executable ?? throw new InvalidOperationException("该入口需要通过 Windows Shell 启动。请选择执行脚本的模式，或配置常规 .exe 入口。");
        if (!File.Exists(target.Path))
            throw new FileNotFoundException("找不到脚本要启动的程序。", target.Path);

        var start = new ProcessStartInfo
        {
            FileName = target.Path,
            Arguments = target.Arguments,
            WorkingDirectory = Directory.Exists(target.WorkingDirectory) ? target.WorkingDirectory : Path.GetDirectoryName(target.Path),
            UseShellExecute = false
        };

        foreach (var (name, value) in environment)
        {
            if (value is null)
                start.Environment.Remove(name);
            else
                start.Environment[name] = value;
        }
        try
        {
            using var process = Process.Start(start);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorElevationRequired)
        {
            throw new InvalidOperationException(
                "目标程序需要管理员权限（UAC），Windows 不允许普通权限进程直接注入环境变量。\n请改用「执行脚本，然后启动应用」模式，或以管理员身份运行桌面收纳。",
                ex);
        }
    }

    public static async Task<ScriptResult> TestScriptContentAsync(
        string content, string[] arguments, bool useEnvironment, int timeoutSeconds, CancellationToken cancel = default)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"dock-script-test-{Guid.NewGuid():N}.ps1");
        try
        {
            await File.WriteAllTextAsync(tempPath, content, DockStore.ScriptEncoding, cancel).ConfigureAwait(false);
            var settings = new ScriptSettings(tempPath, arguments, true, useEnvironment, false, timeoutSeconds, content);
            return await RunScriptAsync(settings, cancel).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(false, $"无法创建临时测试脚本。{exception.Message}");
        }
        finally
        {
            try { File.Delete(tempPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static async Task<ScriptResult> RunScriptAsync(ScriptSettings recipe, CancellationToken externalCancel = default)
    {
        var path = System.Environment.ExpandEnvironmentVariables(recipe.Path);
        if (!Path.IsPathFullyQualified(path) || !DockStore.IsPowerShellScript(path) || !File.Exists(path))
            return new(false, $"找不到 PowerShell 脚本。\n{path}");

        var powerShell = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        if (!File.Exists(powerShell))
            powerShell = Path.Combine(System.Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo
        {
            FileName = powerShell,
            WorkingDirectory = Path.GetDirectoryName(path)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var flag in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", path })
            start.ArgumentList.Add(flag);
        foreach (var argument in recipe.Arguments)
            start.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("无法创建 PowerShell 进程。");
            var timeout = Math.Clamp(recipe.TimeoutSeconds, 1, 180);
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, externalCancel);
            var standard = ReadOutput(process.StandardOutput, linked.Token);
            var errors = ReadOutput(process.StandardError, linked.Token);
            try
            {
                await Task.WhenAll(process.WaitForExitAsync(linked.Token), standard, errors).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) { }
                }
                return externalCancel.IsCancellationRequested
                    ? new(false, "脚本测试已取消。")
                    : new(false, $"脚本超过 {timeout} 秒。");
            }

            if (process.ExitCode != 0)
                return new(false, $"脚本退出码 {process.ExitCode}\n{errors.Result.Text}\n{standard.Result.Text}".Trim());

            if (!recipe.UseEnvironment)
                return new(true, CombineOutput(standard.Result.Text, errors.Result.Text));

            if (standard.Result.Truncated)
                return new(false, "脚本输出超过 16 KiB。请只输出环境变量 JSON。");

            var parsed = ParseEnvironment(standard.Result.Text);
            if (!parsed.Success && errors.Result.Text.Length > 0)
                return new(false, $"{parsed.Details}\n\n标准错误输出：\n{errors.Result.Text}");
            if (parsed.Success && errors.Result.Text.Length > 0)
                return parsed with { Details = errors.Result.Text };
            return parsed;
        }
        catch (Exception exception) when (exception is IOException or Win32Exception or InvalidOperationException or ArgumentException)
        {
            return new(false, exception.Message);
        }
    }

    private static string CombineOutput(string stdout, string stderr)
    {
        if (stdout.Length == 0) return stderr;
        if (stderr.Length == 0) return stdout;
        return $"{stdout}\n\n[stderr]\n{stderr}";
    }

    private static ScriptResult ParseEnvironment(string text)
    {
        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, string?>>(text.Trim().TrimStart('\uFEFF'));
            if (values is null || values.Any(pair => pair.Key.Length == 0
                || pair.Key.IndexOfAny(['=', '\0']) >= 0 || pair.Value?.Contains('\0') == true))
                return new(false, "脚本需要输出环境变量 JSON 对象。属性值可为字符串或 null。");

            var variables = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in values)
                variables[name] = value;
            return new(true, "", variables);
        }
        catch (JsonException)
        {
            return new(false, "无法解析脚本输出。请在 stdout 中只写入一个环境变量 JSON 对象。");
        }
    }

    private static async Task<(string Text, bool Truncated)> ReadOutput(StreamReader reader, CancellationToken cancel)
    {
        const int limit = 16_384;
        var text = new StringBuilder();
        var buffer = new char[2_048];
        var truncated = false;
        while (await reader.ReadAsync(buffer.AsMemory(), cancel).ConfigureAwait(false) is > 0 and var count)
        {
            var appended = Math.Min(count, limit - text.Length);
            text.Append(buffer, 0, appended);
            truncated |= appended < count;
        }
        return (text.ToString().Trim(), truncated);
    }
}
