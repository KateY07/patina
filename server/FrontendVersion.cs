using System.Security.Cryptography;
using System.Text;

namespace Tldb;

/// <summary>
/// 前端版本：wwwroot 全部文件内容的哈希（前 10 位）。用于确保服务端更新后，浏览器和主屏应用一定换成新版本：
/// <list type="bullet">
/// <item>index.html 由服务端输出，其中 app.js、app.css 的地址带上 <c>?v=版本</c>，页面自身的版本写在 meta 里；index.html 不缓存（每次向服务端确认）。</item>
/// <item>带版本号的文件长期缓存（地址变了就是新文件）；其余静态文件每次确认。</item>
/// <item>每个响应带 <c>X-Patina-Version</c>：页面发现与自己的版本不同，就重新加载（正在编辑时先提示）。</item>
/// </list>
/// 文件有变化（修改时间变了）时自动重算，开发时替换文件不用重启。
/// </summary>
public sealed class FrontendVersion(string webRoot)
{
    readonly object gate = new();
    long checkedAt;
    string stamp = "";
    string version = "dev";
    string indexHtml = "";

    public string Version { get { Refresh(); return version; } }

    public string IndexHtml { get { Refresh(); return indexHtml; } }

    void Refresh()
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref checkedAt) < 2000 && indexHtml != "") return;
        lock (gate)
        {
            if (now - checkedAt < 2000 && indexHtml != "") return;
            checkedAt = now;
            var files = Directory.EnumerateFiles(webRoot, "*", SearchOption.AllDirectories)
                .Select(f => (Path: f, Rel: Path.GetRelativePath(webRoot, f).Replace('\\', '/')))
                .OrderBy(f => f.Rel, StringComparer.Ordinal).ToList();
            var newStamp = string.Join("|", files.Select(f => $"{f.Rel}:{File.GetLastWriteTimeUtc(f.Path).Ticks}:{new FileInfo(f.Path).Length}"));
            if (newStamp == stamp && indexHtml != "") return;

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var (path, rel) in files)
            {
                sha.AppendData(Encoding.UTF8.GetBytes(rel));
                sha.AppendData(File.ReadAllBytes(path));
            }
            var v = Convert.ToHexString(sha.GetHashAndReset())[..10].ToLowerInvariant();
            var html = File.ReadAllText(Path.Combine(webRoot, "index.html"))
                .Replace("href=\"app.css\"", $"href=\"app.css?v={v}\"")
                .Replace("src=\"app.js\"", $"src=\"app.js?v={v}\"")
                .Replace("__PATINA_VERSION__", v);
            (stamp, version, indexHtml) = (newStamp, v, html);
        }
    }
}
