using System.Text.Json.Nodes;
using MySqlConnector;

namespace Tldb;

/// <summary>字典中的一个属性。Definition 是完整定义（契约 6.2）：key、label、type 加类型专属设置。</summary>
public sealed record AttributeDto(
    string Key, JsonObject Definition, int SortOrder, bool IsActive, bool IsSystem, string UpdatedAt, string UpdatedBy);

/// <summary>保存字典时的一行：完整定义 + 是否启用。数组顺序即显示顺序。</summary>
public sealed record AttributeInput(JsonObject? Definition, bool? IsActive);

/// <summary>在维护表单里新增属性：只需名称和类型，key 自动生成。</summary>
public sealed record NewAttributeInput(string? Label, string? Type, JsonObject? Settings);

/// <summary>属性字典：可修改、可停用，不可删除；key 和类型创建后不可改。</summary>
public sealed class AttributeStore(Db db)
{
    /// <summary>新增一个属性，加入全局字典，排在最后。</summary>
    public async Task<AttributeDto> CreateAsync(NewAttributeInput input, int userId)
    {
        var label = input.Label?.Trim() ?? "";
        await using var conn = await db.OpenAsync();
        var current = await LoadAsync(conn);
        if (current.Any(a => (string?)a.Definition["label"] == label))
            throw new ValidationException("label", $"已有名为「{label}」的属性");

        var n = 1;
        string key;
        do key = $"attr_{n++}"; while (current.Any(a => a.Key == key));

        if (AttributeSchema.IsBuiltInType(input.Type)) throw new ValidationException("label", "标签、附件、用户类型只用于基本属性");
        var def = new JsonObject { ["key"] = key, ["label"] = label, ["type"] = input.Type };
        if (input.Settings is not null)
            foreach (var (k, v) in input.Settings)
                if (k is not ("key" or "label" or "type")) def[k] = v?.DeepClone();
        JsonObject normalized;
        try { normalized = AttributeSchema.Normalize(new JsonArray(def))[0]!.AsObject(); }
        catch (ValidationException ex) { throw new ValidationException(ex.Errors.Select(e => new FieldError("label", e.Message)).ToList()); }

        var settings = new JsonObject();
        foreach (var (k, v) in normalized)
            if (k is not ("key" or "label" or "type")) settings[k] = v?.DeepClone();
        await conn.Sql(
            """
            INSERT INTO attribute_def (attr_key, label, type, settings, sort_order, created_by, updated_by)
            VALUES (@key, @label, @type, @settings, @sort, @user, @user)
            """,
            ("@key", key), ("@label", label), ("@type", (string)normalized["type"]!), ("@settings", AttributeSchema.ToDbJson(settings)),
            ("@sort", (current.Count == 0 ? 0 : current.Max(a => a.SortOrder)) + 10), ("@user", userId)).ExecuteNonQueryAsync();
        return (await LoadAsync(conn)).First(a => a.Key == key);
    }

    public async Task<List<AttributeDto>> ListAsync()
    {
        await using var conn = await db.OpenAsync();
        return await LoadAsync(conn);
    }

