using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using DesktopOrganizer.Core;

namespace DesktopOrganizer.Ui;

public partial class ScriptDialog : Window
{
    private const string SystemProxyTemplate = """
        # 读取当前用户的 Windows 手动系统代理，并输出环境变量 JSON 供应用进程使用。
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

        Add-Type -TypeDefinition @'
        using System;
        using System.ComponentModel;
        using System.Runtime.InteropServices;

        public static class DesktopDockProxy
        {
            [StructLayout(LayoutKind.Sequential)]
            private struct NativeConfig
            {
                public int AutoDetect;
                public IntPtr AutoConfigUrl;
                public IntPtr Proxy;
                public IntPtr Bypass;
            }

            [DllImport("winhttp.dll", SetLastError = true)]
            private static extern bool WinHttpGetIEProxyConfigForCurrentUser(out NativeConfig config);

            [DllImport("kernel32.dll")]
            private static extern IntPtr GlobalFree(IntPtr handle);

            public static string[] Read()
            {
                NativeConfig config;
                if (!WinHttpGetIEProxyConfigForCurrentUser(out config))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    return new[] {
                        Marshal.PtrToStringUni(config.Proxy),
                        Marshal.PtrToStringUni(config.Bypass),
                        Marshal.PtrToStringUni(config.AutoConfigUrl),
                        config.AutoDetect == 0 ? "" : "auto"
                    };
                }
                finally
                {
                    if (config.AutoConfigUrl != IntPtr.Zero) GlobalFree(config.AutoConfigUrl);
                    if (config.Proxy != IntPtr.Zero) GlobalFree(config.Proxy);
                    if (config.Bypass != IntPtr.Zero) GlobalFree(config.Bypass);
                }
            }
        }
        '@

        function Convert-ProxyUrl([string] $Address) {
            if ([string]::IsNullOrWhiteSpace($Address)) { return $null }
            $value = $Address.Trim()
            if ($value -notmatch '^[a-z][a-z0-9+.-]*://') { $value = 'http://' + $value }
            $uri = $null
            if (-not [uri]::TryCreate($value, [UriKind]::Absolute, [ref] $uri) -or
                [string]::IsNullOrWhiteSpace($uri.Host) -or $uri.Scheme -notin @('http', 'https', 'socks', 'socks4', 'socks5')) {
                throw 'Windows 报告的手动代理地址无法作为环境变量传递。'
            }
            return $value
        }

        $proxy, $bypass, $autoUrl, $autoDetect = [DesktopDockProxy]::Read()
        if (-not $proxy -and ($autoUrl -or $autoDetect)) {
            throw '当前系统仅启用了自动代理或 PAC 脚本，请改用自定义解析脚本。'
        }

        $routes = @{}
        $default = $null
        foreach ($route in ($proxy -split ';')) {
            if ($route -match '^\s*([a-z][a-z0-9+.-]*)\s*=(.+)$') {
                $routes[$Matches[1]] = Convert-ProxyUrl $Matches[2]
            } elseif (-not [string]::IsNullOrWhiteSpace($route)) {
                $default = Convert-ProxyUrl $route
            }
        }

        $exceptions = foreach ($entry in ($bypass -split '[;,]')) {
            $hostPattern = $entry.Trim()
            if ($hostPattern -eq '<local>') {
                'localhost'; '127.0.0.1'; '::1'
            } elseif ($hostPattern -and $hostPattern -notmatch '^<.*>$') {
                $hostPattern
            }
        }
        $exceptionList = if ($exceptions) { $exceptions -join ',' } else { $null }
        $http = if ($routes.ContainsKey('http')) { $routes['http'] } else { $default }
        $https = if ($routes.ContainsKey('https')) { $routes['https'] } else { $default }

        [Console]::WriteLine((@{
            HTTP_PROXY = $http
            HTTPS_PROXY = $https
            ALL_PROXY = $null
            NO_PROXY = $exceptionList
        } | ConvertTo-Json -Compress))
        """;

    private const string CustomEnvTemplate = """
        # 在标准输出写入单个 UTF-8 JSON 对象；字符串表示设置变量，null 表示移除该变量。
        [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

        [Console]::WriteLine((@{
            HTTP_PROXY  = 'http://127.0.0.1:7890'
            HTTPS_PROXY = 'http://127.0.0.1:7890'
            NO_PROXY    = 'localhost,127.0.0.1,::1'
            ALL_PROXY   = $null
        } | ConvertTo-Json -Compress))
        """;

