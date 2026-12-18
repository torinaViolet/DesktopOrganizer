using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Xml;
using System.Xml.Linq;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace DesktopOrganizer.Core;

internal sealed record FilePreview(string Summary, string? Text = null, BitmapSource? Image = null, int Pages = 1)
{
    private const int TextLimit = 24000;

    public static Task<FilePreview> ReadAsync(CatalogApp item, int page, CancellationToken cancel) =>
        Task.Run(async () =>
        {
            var path = item.LaunchPath;
            if (item.Kind == EntryKind.Directory)
            {
                var entries = new DirectoryInfo(path).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true })
                    .Take(41).ToArray();
                var names = entries.Take(40).OrderByDescending(e => e is DirectoryInfo).ThenBy(e => e.Name)
                    .Select(e => e is DirectoryInfo ? $"▸  {e.Name}" : $"    {e.Name}");
                return new FilePreview("文件夹  ·  " + (entries.Length > 40 ? "前 40 项" : $"{entries.Length} 项"),
                    entries.Length == 0 ? "文件夹为空" : string.Join(Environment.NewLine, names));
            }

            var info = new FileInfo(path);
            var ext = info.Extension.ToLowerInvariant();
            var size = info.Length < 1024 ? $"{info.Length} B" :
                info.Length < 1048576 ? $"{info.Length / 1024d:0.#} KB" : $"{info.Length / 1048576d:0.#} MB";
            var summary = $"{DesktopFiles.Category(item)}  ·  {size}  ·  {info.LastWriteTime:yyyy-MM-dd HH:mm}";
            cancel.ThrowIfCancellationRequested();
            if (ext == ".pdf")
            {
                using var file = Open(path);
                using var source = file.AsRandomAccessStream();
                var pdf = await PdfDocument.LoadFromStreamAsync(source).AsTask(cancel);
                using var current = pdf.GetPage((uint)page);
                using var output = new InMemoryRandomAccessStream();
                var scale = Math.Min(1500 / current.Size.Width, 1600 / current.Size.Height);
                var options = new PdfPageRenderOptions
                {
                    DestinationWidth = (uint)Math.Max(1, current.Size.Width * scale),
                    DestinationHeight = (uint)Math.Max(1, current.Size.Height * scale)
                };
                await current.RenderToStreamAsync(output, options).AsTask(cancel);
                output.Seek(0);
                using var bitmap = output.AsStreamForRead();
                return new FilePreview(summary, Image: Decode(bitmap), Pages: (int)pdf.PageCount);
            }
            if (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".ico" or ".tiff" or ".tif" or ".heic")
            {
                using var file = Open(path);
                return new FilePreview(summary, Image: Decode(file));
            }
            if (ext is ".docx" or ".xlsx")
            {
                using var file = Open(path);
                return new FilePreview(summary + "  ·  内容摘录", ReadOffice(file, ext == ".docx"));
            }
            if (ext is ".txt" or ".md" or ".csv" or ".json" or ".log" or ".cs" or ".xml" or ".ini" or ".yaml" or ".yml"
                or ".cpp" or ".c" or ".h" or ".py" or ".js" or ".ts" or ".html" or ".css" or ".java" or ".ps1" or ".sql")
            {
                using var reader = new StreamReader(Open(path), Encoding.UTF8, true);
                var buffer = new char[TextLimit + 1];
                var length = reader.ReadBlock(buffer, 0, buffer.Length);
                return new FilePreview(summary, length == 0 ? "空白文档" : Limit(new string(buffer, 0, length)));
            }
            return new FilePreview(summary, $"此类型仅显示文件信息。\n\n{path}");
        }, cancel);

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static BitmapSource Decode(Stream input)
    {
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        if (width <= 0 || height <= 0 || (long)width * height > 100_000_000) throw new InvalidDataException("图像尺寸超出预览范围。");
        input.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = input;
        if (width >= height) image.DecodePixelWidth = Math.Min(width, 1600);
        else image.DecodePixelHeight = Math.Min(height, 1600);
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static string Limit(string value) => value.Length > TextLimit ? value[..TextLimit] + "\n\n… 仅显示部分内容" : value;

    // Only read bounded, internal XML text. Never follow relationships or evaluate formulas.
    private static string ReadOffice(Stream input, bool word)
    {
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        XElement Read(ZipArchiveEntry entry)
        {
            if (entry.Length > 4 * 1024 * 1024) throw new InvalidDataException("文档过大，无法提取摘录。");
            using var stream = entry.Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4194304 });
            return XElement.Load(reader);
        }
        static string TextOf(XElement item) => string.Concat(item.Descendants().Where(n => n.Name.LocalName == "t").Select(n => n.Value));
        var body = archive.GetEntry(word ? "word/document.xml" : "xl/worksheets/sheet1.xml");
        if (body is null) throw new InvalidDataException("无法提取文档内容。");
        var xml = Read(body);
        var output = new StringBuilder();
        if (word)
        {
            foreach (var line in xml.Descendants().Where(n => n.Name.LocalName == "p"))
            {
                output.AppendLine(TextOf(line));
                if (output.Length > TextLimit) break;
            }
        }
        else
        {
            var shared = archive.GetEntry("xl/sharedStrings.xml") is { } strings
                ? Read(strings).Elements().Select(TextOf).ToArray() : [];
            foreach (var row in xml.Descendants().Where(n => n.Name.LocalName == "row"))
            {
                foreach (var cell in row.Elements().Where(n => n.Name.LocalName == "c"))
                {
                    var value = cell.Elements().FirstOrDefault(n => n.Name.LocalName == "v")?.Value ?? TextOf(cell);
                    if ((string?)cell.Attribute("t") == "s" && int.TryParse(value, out var index) && (uint)index < shared.Length)
                        value = shared[index];
                    output.Append((string?)cell.Attribute("r")).Append("  ").Append(value).Append("      ");
                    if (output.Length > TextLimit) break;
                }
                output.AppendLine();
                if (output.Length > TextLimit) break;
            }
        }
        var excerpt = output.ToString().Trim();
        return excerpt.Length == 0 ? (word ? "空白文档" : "空白工作表") : Limit(excerpt);
    }
}
