using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MySqlConnector;

namespace Tldb;

public sealed record CreateItemInput(string? RequestId, string? ItemCode, JsonObject? Values, string? Note);

/// <summary>
/// 一次维护：只传改动的属性。普通属性为新值，null 或空字符串表示清空；
/// 标签、附件、负责人为 {"add":[...],"remove":[...]}：标签可以是 id 或名称，附件、负责人是 id。所有者为用户 id。
/// </summary>
public sealed record MaintainInput(string? RequestId, JsonObject? Changes, string? Note);

public sealed record WriteResult(long Id, bool Duplicate, string ItemCode);

public sealed record ItemInfo(string ItemCode, string CreatedAt, string CreatedBy);

/// <summary>
/// 一条修改记录。Prev 只在全部事件中提供：这条记录所改的单值属性在它之前的值，
/// 形如 { key: { a: 属性定义, v: 值 } }（商品页由前端自己推导，契约 7.1）。
/// </summary>
public sealed record ChangeDto(
    long Id, string ItemCode, bool IsCreate, JsonObject Changes, JsonObject Defs, string? Note, string UserName, string RecordedAt,
    JsonObject? Prev = null);

public sealed record ItemRow(
    string ItemCode, string CreatedAt, string? Name, List<int> Tags, PersonDto? Owner, List<PersonDto> Members,
    string LastAt, string LastUser, int ChangeCount);

/// <summary>商品列表；Tags 为整个标签字典（带使用次数），用于显示和筛选。</summary>
public sealed record ItemPage(List<ItemRow> Items, int Total, List<TagDto> Tags);

/// <summary>
/// 商品与修改记录（维护模式）：商品 = 建档行（is_create = 1）；商品的当前状态 = 它的修改记录按顺序依次应用的结果。
/// 修改记录只追加；改错了就再维护一次。
/// </summary>
public sealed partial class ItemStore(Db db)
{
    const int MaxRows = 200;

    [GeneratedRegex("^[A-Z0-9][A-Z0-9._/-]{0,63}$")]
    private static partial Regex ItemCodeRegex();

    // ───────────────────────── 写入 ─────────────────────────

