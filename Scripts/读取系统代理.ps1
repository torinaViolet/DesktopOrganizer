# Outputs UTF-8 JSON for the Dock's "pass environment to application" mode.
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
        throw 'Windows reported a manual proxy address that cannot be passed as an environment variable.'
    }
    return $value
}

$proxy, $bypass, $autoUrl, $autoDetect = [DesktopDockProxy]::Read()
if (-not $proxy -and ($autoUrl -or $autoDetect)) {
    throw 'Windows is using automatic proxy discovery or a PAC URL. Configure a script that resolves the proxy for the target app.'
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
        'localhost'
        '127.0.0.1'
        '::1'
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
