using System;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DesktopOrganizer.Core;

internal sealed record DesktopTemplate(string Label, string Extension, string Glyph)
{
    public bool IsDirectory => Extension.Length == 0;
    public string FileName(string name) => name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? name : name + Extension;
}

internal static class DesktopFiles
{
    public static readonly DesktopTemplate[] Templates =
    [
        new("文件夹", "", "\uE8F4"),
        new("Word 文档", ".docx", "\uE8A5"),
        new("Excel 工作簿", ".xlsx", "\uE80A"),
        new("文本文档", ".txt", "\uE8A5"),
        new("Markdown 文档", ".md", "\uE70F"),
        new("CSV 表格", ".csv", "\uE80A")
    ];

    public static readonly string[] Categories = ["图片", "文档", "压缩包", "安装包", "文件夹", "其他"];

    public static string Category(CatalogApp app) => app.Kind == EntryKind.Directory ? "文件夹" :
        Path.GetExtension(app.LaunchPath).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".svg" or ".ico" or ".heic" or ".tif" or ".tiff" or ".avif" => "图片",
            ".txt" or ".md" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".csv" or ".ppt" or ".pptx" or ".pdf"
                or ".rtf" or ".wps" or ".et" or ".dps" or ".odt" or ".ods" or ".odp" => "文档",
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".bz2" or ".xz" or ".zst" => "压缩包",
            ".exe" or ".msi" or ".msix" or ".msixbundle" or ".appx" or ".appxbundle" or ".msu" => "安装包",
            _ => "其他"
        };

    public static string[] Entries(string directory)
    {
        if (!Directory.Exists(directory)) return [];
        try
        {
            return Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.Temporary
            }).Where(path => !Path.GetFileName(path).StartsWith("~$", StringComparison.Ordinal)
                && !Path.GetFileName(path).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    public static string AvailableName(string directory, string name, bool folder)
    {
        var extension = folder ? "" : Path.GetExtension(name);
        var stem = name[..^extension.Length];
        var candidate = name;
        for (var i = 2; Path.Exists(Path.Combine(directory, candidate)); i++)
            candidate = $"{stem} ({i}){extension}";
        return candidate;
    }

    public static string? ValidateName(string desktop, DesktopTemplate type, string name)
    {
        var file = type.FileName(name);
        if (!Templates.Contains(type) || string.IsNullOrWhiteSpace(name) || file.Length > 255 || name != name.Trim()
            || name.EndsWith('.') || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || file == type.Extension
            || file.StartsWith("~$", StringComparison.Ordinal) || file.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(file.Split('.')[0].TrimEnd(), @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return "名称无效，请换一个名称";
        if (!Path.IsPathFullyQualified(desktop) || !Directory.Exists(desktop)) return "无法访问桌面目录";
        return Path.Exists(Path.Combine(desktop, file)) ? "桌面上已有同名项目，请换一个名称" : null;
    }

    public static string Create(string desktop, DesktopTemplate type, string name)
    {
        if (ValidateName(desktop, type, name) is { } error) throw new IOException(error);
        var path = Path.Combine(desktop, type.FileName(name));
        if (type.IsDirectory)
        {
            // Directory.CreateDirectory silently accepts a directory created by another process.
            if (!CreateDirectoryW(path, IntPtr.Zero)) throw new IOException(new Win32Exception(Marshal.GetLastPInvokeError()).Message);
        }
        else
        {
            using var data = new MemoryStream();
            if (type.Extension is ".docx" or ".xlsx") WriteOffice(data, type.Extension == ".docx");
            else if (type.Extension == ".csv") data.Write(Encoding.UTF8.GetPreamble());
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            data.Position = 0;
            data.CopyTo(file);
        }
        return path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);

    // Minimal, macro-free Open XML packages. No dependency on an installed copy of Office.
    private static void WriteOffice(Stream output, bool word)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        void Part(string path, string xml)
        {
            using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
            writer.Write(xml);
        }
        const string office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string sheets = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string content = "application/vnd.openxmlformats-officedocument.";
        static string Relationship(string type, string path) =>
            $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{office}/{type}" Target="{path}"/></Relationships>""";
        var entry = word ? "word/document.xml" : "xl/workbook.xml";
        var kind = word ? "wordprocessingml.document" : "spreadsheetml.sheet";
        var worksheet = word ? "" : $"""<Override PartName="/xl/worksheets/sheet1.xml" ContentType="{content}spreadsheetml.worksheet+xml"/>""";
        Part("[Content_Types].xml", $"""
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/{entry}" ContentType="{content}{kind}.main+xml"/>
              {worksheet}
            </Types>
            """);
        Part("_rels/.rels", Relationship("officeDocument", entry));
        if (word)
        {
            Part(entry, """
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:body><w:p/><w:sectPr><w:pgSz w:w="11906" w:h="16838"/></w:sectPr></w:body>
                </w:document>
                """);
        }
        else
        {
            Part(entry, $"""<workbook xmlns="{sheets}" xmlns:r="{office}"><sheets><sheet name="Sheet1" sheetId="1" r:id="rId1"/></sheets></workbook>""");
            Part("xl/_rels/workbook.xml.rels", Relationship("worksheet", "worksheets/sheet1.xml"));
            Part("xl/worksheets/sheet1.xml", $"""<worksheet xmlns="{sheets}"><sheetData/></worksheet>""");
        }
    }
}