    /// <summary>建档：插入建档行（契约 9.1）。名称必填。所有者不填则为自己。输入中新出现的标签在同一事务中新建。</summary>
    public async Task<WriteResult> CreateAsync(CreateItemInput input, Me me)
    {
        var userId = me.Id;
        var requestId = RequestId(input.RequestId);
        await using var conn = await db.OpenAsync();
        if (await FindByRequestAsync(conn, requestId) is { } existing) return existing;

        var errors = new List<FieldError>();
        var itemCode = NormalizeItemCode(input.ItemCode, errors);
        var note = NormalizeNote(input.Note, errors);
        var dictionary = await AttributeStore.LoadMapAsync(conn);

        // 建档 = 从空状态出发的一次维护：数组形式的标签、附件转为 {add}
        var changes = new JsonObject();
        foreach (var (key, node) in input.Values ?? [])
        {
            if (dictionary.TryGetValue(key, out var a) && IsSet(a.Definition) && node is JsonArray arr)
                changes[key] = new JsonObject { ["add"] = arr.DeepClone(), ["remove"] = new JsonArray() };
            else
                changes[key] = node?.DeepClone();
        }
        if (AttributeSchema.IsEmpty(changes["owner"])) changes["owner"] = (long)userId;
        if (errors.Count > 0) throw new ValidationException(errors);
        var access = await Access.LoadAsync(conn, me);
        // SN 被自己看不到的商品占用：只说已被占用（契约 R6）
        var taken = new ApiException(409, access.CanSeeItem(itemCode) ? $"商品 {itemCode} 已建档" : $"SN {itemCode} 已被占用，请联系系统管理员");
        if (await ItemExistsAsync(conn, itemCode)) throw taken;

        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            var (normalized, defs) = await NormalizeAsync(tx, changes, new Dictionary<string, JsonNode>(), dictionary, access, errors);
            if (!normalized.ContainsKey("name") && !errors.Any(e => e.Field == "changes.name")) errors.Add(new("changes.name", "「名称」必填"));
            if (errors.Count > 0) throw new ValidationException(errors);
            var id = await InsertAsync(tx, requestId, itemCode, true, normalized, defs, note, userId);
            await tx.CommitAsync();
            return new(id, false, itemCode);
        }
        catch (MySqlException ex) when (ex.IsDuplicateKey("uk_item_change_create"))
        {
            await tx.RollbackAsync();
            throw taken;
        }
        catch (MySqlException ex) when (ex.IsDuplicateKey("uk_item_change_request"))
        {
            await tx.RollbackAsync();
            return (await FindByRequestAsync(conn, requestId))!;
        }
    }

    /// <summary>维护：与当前状态比较，只保存真正有变化的属性；一项都没变时报错。须是所有者、负责人或系统管理员（契约 U6）。</summary>
    public async Task<WriteResult> MaintainAsync(string rawCode, MaintainInput input, Me me)
    {
        var userId = me.Id;
        var requestId = RequestId(input.RequestId);
        await using var conn = await db.OpenAsync();
        if (await FindByRequestAsync(conn, requestId) is { } existing) return existing;

        var errors = new List<FieldError>();
        var itemCode = NormalizeItemCode(rawCode, errors);
        if (errors.Count > 0) throw new ValidationException(errors);
        var access = await Access.LoadAsync(conn, me);
        if (!access.CanSeeItem(itemCode) || !await ItemExistsAsync(conn, itemCode)) throw access.ItemNotFound(itemCode);
        if (!access.CanEditItem(itemCode)) throw new ApiException(403, "只有商品的所有者、负责人和系统管理员能维护它");

        var note = NormalizeNote(input.Note, errors);
        var dictionary = await AttributeStore.LoadMapAsync(conn);
        var current = (await LoadStatesAsync(conn, itemCode)).Single().Values.ToDictionary(kv => kv.Key, kv => kv.Value.Value);
        if (errors.Count > 0) throw new ValidationException(errors);

        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            // 新出现的标签与修改记录在同一事务内写入（契约 U5）；校验失败时一起回滚
            var (normalized, defs) = await NormalizeAsync(tx, input.Changes ?? [], current, dictionary, access, errors);
            if ((normalized.ContainsKey("owner") || normalized.ContainsKey("members")) && !access.CanManageItem(itemCode)) throw Access.ManageDenied;
            if (errors.Count == 0 && normalized.Count == 0) errors.Add(new("changes", "没有改动"));
            if (errors.Count > 0) throw new ValidationException(errors);
            var id = await InsertAsync(tx, requestId, itemCode, false, normalized, defs, note, userId);
            await tx.CommitAsync();
            return new(id, false, itemCode);
        }
        catch (MySqlException ex) when (ex.IsDuplicateKey("uk_item_change_request"))
        {
            await tx.RollbackAsync();
            return (await FindByRequestAsync(conn, requestId))!;
        }
    }

    static bool IsSet(JsonObject def) => IsSetType((string?)def["type"]);

    /// <summary>集合类型：修改记录中写增减。</summary>
    static bool IsSetType(string? type) => type is "tags" or "files" or "users";

    /// <summary>
    /// 校验并规范化改动：属性必须在字典中；已停用的属性只能清空；名称不能清空；
    /// 与当前值相同的项被去掉。返回规范化后的改动和这些属性的定义快照（标签另带所涉标签的快照）。
    /// </summary>
    static async Task<(JsonObject Changes, JsonObject Defs)> NormalizeAsync(
        MySqlTransaction tx, JsonObject input, IReadOnlyDictionary<string, JsonNode> current,
        IReadOnlyDictionary<string, AttributeDto> dictionary, Access access, List<FieldError> errors)
    {
        var userId = access.Me.Id;
        input = WithoutOwnerInMembers(input, current);
        var changes = new JsonObject();
        var defs = new JsonObject();
        foreach (var (key, node) in input)
        {
            var field = $"changes.{key}";
            if (!dictionary.TryGetValue(key, out var attr)) { errors.Add(new(field, $"属性「{key}」不存在")); continue; }
            var def = attr.Definition;
            var label = (string)def["label"]!;
            current.TryGetValue(key, out var now);

            if (IsSet(def))
            {
                // 标签、附件是集合（契约 6.3、6.4）：记录增减；已有的不再添加，本来没有的不移除；同时添加和移除的相互抵消
                if (node is not null and not JsonObject) { errors.Add(new(field, $"「{label}」的改动格式应为 {{add, remove}}")); continue; }
                var have = Ids(now);
                var isTags = (string)def["type"]! == "tags";
                var snapshot = new JsonObject();
                List<long> add, remove;
                if (isTags)
                {
                    var tags = await TagStore.LoadAsync(tx.Connection!, tx);
                    add = await ResolveTagsAsync(tx, node?["add"], tags, true, userId, label, field, errors);
                    remove = await ResolveTagsAsync(tx, node?["remove"], tags, false, userId, label, field, errors);
                    foreach (var id in add.Where(id => !have.Contains(id) && tags.TryGetValue((int)id, out var t) && !t.IsActive))
                        errors.Add(new(field, $"标签「{tags[(int)id].Name}」已停用，不能添加"));
                    foreach (var id in add.Concat(remove).Distinct())
                        if (tags.TryGetValue((int)id, out var t)) snapshot[id.ToString()] = TagStore.Snapshot(t);
                }
                else if ((string)def["type"]! == "users")
                {
                    add = Numbers(node?["add"], label, field, errors);
                    remove = Numbers(node?["remove"], label, field, errors);
                    foreach (var id in add.Except(have)) await UserStore.CheckPersonAsync(tx.Connection!, tx, id, field, label, errors);
                }
                else
                {
                    add = Numbers(node?["add"], label, field, errors);
                    remove = Numbers(node?["remove"], label, field, errors);
                    foreach (var id in await AttachmentStore.UnusableAsync(tx.Connection!, tx, access, add.Except(have).ToList()))
                        errors.Add(new(field, $"附件 {id} 不存在或没有权限"));
                }
                var both = add.Intersect(remove).ToList();
                add = add.Except(both).Where(id => !have.Contains(id)).ToList();
                remove = remove.Except(both).Where(have.Contains).ToList();
                if (add.Count > 0 && !attr.IsActive) errors.Add(new(field, $"「{label}」已停用，只能移除"));
                if (add.Count + remove.Count == 0) continue;
                changes[key] = new JsonObject { ["add"] = Array(add), ["remove"] = Array(remove) };
                var d = def.DeepClone().AsObject();
                if (isTags)
                {
                    var used = new JsonObject();
                    foreach (var id in add.Concat(remove)) used[id.ToString()] = snapshot[id.ToString()]?.DeepClone();
                    d["tags"] = used;
                }
                defs[key] = d;
                continue;
            }

            if (AttributeSchema.IsEmpty(node))
            {
                if (now is null) continue;
                if (key is "name" or "owner") { errors.Add(new(field, $"「{label}」不能清空")); continue; }
                changes[key] = null;
            }
            else
            {
                if (!attr.IsActive) { errors.Add(new(field, $"「{label}」已停用，只能清空")); continue; }
                var value = AttributeSchema.ConvertValue(def, node!, label, out var error);
                if (error is not null) { errors.Add(new(field, error)); continue; }
                if (now is not null && now.ToJsonString() == value!.ToJsonString()) continue;
                if ((string)def["type"]! == "user")
                {
                    var before = errors.Count;
                    await UserStore.CheckPersonAsync(tx.Connection!, tx, (long)value!, field, label, errors);
                    if (errors.Count > before) continue;
                }
                changes[key] = value;
            }
            defs[key] = def.DeepClone();
        }
        return (changes, defs);
    }

    /// <summary>
    /// 同一个人不同时是所有者和负责人（契约 D26、U7）：新增的负责人里去掉所有者；转交给现有负责人时，把他从负责人中移除。
    /// </summary>
    static JsonObject WithoutOwnerInMembers(JsonObject input, IReadOnlyDictionary<string, JsonNode> current)
    {
        if (!input.ContainsKey("owner") && !input.ContainsKey("members")) return input;
        var node = AttributeSchema.IsEmpty(input["owner"]) ? current.GetValueOrDefault("owner") : input["owner"];
        if (node is not JsonValue v || !v.TryGetValue<long>(out var owner)) return input;
        var result = input.DeepClone().AsObject();
        var delta = result["members"];
        if (delta is not null and not JsonObject) return result; // 格式错误，后面会报
        static bool Is(JsonNode? x, long id) => x is JsonValue n && n.GetValueKind() == JsonValueKind.Number && n.TryGetValue<long>(out var i) && i == id;
        if (delta?["add"] is JsonArray add)
            foreach (var x in add.Where(x => Is(x, owner)).ToList()) add.Remove(x);
        if (Ids(current.GetValueOrDefault("members")).Contains(owner))
        {
            if (delta is null) result["members"] = delta = new JsonObject();
            if (delta["remove"] is null) delta["remove"] = new JsonArray();
            if (delta["remove"] is JsonArray remove && !remove.Any(x => Is(x, owner))) remove.Add(owner);
        }
        return result;
    }

    static JsonArray Array(IEnumerable<long> ids) => new(ids.Select(id => (JsonNode?)id).ToArray());

    static List<long> Ids(JsonNode? node) => (node as JsonArray)?.Select(x => (long)x!).ToList() ?? [];

    /// <summary>
    /// 标签引用转为 id：数字为 id，字符串为名称（契约 6.3 T3）。
    /// 添加时名称不存在则新建；移除时名称不存在则忽略。顺序保持，重复去掉。
    /// </summary>
    static async Task<List<long>> ResolveTagsAsync(MySqlTransaction tx, JsonNode? node, Dictionary<int, TagDto> tags,
        bool create, int userId, string label, string field, List<FieldError> errors)
    {
        var list = new List<long>();
        if (node is null) return list;
        if (node is not JsonArray arr) { errors.Add(new(field, $"「{label}」的 add / remove 必须是数组")); return list; }
        foreach (var x in arr)
        {
            var kind = x?.GetValueKind();
            if (kind == JsonValueKind.Number && x!.AsValue().TryGetValue<int>(out var id))
            {
                if (tags.ContainsKey(id)) list.Add(id);
                else if (create) errors.Add(new(field, $"标签 {id} 不存在"));
                continue;
            }
            var name = kind == JsonValueKind.String ? x!.GetValue<string>().Trim() : null;
            if (!AttributeSchema.IsValidTag(name)) { errors.Add(new(field, "标签必须为 1–64 个字符，不含换行")); continue; }
            var found = tags.Values.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            if (found is null && create && errors.Count == 0)
            {
                found = await TagStore.FindOrCreateAsync(tx, name!, userId);
                tags[found.Id] = found;
            }
            if (found is not null) list.Add(found.Id);
        }
        return list.Distinct().ToList();
    }

    static List<long> Numbers(JsonNode? node, string label, string field, List<FieldError> errors)
    {
        var list = new List<long>();
        if (node is null) return list;
        if (node is not JsonArray arr) { errors.Add(new(field, $"「{label}」的 add / remove 必须是数组")); return list; }
        foreach (var x in arr)
        {
            if (x?.GetValueKind() == JsonValueKind.Number && x.AsValue().TryGetValue<long>(out var id) && id > 0) list.Add(id);
            else errors.Add(new(field, $"「{label}」的 add / remove 必须是 id"));
        }
        return list.Distinct().ToList();
    }

    static async Task<long> InsertAsync(MySqlTransaction tx, string requestId, string itemCode, bool isCreate,
        JsonObject changes, JsonObject defs, string? note, int userId)
    {
        await using var cmd = tx.Sql(
            """
            INSERT INTO item_change (request_id, item_code, is_create, changes, defs, note, user_id)
            VALUES (@req, @item, @create, @changes, @defs, @note, @user);
            SELECT LAST_INSERT_ID();
            """,
            ("@req", requestId), ("@item", itemCode), ("@create", isCreate), ("@changes", AttributeSchema.ToDbJson(changes)),
            ("@defs", AttributeSchema.ToDbJson(defs)), ("@note", note), ("@user", userId));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    static async Task<WriteResult?> FindByRequestAsync(MySqlConnection conn, string requestId)
    {
        await using var cmd = conn.Sql("SELECT id, item_code FROM item_change WHERE request_id = @r", ("@r", requestId));
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? new(r.GetInt64(0), true, r.GetString(1)) : null;
    }

    internal static async Task<bool> ItemExistsAsync(MySqlConnection conn, string itemCode) =>
        await conn.Sql("SELECT 1 FROM item_change WHERE create_key = @item", ("@item", itemCode)).ExecuteScalarAsync() is not null;

    internal static string RequestId(string? value) =>
        Guid.TryParseExact(value?.Trim(), "D", out var g)
            ? g.ToString("D")
            : throw new ValidationException("request_id", "request_id 必须是 UUID");

    public static string NormalizeItemCode(string? value, List<FieldError> errors)
    {
        var code = value?.Trim().ToUpperInvariant() ?? "";
        if (!ItemCodeRegex().IsMatch(code))
            errors.Add(new("item_code", "SN 只能包含字母、数字和 . _ / -，以字母或数字开头，最长 64 位"));
        return code;
    }

    static string? NormalizeNote(string? value, List<FieldError> errors)
    {
        var note = value?.Trim();
        if (string.IsNullOrEmpty(note)) return null;
        if (note.Length > 500) errors.Add(new("note", "说明最长 500 字"));
        return note;
    }

    // ───────────────────────── 读取 ─────────────────────────

    public async Task<ItemInfo?> GetAsync(string itemCode)
    {
        await using var conn = await db.OpenAsync();
        await using var cmd = conn.Sql(
            """
            SELECT c.item_code, c.recorded_at, u.display_name
            FROM item_change c JOIN app_user u ON u.id = c.user_id
            WHERE c.create_key = @item
            """, ("@item", itemCode));
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? new(r.GetString(0), AttributeSchema.FormatUtc(r.GetUtc(1)), r.GetString(2)) : null;
    }

    const string ChangeColumns =
        """
        SELECT c.id, c.item_code, c.is_create, c.changes, c.defs, c.note, u.display_name, c.recorded_at
        FROM item_change c JOIN app_user u ON u.id = c.user_id
        """;

    /// <summary>一个商品的全部修改记录，新的在前。</summary>
    public async Task<List<ChangeDto>> HistoryAsync(string itemCode)
    {
        await using var conn = await db.OpenAsync();
        return await QueryChangesAsync(conn, $"{ChangeColumns} WHERE c.item_code = @item ORDER BY c.id DESC", ("@item", itemCode));
    }

    /// <summary>全部事件中的修改记录部分（契约 11.2）：位于游标 (时间, 来源, id) 之前的，按时间倒序。修改记录的来源为 1。</summary>
    internal static Task<List<ChangeDto>> ChangesBeforeAsync(MySqlConnection conn, Access access, DateTime? t, int src, long id, int limit)
    {
        var (visible, args) = access.ItemFilter("c.item_code");
        return QueryChangesAsync(conn,
            $"""
            {ChangeColumns}
            WHERE {visible} AND (@t IS NULL OR c.recorded_at < @t OR (c.recorded_at = @t AND (1 < @s OR (1 = @s AND c.id < @id))))
            ORDER BY c.recorded_at DESC, c.id DESC LIMIT @limit
            """,
            [("@t", t), ("@s", src), ("@id", id), ("@limit", limit), .. args]);
    }

    /// <summary>
    /// 为全部事件中的修改记录附上旧值：取这些记录所属商品的全部修改记录按顺序推导，
    /// 记下每条记录所改的单值属性在它之前的值和当时的定义。标签、附件、负责人记录的是增减，本身就看得出变化，不需要旧值。
    /// </summary>
    internal static async Task<List<ChangeDto>> WithPrevAsync(MySqlConnection conn, List<ChangeDto> page)
    {
        var codes = page.Select(c => c.ItemCode).Distinct().ToList();
        if (codes.Count == 0) return page;
        var all = await QueryChangesAsync(conn,
            $"{ChangeColumns} WHERE c.item_code IN ({string.Join(", ", codes.Select((_, i) => $"@c{i}"))}) ORDER BY c.id",
            codes.Select((c, i) => ($"@c{i}", (object?)c)).ToArray());
        var wanted = page.Select(c => c.Id).ToHashSet();
        var prevs = new Dictionary<long, JsonObject>();
        var cur = new Dictionary<string, Dictionary<string, (JsonNode? Def, JsonNode Value)>>();
        foreach (var c in all)
        {
            if (!cur.TryGetValue(c.ItemCode, out var state)) cur[c.ItemCode] = state = [];
            var prev = new JsonObject();
            foreach (var (key, value) in c.Changes)
            {
                var type = c.Defs[key]?["type"]?.GetValue<string>();
                if (IsSetType(type)) continue;
                if (state.TryGetValue(key, out var old))
                    prev[key] = new JsonObject { ["a"] = old.Def?.DeepClone(), ["v"] = old.Value.DeepClone() };
                if (value is null) state.Remove(key);
                else state[key] = (c.Defs[key], value);
            }
            if (wanted.Contains(c.Id) && prev.Count > 0) prevs[c.Id] = prev;
        }
        return page.Select(c => prevs.TryGetValue(c.Id, out var p) ? c with { Prev = p } : c).ToList();
    }

    /// <summary>商品的当前名称。itemCode 为空时取全部商品。</summary>
    internal static async Task<Dictionary<string, string?>> NamesAsync(MySqlConnection conn, string? itemCode) =>
        (await LoadStatesAsync(conn, itemCode)).ToDictionary(s => s.ItemCode, s => TextOf(s, "name"));

    static async Task<List<ChangeDto>> QueryChangesAsync(MySqlConnection conn, string sql, params (string, object?)[] args)
    {
        var list = new List<ChangeDto>();
        await using var cmd = conn.Sql(sql, args);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new(r.GetInt64(0), r.GetString(1), r.GetBoolean(2), ParseObject(r.GetString(3)), ParseObject(r.GetString(4)),
                r.GetStringOrNull(5), r.GetString(6), AttributeSchema.FormatUtc(r.GetUtc(7))));
        return list;
    }

    /// <summary>SN 提示：只含自己能看到的；editable = true 时只含能改的（绑定工单用，契约 G11）。</summary>
    public async Task<List<string>> SuggestAsync(string? q, Me me, bool editable)
    {
        var list = new List<string>();
        await using var conn = await db.OpenAsync();
        var (visible, args) = (await Access.LoadAsync(conn, me)).ItemFilter("create_key", editable);
        await using var cmd = conn.Sql(
            $"""
            SELECT create_key FROM item_change WHERE create_key LIKE CONCAT('%', @q, '%') AND {visible}
            ORDER BY create_key LIKE CONCAT(@q, '%') DESC, create_key LIMIT 20
            """, [("@q", EscapeLike(q?.Trim().ToUpperInvariant() ?? "")), .. args]);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(r.GetString(0));
        return list;
    }

    static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>一个属性的当前值，以及最后设置它的那条记录中的属性定义。</summary>
    internal sealed record Current(JsonNode Value, JsonObject Definition);

    internal sealed class State
    {
        public required string ItemCode;
        public required string CreatedAt;
        public readonly Dictionary<string, Current> Values = [];
        public string LastAt = "";
        public string LastUser = "";
        public int Count;

        public List<int> Tags => Set("tags");
        public List<int> Members => Set("members");
        public int? Owner => (int?)Values.GetValueOrDefault("owner")?.Value;

        List<int> Set(string key) => Ids(Values.GetValueOrDefault(key)?.Value).Select(id => (int)id).ToList();
    }

    /// <summary>依次应用修改记录得到商品的当前状态（契约 7.1）。itemCode 为空时计算全部商品。</summary>
    internal static async Task<List<State>> LoadStatesAsync(MySqlConnection conn, string? itemCode)
    {
        var states = new Dictionary<string, State>();
        await using var cmd = conn.Sql(
            $"""
            SELECT c.item_code, c.is_create, c.changes, c.defs, c.recorded_at, u.display_name
            FROM item_change c JOIN app_user u ON u.id = c.user_id
            {(itemCode is null ? "" : "WHERE c.item_code = @item")}
            ORDER BY c.item_code, c.id
            """, ("@item", itemCode));
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var code = r.GetString(0);
            var at = AttributeSchema.FormatUtc(r.GetUtc(4));
            if (!states.TryGetValue(code, out var s))
                states[code] = s = new State { ItemCode = code, CreatedAt = at };
            var defs = ParseObject(r.GetString(3));
            foreach (var (key, value) in ParseObject(r.GetString(2)))
            {
                var def = defs[key] as JsonObject ?? new JsonObject { ["key"] = key, ["label"] = key, ["type"] = "text" };
                if (value is JsonObject delta && IsSet(def))
                {
                    var ids = Ids(s.Values.GetValueOrDefault(key)?.Value);
                    foreach (var id in Ids(delta["remove"])) ids.Remove(id);
                    foreach (var id in Ids(delta["add"])) if (!ids.Contains(id)) ids.Add(id);
                    if (ids.Count == 0) s.Values.Remove(key);
                    else s.Values[key] = new(Array(ids), def);
                }
                else if (value is null) s.Values.Remove(key);
                else s.Values[key] = new(value.DeepClone(), def);
            }
            s.LastAt = at;
            s.LastUser = r.GetString(5);
            s.Count++;
        }
        return states.Values.ToList();
    }

    /// <summary>每个标签当前被多少个商品使用（只计能看到的商品）。</summary>
    internal static async Task<Dictionary<int, int>> TagCountsAsync(MySqlConnection conn, Access access) =>
        Counts((await LoadStatesAsync(conn, null)).Where(s => access.CanSeeItem(s.ItemCode)));

    static Dictionary<int, int> Counts(IEnumerable<State> states) =>
        states.SelectMany(s => s.Tags).GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());

    /// <summary>修改记录中涉及的附件 id（增或减）。</summary>
    internal static IEnumerable<long> AttachmentIds(IEnumerable<ChangeDto> changes) =>
        changes.SelectMany(c => c.Changes
            .Where(kv => (string?)c.Defs[kv.Key]?["type"] == "files" && kv.Value is JsonObject)
            .SelectMany(kv => Ids(kv.Value!["add"]).Concat(Ids(kv.Value!["remove"]))));

    /// <summary>修改记录中涉及的用户（所有者、负责人），用于显示名字。</summary>
    internal static async Task<Dictionary<int, string>> PeopleAsync(MySqlConnection conn, IReadOnlyCollection<ChangeDto> changes)
    {
        var ids = changes.SelectMany(c => c.Changes.Concat(c.Prev?.Select(p => new KeyValuePair<string, JsonNode?>(p.Key, p.Value?["v"])) ?? [])
            .Where(kv => kv.Key is "owner" or "members")
            .SelectMany(kv => kv.Value switch
            {
                JsonObject d => Ids(d["add"]).Concat(Ids(d["remove"])),
                JsonValue v when v.TryGetValue<long>(out var id) => [id],
                _ => [],
            })).Select(id => (int)id).ToHashSet();
        return ids.Count == 0 ? [] : (await UserStore.NamesAsync(conn)).Where(kv => ids.Contains(kv.Key)).ToDictionary();
    }

    /// <summary>商品列表（契约 9.3）：只含自己能看到的；q 匹配 SN 片段和所有属性当前值的显示文字（标签、所有者、负责人按当前名称）；可按标签 id 筛选。按最近修改倒序。</summary>
    public async Task<ItemPage> ListAsync(string? q, string? tag, Me me)
    {
        List<State> all;
        Dictionary<int, TagDto> tags;
        Dictionary<int, string> names;
        await using (var conn = await db.OpenAsync())
        {
            var access = await Access.LoadAsync(conn, me);
            all = (await LoadStatesAsync(conn, null)).Where(s => access.CanSeeItem(s.ItemCode)).ToList();
            names = await UserStore.NamesAsync(conn);
            tags = await TagStore.LoadAsync(conn, null);
        }

        var keyword = q?.Trim();
        IEnumerable<State> rows = all;
        if (!string.IsNullOrEmpty(keyword))
            rows = rows.Where(x => SearchText(x, tags, names).Contains(keyword, StringComparison.CurrentCultureIgnoreCase));
        if (!string.IsNullOrWhiteSpace(tag))
            rows = int.TryParse(tag.Trim(), out var tagId) ? rows.Where(x => x.Tags.Contains(tagId)) : [];

        PersonDto Person(int id) => new(id, names.GetValueOrDefault(id) ?? "");
        var list = rows.OrderByDescending(x => x.LastAt, StringComparer.Ordinal).ToList();
        return new(list.Take(MaxRows).Select(x => new ItemRow(x.ItemCode, x.CreatedAt, TextOf(x, "name"),
            x.Tags, x.Owner is { } o ? Person(o) : null, x.Members.Select(Person).ToList(), x.LastAt, x.LastUser, x.Count)).ToList(), list.Count, TagStore.WithCounts(tags, Counts(all)));
    }

    static string? TextOf(State s, string key) =>
        s.Values.TryGetValue(key, out var c) ? DisplayText(c.Definition, c.Value) : null;

    static string SearchText(State s, IReadOnlyDictionary<int, TagDto> tags, IReadOnlyDictionary<int, string> names) =>
        string.Join("\n", s.Values
            .Where(kv => kv.Key != "owner" && !IsSet(kv.Value.Definition))
            .Select(kv => DisplayText(kv.Value.Definition, kv.Value.Value))
            .Concat(s.Tags.Select(id => tags.GetValueOrDefault(id)?.Name ?? ""))
            .Concat(s.Members.Append(s.Owner ?? 0).Select(id => names.GetValueOrDefault(id) ?? ""))
            .Prepend(s.ItemCode));

    static string ValueText(JsonNode v) => v.GetValueKind() switch
    {
        JsonValueKind.String => v.GetValue<string>(),
        JsonValueKind.Array => string.Join(" ", v.AsArray().Select(x => x is null ? "" : ValueText(x))),
        _ => v.ToJsonString(),
    };

    static string DisplayText(JsonObject attr, JsonNode v)
    {
        var raw = ValueText(v);
        if (AttributeSchema.Str(attr, "type") == "select" && attr["options"] is JsonArray options)
            return options.OfType<JsonObject>().FirstOrDefault(o => AttributeSchema.Str(o, "value") == raw) is { } o
                ? AttributeSchema.Str(o, "label") ?? raw : raw;
        return raw;
    }

    static JsonObject ParseObject(string json) => JsonNode.Parse(json) as JsonObject ?? [];
}