    public static async Task<List<AttributeDto>> LoadAsync(MySqlConnection conn)
    {
        var list = new List<AttributeDto>();
        await using var cmd = conn.Sql(
            """
            SELECT a.attr_key, a.label, a.type, a.settings, a.sort_order, a.is_active, a.is_system, a.updated_at, u.display_name
            FROM attribute_def a JOIN app_user u ON u.id = a.updated_by
            ORDER BY a.sort_order, a.attr_key
            """);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var def = new JsonObject { ["key"] = r.GetString(0), ["label"] = r.GetString(1), ["type"] = r.GetString(2) };
            if (JsonNode.Parse(r.GetString(3)) is JsonObject settings)
                foreach (var (k, v) in settings) def[k] = v?.DeepClone();
            list.Add(new(r.GetString(0), def, r.GetInt32(4), r.GetBoolean(5), r.GetBoolean(6),
                AttributeSchema.FormatUtc(r.GetUtc(7)), r.GetString(8)));
        }
        return list;
    }

    public static async Task<Dictionary<string, AttributeDto>> LoadMapAsync(MySqlConnection conn) =>
        (await LoadAsync(conn)).ToDictionary(a => a.Key);

    /// <summary>
    /// 整体保存字典（A1–A5）：新 key 插入，已有 key 更新名称、设置、启停；数组顺序即排序。
    /// 已有属性不能缺席（不可删除），类型不可改，系统属性不可停用。
    /// </summary>
    public async Task<List<AttributeDto>> SaveAllAsync(List<AttributeInput>? input, int userId)
    {
        input ??= [];
        var errors = new List<FieldError>();
        var defs = new JsonArray(input.Select(x => (JsonNode?)x.Definition?.DeepClone()).ToArray());
        JsonArray normalized;
        try { normalized = AttributeSchema.Normalize(defs); }
        catch (ValidationException ex) { throw new ValidationException(ex.Errors); }

        await using var conn = await db.OpenAsync();
        var current = await LoadMapAsync(conn);
        var seen = new HashSet<string>();
        for (var i = 0; i < normalized.Count; i++)
        {
            var def = normalized[i]!.AsObject();
            var key = (string)def["key"]!;
            seen.Add(key);
            if (current.TryGetValue(key, out var old))
            {
                if ((string)old.Definition["type"]! != (string)def["type"]!)
                    errors.Add(new($"attributes[{i}]", $"属性「{old.Definition["label"]}」的类型不能修改，需要换类型请新建属性"));
                if (old.IsSystem && input[i].IsActive == false)
                    errors.Add(new($"attributes[{i}]", $"「{old.Definition["label"]}」是基本属性，不能停用"));
            }
            else if (AttributeSchema.IsBuiltInType((string)def["type"]!))
                errors.Add(new($"attributes[{i}]", "标签、附件、用户类型只用于基本属性"));
        }
        foreach (var dup in normalized.Select(d => (string)d!["label"]!).GroupBy(l => l).Where(g => g.Count() > 1))
            errors.Add(new("attributes", $"属性名称「{dup.Key}」重复"));
        foreach (var key in current.Keys.Where(k => !seen.Contains(k)))
            errors.Add(new("attributes", $"属性「{current[key].Definition["label"]}」不能删除，不再使用请停用"));
        if (errors.Count > 0) throw new ValidationException(errors);

        await using var tx = await conn.BeginTransactionAsync();
        for (var i = 0; i < normalized.Count; i++)
        {
            var def = normalized[i]!.AsObject();
            var key = (string)def["key"]!;
            var settings = new JsonObject();
            foreach (var (k, v) in def)
                if (k is not ("key" or "label" or "type")) settings[k] = v?.DeepClone();
            var active = input[i].IsActive ?? true;
            var sort = (i + 1) * 10;

            if (current.TryGetValue(key, out var old))
            {
                if (old.Definition.ToJsonString() == def.ToJsonString() && old.IsActive == active && old.SortOrder == sort) continue;
                await tx.Sql(
                    """
                    UPDATE attribute_def SET label = @label, settings = @settings, sort_order = @sort, is_active = @active, updated_by = @user
                    WHERE attr_key = @key
                    """,
                    ("@label", (string)def["label"]!), ("@settings", AttributeSchema.ToDbJson(settings)), ("@sort", sort),
                    ("@active", active), ("@user", userId), ("@key", key)).ExecuteNonQueryAsync();
            }
            else
            {
                await tx.Sql(
                    """
                    INSERT INTO attribute_def (attr_key, label, type, settings, sort_order, is_active, created_by, updated_by)
                    VALUES (@key, @label, @type, @settings, @sort, @active, @user, @user)
                    """,
                    ("@key", key), ("@label", (string)def["label"]!), ("@type", (string)def["type"]!),
                    ("@settings", AttributeSchema.ToDbJson(settings)), ("@sort", sort), ("@active", active), ("@user", userId))
                    .ExecuteNonQueryAsync();
            }
        }
        await tx.CommitAsync();
        return await LoadAsync(conn);
    }
}
