using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace DesktopOrganizer.Core;

internal sealed record UninstallOption(string Name, string? Version = null, string? Publisher = null,
    UninstallCommand? Command = null, string? PackageId = null)
{
    public bool Direct => Command != null || PackageId != null;
}

// Only consume the normal interactive registration. Do not run the registry line through
// a command interpreter, guess the executable from PATH, or opt in to silent removal.
internal sealed partial record UninstallCommand(string FileName, string Arguments, bool Installer = false)
{
    [GeneratedRegex("""^(?:"([^"]+)"|([a-z]:\\[^"]+?\.exe|msiexec(?:\.exe)?))(?:\s+(.*))?$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CommandParts();

    [GeneratedRegex("""^[-/](?:i|x|uninstall|package)\s*"?(\{[0-9a-f-]+\})"?(?:\s+/norestart)?$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MsiProduct();

    [GeneratedRegex(@"(?:^|\s)[-/]+(?:s|silent|verysilent|quiet|passive|q[nbrf]?[!+\-]?|suppressmsgboxes|forcerestart|force-uninstall|silent-uninstall|uninstall-silent|uninstallquiet)(?:\s|$|=|:)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Unattended();

    internal static UninstallCommand? Parse(string registration, string key)
    {
        if (string.IsNullOrWhiteSpace(registration) || registration.IndexOfAny(['\r', '\n', '\0']) >= 0) return null;
        var command = CommandParts().Match(registration.Trim());
        if (!command.Success) return null;
        var file = Environment.ExpandEnvironmentVariables(command.Groups[1].Success ? command.Groups[1].Value : command.Groups[2].Value);
        var arguments = command.Groups[3].Value;
        if (Unattended().IsMatch(arguments.Replace("\"", ""))) return null;
        var msi = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
        if (file.Equals("msiexec", StringComparison.OrdinalIgnoreCase) || file.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase)
            || file.Equals(msi, StringComparison.OrdinalIgnoreCase))
        {
            var product = MsiProduct().Match(arguments);
            if (!product.Success || !Guid.TryParseExact(product.Groups[1].Value, "B", out var id)
                || id == Guid.Empty || !Guid.TryParse(key, out var registered) || id != registered) return null;
            return new(msi, $"/x {id:B} /norestart", true);
        }
        if (file.Length < 4 || !char.IsAsciiLetter(file[0]) || file[1] != ':' || file[2] != '\\'
            || file.AsSpan(2).Contains(':') || !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        try { file = Path.GetFullPath(file); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (file.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase)) return null;
        var stem = Path.GetFileNameWithoutExtension(file);
        if (stem.ToLowerInvariant() is "cmd" or "powershell" or "pwsh" or "msiexec" or "wscript" or "cscript"
            or "rundll32" or "regsvr32" or "mshta" or "explorer") return null;
        if (!(RemovalMarker(stem) || RemovalMarker(arguments) || stem.Equals("setup", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("maintenancetool", StringComparison.OrdinalIgnoreCase))) return null;
        return new(file, arguments);
    }

    private static bool RemovalMarker(string text) => text.Contains("unins", StringComparison.OrdinalIgnoreCase)
        || text.Contains("remove", StringComparison.OrdinalIgnoreCase) || text.Contains("卸载", StringComparison.Ordinal);

    internal ProcessStartInfo StartInfo() => new(FileName)
    {
        UseShellExecute = true,
        WorkingDirectory = Path.GetDirectoryName(FileName),
        Arguments = Arguments
    };
}
