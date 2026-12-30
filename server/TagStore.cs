using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MySqlConnector;

namespace Tldb;

/// <summary>标签字典中的一个标签（契约 5.3）。UseCount 为当前带有这个标签、且自己能看到的商品数。</summary>
public sealed record TagDto(
    int Id, string Name, string? Group, string? Color, string? Description, string? Remark, bool IsActive,
    int UseCount, string UpdatedAt, string UpdatedBy);

public sealed record TagInput(string? Name, string? Group, string? Color, string? Description, string? Remark, bool? IsActive);

/// <summary>标签字典（契约 5.3、6.3）：名称唯一（不区分大小写），可修改、可停用，不可删除。</summary>
public sealed partial class TagStore(Db db)
{
    [GeneratedRegex("^#[0-9a-f]{6}$")]
    private static partial Regex ColorRegex();

    public async Task<List<TagDto>> ListAsync(Me me)
    {
        await using var conn = await db.OpenAsync();
        return await ListAsync(conn, await Access.LoadAsync(conn, me));
    }

    /// <summary>全部标签，按组别、名称排序，带使用次数。</summary>
    internal static async Task<List<TagDto>> ListAsync(MySqlConnection conn, Access access) =>
        WithCounts(await LoadAsync(conn, null), await ItemStore.TagCountsAsync(conn, access));

    /// <summary>标签按组别排序（组别按最早建的标签先后，未分组的在后），组内按 id；填入使用次数。</summary>
    internal static List<TagDto> WithCounts(Dictionary<int, TagDto> tags, Dictionary<int, int> counts)
    {
        var groupRank = tags.Values.Where(t => t.Group is not null)
            .GroupBy(t => t.Group!).ToDictionary(g => g.Key, g => g.Min(t => t.Id));
        return tags.Values
            .Select(t => t with { UseCount = counts.GetValueOrDefault(t.Id) })
            .OrderBy(t => t.Group is null ? int.MaxValue : groupRank[t.Group])
            .ThenBy(t => t.Id)
            .ToList();
    }

    /// <summary>按 id 取标签（不含使用次数）。</summary>
    internal static async Task<Dictionary<int, TagDto>> LoadAsync(MySqlConnection conn, MySqlTransaction? tx)
    {
        const string sql =
            """
            SELECT t.id, t.name, t.group_name, t.color, t.description, t.remark, t.is_active, t.updated_at, u.display_name
            FROM tag t JOIN app_user u ON u.id = t.updated_by
            """;
        var map = new Dictionary<int, TagDto>();
        await using var cmd = tx is null ? conn.Sql(sql) : tx.Sql(sql);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            map[r.GetInt32(0)] = new(r.GetInt32(0), r.GetString(1), r.GetStringOrNull(2), r.GetStringOrNull(3),
                r.GetStringOrNull(4), r.GetStringOrNull(5), r.GetBoolean(6), 0, AttributeSchema.FormatUtc(r.GetUtc(7)), r.GetString(8));
        return map;
    }

    public async Task<TagDto> CreateAsync(TagInput input, Me me)
    {
        var userId = me.Id;
        var (name, group, color, description, remark) = Validate(input);
        await using var conn = await db.OpenAsync();
        try
        {
            await using var cmd = conn.Sql(
                """
                INSERT INTO tag (name, group_name, color, description, remark, is_active, created_by, updated_by)
                VALUES (@name, @group, @color, @desc, @remark, @active, @user, @user);
                SELECT LAST_INSERT_ID();
                """,
                ("@name", name), ("@group", group), ("@color", color), ("@desc", description), ("@remark", remark),
                ("@active", input.IsActive ?? true), ("@user", userId));
            var id = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            return (await ListAsync(conn, await Access.LoadAsync(conn, me))).First(t => t.Id == id);
        }
        catch (MySqlException ex) when (ex.IsDuplicateKey("uk_tag_name"))
        {
            throw new ValidationException("name", $"已有名为「{name}」的标签");
        }
    }

    public async Task<TagDto> UpdateAsync(int id, TagInput input, Me me)
    {
        var userId = me.Id;
        var (name, group, color, description, remark) = Validate(input);
        await using var conn = await db.OpenAsync();
        try
        {
            var n = await conn.Sql(
                """
                UPDATE tag SET name = @name, group_name = @group, color = @color, description = @desc, remark = @remark,
                               is_active = @active, updated_by = @user
                WHERE id = @id
                """,
                ("@name", name), ("@group", group), ("@color", color), ("@desc", description), ("@remark", remark),
                ("@active", input.IsActive ?? true), ("@user", userId), ("@id", id)).ExecuteNonQueryAsync();
            if (n == 0 && !(await LoadAsync(conn, null)).ContainsKey(id)) throw new ApiException(404, "标签不存在");
            return (await ListAsync(conn, await Access.LoadAsync(conn, me))).First(t => t.Id == id);
        }
        catch (MySqlException ex) when (ex.IsDuplicateKey("uk_tag_name"))
        {
            throw new ValidationException("name", $"已有名为「{name}」的标签");
        }
    }

    static (string Name, string? Group, string? Color, string? Description, string? Remark) Validate(TagInput input)
    {
        var errors = new List<FieldError>();
        var name = input.Name?.Trim() ?? "";
        if (!AttributeSchema.IsValidTag(name)) errors.Add(new("name", "标签名称必须为 1–64 个字符，不含换行"));
        var group = Optional(input.Group, 32, "group", "组别", errors);
        var color = input.Color?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(color)) color = null;
        else if (!ColorRegex().IsMatch(color)) errors.Add(new("color", "颜色格式应为 #rrggbb"));
        var description = Optional(input.Description, 200, "description", "描述", errors);
        var remark = Optional(input.Remark, 500, "remark", "备注", errors);
        if (errors.Count > 0) throw new ValidationException(errors);
        return (name, group, color, description, remark);
    }

    static string? Optional(string? value, int max, string field, string label, List<FieldError> errors)
    {
        var s = value?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (s.Length > max) errors.Add(new(field, $"{label}最长 {max} 个字符"));
        return s;
    }

    /// <summary>
    /// 维护时按名称取标签（契约 6.3 T3）：已有则返回它（名称按数据库排序规则比较，不区分大小写），
    /// 没有则在当前事务中新建（不分组、默认颜色）。
    /// </summary>
    internal static async Task<TagDto> FindOrCreateAsync(MySqlTransaction tx, string name, int userId)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using (var cmd = tx.Sql("SELECT id FROM tag WHERE name = @n", ("@n", name)))
            {
                if (await cmd.ExecuteScalarAsync() is { } found)
                    return (await LoadAsync(tx.Connection!, tx))[Convert.ToInt32(found)];
            }
            try
            {
                await tx.Sql("INSERT INTO tag (name, created_by, updated_by) VALUES (@n, @u, @u)", ("@n", name), ("@u", userId))
                    .ExecuteNonQueryAsync();
                var id = Convert.ToInt32(await tx.Sql("SELECT LAST_INSERT_ID()").ExecuteScalarAsync());
                return (await LoadAsync(tx.Connection!, tx))[id];
            }
            catch (MySqlException ex) when (ex.IsDuplicateKey("uk_tag_name") && attempt == 0)
            {
                // 别人同时新建了同名标签：再查一次
            }
        }
    }

    /// <summary>修改记录中保存的标签快照（契约 4.2）。</summary>
    internal static JsonObject Snapshot(TagDto t) => new() { ["name"] = t.Name, ["group"] = t.Group, ["color"] = t.Color };
}
