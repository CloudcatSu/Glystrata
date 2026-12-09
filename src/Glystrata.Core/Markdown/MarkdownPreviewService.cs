using System.Text.RegularExpressions;
using Markdig;

namespace Glystrata.Core.Markdown;

public interface IMarkdownPreviewService
{
    MarkdownPreviewDocument Parse(string markdown, string sourceDirectory);
}

public sealed class MarkdownPreviewService : IMarkdownPreviewService
{
    private static readonly Regex ImageSourcePattern = new(
        "<img\\s+[^>]*src=\\\"(?<src>[^\\\"]+)\\\"",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly MarkdownPipeline _pipeline;

    public MarkdownPreviewService(MarkdownPipeline? pipeline = null)
    {
        _pipeline = pipeline ?? MarkdownPipelineFactory.Create();
    }

    public MarkdownPreviewDocument Parse(string markdown, string sourceDirectory)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);

        var directory = Path.GetFullPath(sourceDirectory);
        var html = Markdig.Markdown.ToHtml(markdown, _pipeline);
        var resources = ImageSourcePattern.Matches(html)
            .Select(match => ResolveResource(match.Groups["src"].Value, directory))
            .ToArray();
        return new MarkdownPreviewDocument(html, directory, resources);
    }

    private static PreviewResource ResolveResource(string rawSource, string baseDirectory)
    {
        // Markdig HTML-encodes src (e.g. "&" -> "&amp;"); decode so the path matches the real file.
        var source = System.Net.WebUtility.HtmlDecode(rawSource);
        if (Uri.TryCreate(source, UriKind.Absolute, out var absoluteUri) && absoluteUri.IsFile)
        {
            var filePath = absoluteUri.LocalPath;
            return CreateFileResource(source, filePath, baseDirectory);
        }

        if (Uri.TryCreate(source, UriKind.Absolute, out _))
        {
            return new PreviewResource(source, null, false, "預覽只載入本機相對圖片。");
        }

        var cleanSource = source.Split('#', 2)[0].Split('?', 2)[0];
        if (string.IsNullOrWhiteSpace(cleanSource))
        {
            return new PreviewResource(source, null, false, "圖片路徑是空的。");
        }

        try
        {
            var path = Path.GetFullPath(Path.Combine(baseDirectory, cleanSource));
            return CreateFileResource(source, path, baseDirectory);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return new PreviewResource(source, null, false, "圖片路徑無效。");
        }
    }

    private static PreviewResource CreateFileResource(string source, string path, string baseDirectory)
    {
        // Cheap textual check first, then resolve symlinks/junctions on both sides so a link inside
        // the document folder cannot lead the reader to a file outside it.
        if (!IsWithinDirectory(path, baseDirectory))
        {
            return new PreviewResource(source, null, false, "圖片路徑必須位於文件目錄內。");
        }

        if (!File.Exists(path))
        {
            return new PreviewResource(source, path, false, "找不到圖片檔案。");
        }

        if (!RealPath.TryResolve(baseDirectory, out var realBase) || !RealPath.TryResolve(path, out var realPath))
        {
            return new PreviewResource(source, null, false, "無法解析圖片路徑。");
        }

        // The image is loaded from the resolved path, so what was checked is what gets opened.
        return IsWithinDirectory(realPath, realBase)
            ? new PreviewResource(source, realPath, true, null)
            : new PreviewResource(source, null, false, "圖片路徑必須位於文件目錄內。");
    }

    private static bool IsWithinDirectory(string path, string baseDirectory)
    {
        var normalizedBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)) + Path.DirectorySeparatorChar;
        var normalizedPath = Path.GetFullPath(path);
        return normalizedPath.StartsWith(normalizedBase, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.TrimEndingDirectorySeparator(normalizedPath), Path.TrimEndingDirectorySeparator(baseDirectory), StringComparison.OrdinalIgnoreCase);
    }
}