    private const string RunCommandTemplate = """
        # 启动应用前执行的准备工作（退出码为 0 即视为成功）。
        $ErrorActionPreference = 'Stop'

        # 示例：确保工作目录或配置文件存在
        # New-Item -ItemType Directory -Force -Path "$env:USERPROFILE\MyAppData" | Out-Null
        Write-Output '启动前准备完成'
        """;

    private readonly string? _legacyPath;
    private readonly string? _legacyContent;
    private readonly bool _canInjectEnvironment;
    private CancellationTokenSource? _testCts;
    internal ScriptSettings? Value { get; private set; }

    internal ScriptDialog(string app, ScriptSettings? settings, bool canInjectEnvironment)
    {
        _canInjectEnvironment = canInjectEnvironment;
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width - 20);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 20);
        if (Application.Current?.MainWindow?.IsVisible != true)
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        AppName.Text = app;
        EnabledBox.IsChecked = settings?.Enabled ?? false;
        _legacyPath = settings is { Content: null, Path.Length: > 0 } ? settings.Path : null;
        if (_legacyPath is not null)
        {
            try
            {
                var path = Environment.ExpandEnvironmentVariables(_legacyPath);
                if (Path.IsPathFullyQualified(path) && DockStore.IsPowerShellScript(path))
                    _legacyContent = File.ReadAllText(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or System.Security.SecurityException) { }

            LegacyHint.Text = _legacyContent is null ? "读取旧脚本失败。可以直接输入脚本内容。"
                : "已载入旧脚本。编辑内容并保存后，由 Dock 管理脚本文件。";
            LegacyHint.Visibility = Visibility.Visible;
        }
        ScriptEditor.Text = settings?.Content ?? _legacyContent ?? "";
        Arguments.Text = settings is null ? "" : string.Join(Environment.NewLine, settings.Arguments);
        TimeoutBox.Text = (settings?.TimeoutSeconds ?? 25).ToString();
        ContinueBox.IsChecked = settings?.ContinueOnFailure ?? false;
        EnvMode.IsEnabled = canInjectEnvironment;
        if (settings?.UseEnvironment == true && canInjectEnvironment)
            EnvMode.IsChecked = true;
        else
            RunMode.IsChecked = true;
    }

    private void DialogLoaded(object sender, RoutedEventArgs e) =>
        WindowAnimations.AnimateOpen(RootCard, fromScale: 0.96, fromOffsetY: 10, durationMs: 175);

    private void HeaderDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            e.Handled = true;
            DragMove();
        }
    }

    private void ModeChanged(object sender, RoutedEventArgs e)
    {
        if (ModeHelp is not null)
        {
            ModeHelp.Text = EnvMode.IsChecked == true
                ? "脚本只在标准输出写入 JSON 对象，例如 {\"HTTPS_PROXY\":\"http://127.0.0.1:7890\"}。null 会移除该变量。"
                : "脚本退出后再用原入口启动应用。适合在运行前更新应用自己的配置文件。";
        }
    }

    private void ShowTemplates(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = TemplateButton,
            Placement = PlacementMode.Bottom
        };

        AddTemplateItem(menu, "读取 Windows 系统代理（注入环境变量）", SystemProxyTemplate, useEnv: true);
        AddTemplateItem(menu, "自定义环境变量示例（JSON）", CustomEnvTemplate, useEnv: true);
        AddTemplateItem(menu, "启动前准备命令示例", RunCommandTemplate, useEnv: false);
        MenuLifetime.Prepare(menu);
        menu.IsOpen = true;
    }

    private void AddTemplateItem(ContextMenu menu, string title, string template, bool useEnv)
    {
        var item = new MenuItem { Header = new TextBlock { Text = title } };
        item.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(ScriptEditor.Text)
                && MessageBox.Show(this, "插入模板将替换当前编辑器中的脚本内容，是否继续？",
                    "插入脚本模板", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;

            ScriptEditor.Text = template;
            EnabledBox.IsChecked = true;
            if (useEnv && _canInjectEnvironment)
                EnvMode.IsChecked = true;
            else if (!useEnv)
                RunMode.IsChecked = true;
            ErrorText.Visibility = Visibility.Collapsed;
        };
        menu.Items.Add(item);
    }

    private async void TestScript(object sender, RoutedEventArgs e)
    {
        if (_testCts is not null)
        {
            _testCts.Cancel();
            return;
        }

        var content = ScriptEditor.Text;
        if (string.IsNullOrWhiteSpace(content))
        {
            ShowError("请先输入要测试的 PowerShell 脚本内容。");
            ScriptEditor.Focus();
            return;
        }

        if (!int.TryParse(TimeoutBox.Text, out var timeout) || timeout is < 1 or > 180)
        {
            ShowError("超时需为 1 到 180 秒。");
            TimeoutBox.Focus();
            return;
        }

        ErrorText.Visibility = Visibility.Collapsed;
        var args = ParseArguments();
        var useEnv = EnvMode.IsChecked == true;

        _testCts = new CancellationTokenSource();
        TestButton.Content = "停止测试";
        TestResultPanel.Visibility = Visibility.Visible;
        TestResultHeader.Foreground = (Brush)FindResource("Accent");
        TestResultHeader.Text = "正在执行测试脚本…";
        TestResultOutput.Text = "";

        try
        {
            var result = await AppLauncher.TestScriptContentAsync(content, args, useEnv, timeout, _testCts.Token);
            if (!IsLoaded)
                return;

            if (result.Success)
            {
                TestResultHeader.Foreground = new SolidColorBrush(Color.FromRgb(149, 232, 181));
                TestResultHeader.Text = useEnv
                    ? $"测试通过（解析到 {result.Environment?.Count ?? 0} 个环境变量）"
                    : "测试通过（退出码 0）";

                var sb = new StringBuilder();
                if (useEnv && result.Environment is not null)
                {
                    foreach (var (key, value) in result.Environment)
                        sb.AppendLine(value is null ? $"{key} = <移除>" : $"{key} = {value}");
                }
                if (!string.IsNullOrWhiteSpace(result.Details))
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(result.Details);
                }
                TestResultOutput.Text = sb.Length > 0 ? sb.ToString().TrimEnd() : "（无输出）";
            }
            else
            {
                TestResultHeader.Foreground = new SolidColorBrush(Color.FromRgb(255, 192, 194));
                TestResultHeader.Text = "测试未通过";
                TestResultOutput.Text = string.IsNullOrWhiteSpace(result.Details) ? "脚本执行失败。" : result.Details;
            }
        }
        finally
        {
            _testCts?.Dispose();
            _testCts = null;
            if (IsLoaded)
                TestButton.Content = "测试运行";
        }
    }

    private void CloseTestResult(object sender, RoutedEventArgs e) => TestResultPanel.Visibility = Visibility.Collapsed;

    private void EditorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.S || Keyboard.Modifiers != ModifierKeys.Control)
            return;

        SaveScript();
        e.Handled = true;
    }

    private void Apply(object sender, RoutedEventArgs e) => SaveScript();

    private string[] ParseArguments() =>
        Arguments.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r')).ToArray();

    private void SaveScript()
    {
        var content = ScriptEditor.Text;
        var keepLegacy = _legacyPath is not null && content == (_legacyContent ?? "");
        var enabled = EnabledBox.IsChecked == true;
        if (enabled && (keepLegacy ? _legacyContent is null : string.IsNullOrWhiteSpace(content)))
        {
            ShowError("请输入 PowerShell 脚本内容。");
            ScriptEditor.Focus();
            return;
        }
        if (!int.TryParse(TimeoutBox.Text, out var timeout) || timeout is < 1 or > 180)
        {
            ShowError("超时需为 1 到 180 秒。");
            TimeoutBox.Focus();
            return;
        }

        var args = ParseArguments();
        Value = new(keepLegacy ? _legacyPath! : "", args, enabled, EnvMode.IsChecked == true,
            ContinueBox.IsChecked == true, timeout, keepLegacy ? null : content);
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    protected override void OnClosed(EventArgs e)
    {
        _testCts?.Cancel();
        _testCts?.Dispose();
        _testCts = null;
        base.OnClosed(e);
    }
}
