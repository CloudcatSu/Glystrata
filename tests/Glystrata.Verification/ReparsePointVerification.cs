using System.Diagnostics;
using Glystrata.Core.Markdown;

namespace Glystrata.Verification;

/// <summary>Images that reach outside the document folder through junctions or symlinks must not load.</summary>
internal static class ReparsePointVerification
{
    public static void Run(string root)
    {
        var work = Path.Combine(root, "reparse");
        var doc = Path.Combine(work, "doc");
        var outside = Path.Combine(work, "outside");
        var docSibling = Path.Combine(work, "doc2");
        Directory.CreateDirectory(Path.Combine(doc, "img"));
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(docSibling);
        File.WriteAllText(Path.Combine(doc, "plain.png"), "x");
        File.WriteAllText(Path.Combine(doc, "img", "inner.png"), "x");
        File.WriteAllText(Path.Combine(outside, "secret.png"), "x");
        File.WriteAllText(Path.Combine(docSibling, "sibling.png"), "x");

        var service = new MarkdownPreviewService();
        PreviewResource Resolve(string folder, string source) =>
            service.Parse($"![a]({source})", folder).Resources.Single();

        var plain = Resolve(doc, "plain.png");
        VerificationAssert.True(plain.IsAvailable, "文件目錄內的一般圖片應可載入。");
        VerificationAssert.True(
            string.Equals(plain.ResolvedPath, Path.Combine(doc, "plain.png"), StringComparison.OrdinalIgnoreCase),
            "一般圖片應從其真實路徑載入。");

        VerificationAssert.True(!Resolve(doc, "../outside/secret.png").IsAvailable, "用 ../ 離開文件目錄的圖片應被拒絕。");
        VerificationAssert.True(!Resolve(doc, "../doc2/sibling.png").IsAvailable, "名稱前綴相同的兄弟資料夾不算在文件目錄內。");
        VerificationAssert.True(!Resolve(doc, "missing.png").IsAvailable, "不存在的圖片不應被視為可用。");

        // Junction inside the document folder pointing outside.
        var outLink = Path.Combine(doc, "outlink");
        if (TryLink(outLink, outside, "/J", out var error))
        {
            var escaped = Resolve(doc, "outlink/secret.png");
            VerificationAssert.True(!escaped.IsAvailable && escaped.ResolvedPath is null, "經 junction 指到文件目錄外的圖片應被拒絕。");
        }
        else
        {
            Console.WriteLine($"[ReparsePoint] 略過 junction 指向外部的測試：{error}");
        }

        // Junction inside the document folder pointing at another folder inside it.
        var inLink = Path.Combine(doc, "inlink");
        if (TryLink(inLink, Path.Combine(doc, "img"), "/J", out error))
        {
            var inside = Resolve(doc, "inlink/inner.png");
            VerificationAssert.True(inside.IsAvailable, "經 junction 指到文件目錄內的圖片應可載入。");
            VerificationAssert.True(
                string.Equals(inside.ResolvedPath, Path.Combine(doc, "img", "inner.png"), StringComparison.OrdinalIgnoreCase),
                "經 junction 的圖片應從解析後的真實路徑載入。");
        }
        else
        {
            Console.WriteLine($"[ReparsePoint] 略過 junction 指向內部的測試：{error}");
        }

        // The document folder itself reached through a junction.
        var docLink = Path.Combine(work, "doclink");
        if (TryLink(docLink, doc, "/J", out error))
        {
            VerificationAssert.True(Resolve(docLink, "plain.png").IsAvailable, "文件目錄本身經 junction 時，其內的圖片應可載入。");
            VerificationAssert.True(!Resolve(docLink, "../outside/secret.png").IsAvailable, "經 junction 的文件目錄仍不得用 ../ 離開。");
        }
        else
        {
            Console.WriteLine($"[ReparsePoint] 略過文件目錄 junction 的測試：{error}");
        }

        // Directory symlink and file symlink (may need Developer Mode or admin).
        if (TryLink(Path.Combine(doc, "outsym"), outside, "/D", out error))
        {
            VerificationAssert.True(!Resolve(doc, "outsym/secret.png").IsAvailable, "經目錄 symlink 指到文件目錄外的圖片應被拒絕。");
        }
        else
        {
            Console.WriteLine($"[ReparsePoint] 略過目錄 symlink 的測試：{error}");
        }

        if (TryLink(Path.Combine(doc, "filesym.png"), Path.Combine(outside, "secret.png"), "", out error))
        {
            VerificationAssert.True(!Resolve(doc, "filesym.png").IsAvailable, "指到文件目錄外的檔案 symlink 應被拒絕。");
        }
        else
        {
            Console.WriteLine($"[ReparsePoint] 略過檔案 symlink 的測試：{error}");
        }

        // Remove links first so the temp-folder cleanup can never follow them out of the root.
        foreach (var link in new[] { "outlink", "inlink", "outsym", "filesym.png" })
        {
            DeleteLink(Path.Combine(doc, link));
        }

        DeleteLink(docLink);
    }

    private static bool TryLink(string link, string target, string flag, out string error)
    {
        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("mklink");
        if (flag.Length > 0)
        {
            startInfo.ArgumentList.Add(flag);
        }

        startInfo.ArgumentList.Add(link);
        startInfo.ArgumentList.Add(target);
        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        error = output.Trim();
        return process.ExitCode == 0;
    }

    private static void DeleteLink(string path)
    {
        try
        {
            // Deleting a junction/directory symlink with recursive:false removes only the link.
            if (Directory.Exists(path))
            {
                Directory.Delete(path, false);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort; the temp root is removed by Program afterwards.
        }
    }
}
