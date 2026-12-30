using System.Security.Cryptography;
using MySqlConnector;

namespace Tldb;

/// <summary>附件的元数据（不含内容）。</summary>
public sealed record AttachmentMeta(long Id, string FileName, string ContentType, int Size, string UploadedAt, string UploadedBy);

public sealed record UploadResult(AttachmentMeta Attachment, bool Duplicate);

/// <summary>
/// 附件（契约 5.6、6.4）：图片和 PDF，≤ 10 MB，内容存数据库，按 SHA-256 去重，只追加。
/// 类型由文件头判断，不信任扩展名和客户端声明。
/// </summary>
public sealed class AttachmentStore(Db db)
{
    public const int MaxSize = 10 * 1024 * 1024;

    const string MetaSql =
        """
        SELECT a.id, a.file_name, a.content_type, a.size, a.recorded_at, u.display_name
        FROM attachment a JOIN app_user u ON u.id = a.user_id
        """;

    public async Task<UploadResult> UploadAsync(IFormFile? file, int userId)
    {
        if (file is null || file.Length == 0) throw new ValidationException("file", "请选择文件");
        if (file.Length > MaxSize) throw new ValidationException("file", "文件不能超过 10 MB");

        var content = new byte[file.Length];
        await using (var s = file.OpenReadStream())
            await s.ReadExactlyAsync(content);
        var type = Sniff(content) ?? throw new ValidationException("file", "只接受 JPEG、PNG、GIF、WebP 图片和 PDF 文件");
        var sha = Convert.ToHexStringLower(SHA256.HashData(content));
        var name = FileName(file.FileName, type);

        await using var conn = await db.OpenAsync();
        if (await FindAsync(conn, "a.sha256 = @s", ("@s", sha)) is { } existing) return new(existing, true);
        try
        {
            await using var cmd = conn.Sql(
                """
                INSERT INTO attachment (sha256, file_name, content_type, size, content, user_id)
                VALUES (@sha, @name, @type, @size, @content, @user);
                SELECT LAST_INSERT_ID();
                """,
                ("@sha", sha), ("@name", name), ("@type", type), ("@size", content.Length), ("@content", content), ("@user", userId));
            var id = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            return new((await FindAsync(conn, "a.id = @id", ("@id", id)))!, false);
        }
        catch (MySqlException ex) when (ex.IsDuplicateKey("uk_attachment_sha256"))
        {
            return new((await FindAsync(conn, "a.sha256 = @s", ("@s", sha)))!, true);
        }
    }

    public async Task<(AttachmentMeta Meta, byte[] Content)> GetAsync(long id)
    {
        await using var conn = await db.OpenAsync();
        await using var cmd = conn.Sql(
            "SELECT a.id, a.file_name, a.content_type, a.size, a.recorded_at, u.display_name, a.content " +
            "FROM attachment a JOIN app_user u ON u.id = a.user_id WHERE a.id = @id", ("@id", id));
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) throw new ApiException(404, "附件不存在");
        return (Read(r), (byte[])r.GetValue(6));
    }

    /// <summary>按 id 取元数据。不存在的 id 不出现在结果中。</summary>
    internal static async Task<Dictionary<long, AttachmentMeta>> MetaAsync(MySqlConnection conn, IEnumerable<long> ids)
    {
        var list = ids.Distinct().ToList();
        var map = new Dictionary<long, AttachmentMeta>();
        if (list.Count == 0) return map;
        await using var cmd = conn.Sql(
            $"{MetaSql} WHERE a.id IN ({string.Join(", ", list.Select((_, i) => $"@a{i}"))})",
            list.Select((id, i) => ($"@a{i}", (object?)id)).ToArray());
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var m = Read(r);
            map[m.Id] = m;
        }
        return map;
    }

    static async Task<AttachmentMeta?> FindAsync(MySqlConnection conn, string where, params (string, object?)[] args)
    {
        await using var cmd = conn.Sql($"{MetaSql} WHERE {where}", args);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? Read(r) : null;
    }

    static AttachmentMeta Read(MySqlDataReader r) =>
        new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3), AttributeSchema.FormatUtc(r.GetUtc(4)), r.GetString(5));

    /// <summary>按文件头判断类型（契约 6.4 F1）。</summary>
    static string? Sniff(byte[] b)
    {
        static bool At(byte[] b, int offset, params byte[] sig) =>
            b.Length >= offset + sig.Length && b.AsSpan(offset, sig.Length).SequenceEqual(sig);

        if (At(b, 0, 0xFF, 0xD8, 0xFF)) return "image/jpeg";
        if (At(b, 0, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)) return "image/png";
        if (At(b, 0, "GIF87a"u8.ToArray()) || At(b, 0, "GIF89a"u8.ToArray())) return "image/gif";
        if (At(b, 0, "RIFF"u8.ToArray()) && At(b, 8, "WEBP"u8.ToArray())) return "image/webp";
        if (At(b, 0, "%PDF-"u8.ToArray())) return "application/pdf";
        return null;
    }

    /// <summary>去掉路径和控制字符，最长 255；为空时按类型给一个默认名。</summary>
    static string FileName(string? raw, string type)
    {
        var name = Path.GetFileName((raw ?? "").Replace('\\', '/'));
        name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (name.Length > 255) name = name[^255..];
        if (name.Length > 0) return name;
        return type switch
        {
            "application/pdf" => "附件.pdf",
            "image/png" => "图片.png",
            "image/gif" => "图片.gif",
            "image/webp" => "图片.webp",
            _ => "图片.jpg",
        };
    }

    /// <summary>引用的附件 id 是否都存在（契约 W7）。返回不存在的 id。</summary>
    internal static async Task<List<long>> MissingAsync(MySqlConnection conn, MySqlTransaction? tx, IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0) return [];
        var list = ids.Distinct().ToList();
        var sql = $"SELECT id FROM attachment WHERE id IN ({string.Join(", ", list.Select((_, i) => $"@a{i}"))})";
        var args = list.Select((id, i) => ($"@a{i}", (object?)id)).ToArray();
        var found = new HashSet<long>();
        await using var cmd = tx is null ? conn.Sql(sql, args) : tx.Sql(sql, args);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) found.Add(r.GetInt64(0));
        return list.Where(id => !found.Contains(id)).ToList();
    }
}
