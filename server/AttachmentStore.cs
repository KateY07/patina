using System.Security.Cryptography;
using MySqlConnector;

namespace Tldb;

/// <summary>附件的元数据（不含内容）。</summary>
public sealed record AttachmentMeta(long Id, string FileName, string ContentType, int Size, string UploadedAt, string UploadedBy);

public sealed record UploadResult(AttachmentMeta Attachment, bool Duplicate);

/// <summary>
/// 附件（契约 5.6、6.4）：图片和 PDF，≤ 10 MB，内容存数据库，同一上传人的相同内容只存一份，只追加。
/// 打开和引用都检查权限（契约 F7）：自己上传的，或被自己能看到的商品、工单引用的。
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
        if (await FindAsync(conn, "a.sha256 = @s AND a.user_id = @u", ("@s", sha), ("@u", userId)) is { } existing) return new(existing, true);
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
        catch (MySqlException ex) when (ex.IsDuplicateKey("uk_attachment_sha256_user"))
        {
            return new((await FindAsync(conn, "a.sha256 = @s AND a.user_id = @u", ("@s", sha), ("@u", userId)))!, true);
        }
    }

    /// <summary>检查权限；没有权限与不存在一样返回 404。每次打开都要先调用（浏览器用缓存时也一样）。</summary>
    public async Task CheckAsync(long id, Me me)
    {
        await using var conn = await db.OpenAsync();
        if ((await UnusableAsync(conn, null, await Access.LoadAsync(conn, me), [id])).Count > 0)
            throw new ApiException(404, "附件不存在或没有权限");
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

    /// <summary>这些附件中不存在或无权查看的（契约 W7、F7）。引用附件时也用它，避免把别人的附件挂到自己的商品上来查看。</summary>
    internal static async Task<List<long>> UnusableAsync(MySqlConnection conn, MySqlTransaction? tx, Access access, IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0) return [];
        MySqlCommand Command(string sql, params (string, object?)[] args) => tx is null ? conn.Sql(sql, args) : tx.Sql(sql, args);

        var list = ids.Distinct().ToList();
        var uploader = new Dictionary<long, int>();
        await using (var cmd = Command(
            $"SELECT id, user_id FROM attachment WHERE id IN ({string.Join(", ", list.Select((_, i) => $"@a{i}"))})",
            list.Select((id, i) => ($"@a{i}", (object?)id)).ToArray()))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync()) uploader[r.GetInt64(0)] = r.GetInt32(1);
        }

        var bad = new List<long>();
        foreach (var id in list)
        {
            if (!uploader.TryGetValue(id, out var by)) { bad.Add(id); continue; }
            if (access.SeesAll || by == access.Me.Id) continue;
            // 引用过它的商品（含已移除的：历史看得到）和工单，有一个能看到即可
            var ok = false;
            await using var cmd = Command(
                """
                SELECT 1, item_code FROM item_change WHERE JSON_CONTAINS(changes, @id, '$.attachments.add')
                UNION
                SELECT 2, wo_id FROM work_order WHERE JSON_CONTAINS(attachments, @id)
                """, ("@id", id.ToString()));
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                ok |= r.GetInt32(0) == 1 ? access.CanSeeItem(r.GetString(1)) : access.CanSeeOrder(r.GetString(1));
            if (!ok) bad.Add(id);
        }
        return bad;
    }
}
