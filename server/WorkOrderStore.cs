using System.Globalization;
using System.Text.Json.Nodes;
using MySqlConnector;

namespace Tldb;

/// <summary>
/// 创建工单。AssigneeId 为所有者，不填则为自己；Members 为负责人。
/// Done = true 表示创建时即已完成：同一事务里紧接着写一条关闭事件，结论为 Conclusion（必填）。
/// </summary>
public sealed record CreateWorkOrderInput(
    string? RequestId, string? Title, string? Severity, string? Deadline, string? ItemCode, string? Summary, List<long>? Attachments,
    int? AssigneeId, bool? Done, string? Conclusion, List<int>? Members);

/// <summary>负责人的增减。</summary>
public sealed record MembersInput(List<int>? Add, List<int>? Remove);

/// <summary>更新或关闭：action 为 update / close。更新时标题、严重程度、截止日期、所有者、负责人选填（空 = 不变），简介必填；关闭只填简介。都可以附带附件。</summary>
public sealed record WorkOrderEventInput(
    string? RequestId, string? Action, string? Title, string? Severity, string? Deadline, string? Summary, List<long>? Attachments,
    int? AssigneeId, MembersInput? Members);

/// <summary>一条工单事件中负责人的增减。</summary>
public sealed record MembersChangeDto(List<PersonDto> Add, List<PersonDto> Remove);

public sealed record WorkOrderWriteResult(long Id, bool Duplicate, string WoId);

/// <summary>
/// 一条工单事件。Title、Severity、Deadline、AssigneeName 为这条事件设置的值（没改则为空）；WoTitle、ItemCode 为工单的当前标题和绑定的商品。
/// Old 为更新事件所改各项在这条事件之前的值（契约 7.2）；创建、关闭事件为空。
/// </summary>
public sealed record WorkOrderEventDto(
    long Id, string WoId, string WoNo, string WoTitle, string Action, string? ItemCode,
    string? Title, string? Severity, string? Deadline, string? Summary, List<long> Attachments,
    int? AssigneeId, string? AssigneeName, MembersChangeDto? Members,
    string UserName, string RecordedAt, WorkOrderOldDto? Old);

/// <summary>更新事件所改各项的旧值：只有这条事件改了的项才有值（截止日期原来没有时为空）。</summary>
public sealed record WorkOrderOldDto(string? Title, string? Severity, string? Deadline, string? AssigneeName);

/// <summary>工单的当前状态（契约 7.2），全部从事件推导。Assignee 为所有者。CanEdit、CanManage 为当前用户的权限（契约 10.3）。</summary>
public sealed record WorkOrderDto(
    string WoId, string WoNo, string Title, string Severity, string? Deadline, string? ItemCode, string? ItemName,
    int AssigneeId, string AssigneeName, List<PersonDto> Members,
    string Status, string? Summary, string CreatedAt, string CreatedBy, string LastAt, string LastUser, int EventCount,
    bool CanEdit, bool CanManage);

public sealed record WorkOrderPage(List<WorkOrderDto> WorkOrders, int Total);

/// <summary>单个工单；Attachments 为事件所附附件的元数据。</summary>
public sealed record WorkOrderView(WorkOrderDto WorkOrder, List<WorkOrderEventDto> Events, Dictionary<long, AttachmentMeta> Attachments);

/// <summary>事件 = 商品的修改记录或工单事件（契约 D23），按时间合并。</summary>
public sealed record EventDto(string Type, string RecordedAt, ChangeDto? Change, WorkOrderEventDto? WorkOrder);

/// <summary>一页事件；Attachments 为这一页涉及的附件的元数据，People 为商品的修改记录涉及的用户的名字。</summary>
public sealed record EventPage(List<EventDto> Events, string? NextBefore, Dictionary<long, AttachmentMeta> Attachments,
    Dictionary<int, string> People);

/// <summary>
/// 工单（契约 5.5、7.2、9.4）：表 work_order 每行一条工单事件，只追加。
/// 工单的标题、严重程度、截止日期、状态都从它的事件推导。
/// </summary>
public sealed class WorkOrderStore(Db db)
{
    public static readonly string[] Severities = ["normal", "urgent", "critical"];
    const int MaxRows = 200;

    // ───────────────────────── 写入 ─────────────────────────

    public async Task<WorkOrderWriteResult> CreateAsync(CreateWorkOrderInput input, Me me)
    {
        var userId = me.Id;
        var done = input.Done == true;
        var requestId = ItemStore.RequestId(input.RequestId);
        await using var conn = await db.OpenAsync();
        if (await FindByRequestAsync(conn, requestId) is { } existing) return existing;

        var access = await Access.LoadAsync(conn, me);
        var errors = new List<FieldError>();
        var title = Title(input.Title, errors) ?? Required(errors, "title", "标题必填");
        var severity = Severity(input.Severity, errors) ?? Required(errors, "severity", "严重程度必填");
        var deadline = Deadline(input.Deadline, errors);
        var summary = Summary(input.Summary, errors);
        var conclusion = done ? Summary(input.Conclusion, errors, "conclusion") ?? Required(errors, "conclusion", "已完成的工单请填写结论") : null;
        var attachments = await AttachmentsAsync(conn, access, input.Attachments, errors);
        var assignee = input.AssigneeId ?? userId;
        await UserStore.CheckPersonAsync(conn, null, assignee, "assignee_id", "所有者", errors);
        var members = (input.Members ?? []).Distinct().Where(id => id != assignee).ToList();
        foreach (var id in members) await UserStore.CheckPersonAsync(conn, null, id, "members", "负责人", errors);
        string? itemCode = null;
        if (!string.IsNullOrWhiteSpace(input.ItemCode))
        {
            itemCode = ItemStore.NormalizeItemCode(input.ItemCode, errors);
            if (errors.Count == 0)
            {
                // 须能改这个商品（契约 G11）：只因工单才看得到的，不能再为它建工单
                if (!access.CanSeeItem(itemCode) || !await ItemStore.ItemExistsAsync(conn, itemCode))
                    errors.Add(new("item_code", access.ItemNotFound(itemCode).Message));
                else if (!access.CanEditItem(itemCode))
                    errors.Add(new("item_code", "只有商品的所有者、负责人和系统管理员能为它建工单"));
            }
        }
        if (errors.Count > 0) throw new ValidationException(errors);

        var woId = Guid.NewGuid().ToString("D");
        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            var id = await InsertAsync(conn, tx, requestId, woId, "create", itemCode, title, severity, deadline, summary, attachments, assignee, MembersJson(members, []), userId);
            // 创建即完成：紧接着写关闭事件（新的请求号；重试时按创建的请求号去重，不会重复关闭）
            if (done)
                await InsertAsync(conn, tx, Guid.NewGuid().ToString("D"), woId, "close", null, null, null, null, conclusion, null, null, null, userId);
            await tx.CommitAsync();
            return new(id, false, woId);
        }
        catch (MySqlException ex) when (ex.IsDuplicateKey("uk_work_order_request"))
        {
            await tx.RollbackAsync();
            return (await FindByRequestAsync(conn, requestId))!;
        }
    }

    public async Task<WorkOrderWriteResult> AddEventAsync(string rawWoId, WorkOrderEventInput input, Me me)
    {
        var userId = me.Id;
        var requestId = ItemStore.RequestId(input.RequestId);
        var woId = WoId(rawWoId);
        await using var conn = await db.OpenAsync();
        if (await FindByRequestAsync(conn, requestId) is { } existing) return existing;

        var access = await Access.LoadAsync(conn, me);
        if (!access.CanSeeOrder(woId)) throw access.OrderNotFound;
        if (!access.CanEditOrder(woId)) throw new ApiException(403, "只有工单的所有者、负责人和系统管理员能更新它");

        var errors = new List<FieldError>();
        var action = input.Action?.Trim();
        if (action is not ("update" or "close")) throw new ValidationException("action", "action 必须是 update 或 close");
        var title = Title(input.Title, errors);
        var severity = Severity(input.Severity, errors);
        var deadline = Deadline(input.Deadline, errors);
        var summary = Summary(input.Summary, errors) ?? Required(errors, "summary", action == "close" ? "关闭时请填写结论" : "请填写最新状态");
        var attachments = await AttachmentsAsync(conn, access, input.Attachments, errors);
        var add = (input.Members?.Add ?? []).Distinct().ToList();
        var remove = (input.Members?.Remove ?? []).Distinct().ToList();
        if (action == "close" && ((title ?? severity ?? deadline) is not null || input.AssigneeId is not null || add.Count + remove.Count > 0))
            errors.Add(new("action", "关闭时只填写简介"));
        // 与当前相同的不检查：现有的所有者、负责人可能已停用，不影响改别的
        if (errors.Count > 0) throw new ValidationException(errors);
        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            // 锁定创建行（契约 G5），同一工单的更新和关闭依次进行
            if (await tx.Sql("SELECT id FROM work_order WHERE create_key = @w FOR UPDATE", ("@w", woId)).ExecuteScalarAsync() is null)
                throw access.OrderNotFound;
            var (states, _) = await LoadAsync(conn, tx, "c.wo_id = @w", ("@w", woId));
            var wo = states[woId];
            if (wo.Closed) throw new ApiException(409, "工单已关闭，不能再更新");

            // 与当前值相同的视为未改
            if (title == wo.Title) title = null;
            if (severity == wo.Severity) severity = null;
            if (deadline is not null && deadline == wo.Deadline) deadline = null;
            var assignee = input.AssigneeId == wo.AssigneeId ? null : input.AssigneeId;

            // 负责人：去掉没有变化的；同一个人不同时是所有者和负责人（契约 U7）
            var owner = assignee ?? wo.AssigneeId;
            var both = add.Intersect(remove).ToList();
            add = add.Except(both).Where(id => id != owner && !wo.Members.Contains(id)).ToList();
            remove = remove.Except(both).Where(wo.Members.Contains).ToList();
            if (wo.Members.Contains(owner) && !remove.Contains(owner)) remove.Add(owner);
            if (assignee is not null || add.Count + remove.Count > 0)
            {
                if (me.Role != Roles.Admin && wo.AssigneeId != me.Id) throw Access.ManageDenied;
                if (assignee is { } to) await UserStore.CheckPersonAsync(conn, tx, to, "assignee_id", "所有者", errors);
                foreach (var m in add) await UserStore.CheckPersonAsync(conn, tx, m, "members", "负责人", errors);
                if (errors.Count > 0) throw new ValidationException(errors);
            }

            var id = await InsertAsync(conn, tx, requestId, woId, action, null, title, severity, deadline, summary, attachments, assignee, MembersJson(add, remove), userId);
            await tx.CommitAsync();
            return new(id, false, woId);
        }
        catch (MySqlException ex) when (ex.IsDuplicateKey("uk_work_order_request"))
        {
            await tx.RollbackAsync();
            return (await FindByRequestAsync(conn, requestId))!;
        }
        catch (MySqlException ex) when (ex.IsDuplicateKey("uk_work_order_close") || ex.Message.Contains("work order is closed"))
        {
            await tx.RollbackAsync();
            throw new ApiException(409, "工单已关闭，不能再更新");
        }
    }

    static string Required(List<FieldError> errors, string field, string message)
    {
        errors.Add(new(field, message));
        return "";
    }

    static string? Title(string? value, List<FieldError> errors)
    {
        var s = value?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (s.Length > 100) errors.Add(new("title", "标题最长 100 字"));
        return s;
    }

    static string? Severity(string? value, List<FieldError> errors)
    {
        var s = value?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (!Severities.Contains(s)) errors.Add(new("severity", "严重程度只能是 一般、紧急、特急"));
        return s;
    }

    static string? Deadline(string? value, List<FieldError> errors)
    {
        var s = value?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (!DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            errors.Add(new("deadline", "截止日期格式应为 yyyy-MM-dd"));
            return null;
        }
        return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    static string? Summary(string? value, List<FieldError> errors, string field = "summary")
    {
        var s = value?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (s.Length > 500) errors.Add(new(field, field == "summary" ? "简介最长 500 字" : "结论最长 500 字"));
        return s;
    }

    static JsonObject? MembersJson(List<int> add, List<int> remove) => add.Count + remove.Count == 0 ? null : new()
    {
        ["add"] = new JsonArray(add.Select(id => (JsonNode?)id).ToArray()),
        ["remove"] = new JsonArray(remove.Select(id => (JsonNode?)id).ToArray()),
    };

    /// <summary>附件 id：去重，必须存在且有权查看（契约 W7）。没有附件时返回 null。</summary>
    static async Task<List<long>?> AttachmentsAsync(MySqlConnection conn, Access access, List<long>? ids, List<FieldError> errors)
    {
        var list = ids?.Distinct().ToList() ?? [];
        if (list.Count == 0) return null;
        if (list.Count > 20) errors.Add(new("attachments", "一次最多 20 个附件"));
        foreach (var id in await AttachmentStore.UnusableAsync(conn, null, access, list))
            errors.Add(new("attachments", $"附件 {id} 不存在或没有权限"));
        return list;
    }

    static string WoId(string? value) =>
        Guid.TryParseExact(value?.Trim(), "D", out var g) ? g.ToString("D") : throw new ApiException(404, "工单不存在");

    static async Task<long> InsertAsync(MySqlConnection conn, MySqlTransaction? tx, string requestId, string woId, string action,
        string? itemCode, string? title, string? severity, string? deadline, string? summary, List<long>? attachments,
        int? assigneeId, JsonObject? members, int userId)
    {
        const string sql =
            """
            INSERT INTO work_order (request_id, wo_id, action, item_code, title, severity, deadline, summary, attachments, assignee_id, members, user_id)
            VALUES (@req, @wo, @action, @item, @title, @severity, @deadline, @summary, @attachments, @assignee, @members, @user);
            SELECT LAST_INSERT_ID();
            """;
        (string, object?)[] args =
        [
            ("@req", requestId), ("@wo", woId), ("@action", action), ("@item", itemCode), ("@title", title),
            ("@severity", severity), ("@deadline", deadline), ("@summary", summary),
            ("@attachments", attachments is null ? null : AttributeSchema.ToDbJson(new JsonArray(attachments.Select(id => (JsonNode?)id).ToArray()))),
            ("@assignee", assigneeId), ("@members", members is null ? null : AttributeSchema.ToDbJson(members)), ("@user", userId),
        ];
        await using var cmd = tx is null ? conn.Sql(sql, args) : tx.Sql(sql, args);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    static async Task<WorkOrderWriteResult?> FindByRequestAsync(MySqlConnection conn, string requestId)
    {
        await using var cmd = conn.Sql("SELECT id, wo_id FROM work_order WHERE request_id = @r", ("@r", requestId));
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? new(r.GetInt64(0), true, r.GetString(1)) : null;
    }

    // ───────────────────────── 读取 ─────────────────────────

    sealed class State
    {
        public required string WoId;
        public string? ItemCode;
        public string Title = "";
        public string Severity = "normal";
        public string? Deadline;
        public string? Summary;
        public int AssigneeId;
        public string AssigneeName = "";
        public readonly List<int> Members = [];
        public bool Closed;
        public string CreatedAt = "";
        public string CreatedBy = "";
        public string LastAt = "";
        public string LastUser = "";
        public int Count;
        public readonly List<string> Texts = []; // 检索用：历次标题和简介
        public readonly Dictionary<long, WorkOrderOldDto> Olds = []; // 更新事件 id → 所改各项的旧值
    }

    sealed record Raw(long Id, string WoId, string Action, string? ItemCode, string? Title, string? Severity,
        string? Deadline, string? Summary, string UserName, string RecordedAt, List<long> Attachments,
        int? AssigneeId, string? AssigneeName, JsonObject? Members);

    const string Columns =
        "SELECT e.id, e.wo_id, e.action, e.item_code, e.title, e.severity, e.deadline, e.summary, u.display_name, e.recorded_at, e.attachments, " +
        "e.assignee_id, a.display_name, e.members";

    const string Joins = "JOIN app_user u ON u.id = e.user_id LEFT JOIN app_user a ON a.id = e.assignee_id";

    const string EventSql =
        $"""
        {Columns}
        FROM work_order e
        JOIN work_order c ON c.create_key = e.wo_id
        {Joins}
        """;

    /// <summary>按条件（作用于创建行 c）取出工单的全部事件，按 id 升序推导状态（契约 11.5）。</summary>
    static async Task<(Dictionary<string, State> States, List<Raw> Events)> LoadAsync(
        MySqlConnection conn, MySqlTransaction? tx, string where, params (string, object?)[] args)
    {
        var sql = $"{EventSql} {(where == "" ? "" : "WHERE " + where)} ORDER BY e.id";
        var states = new Dictionary<string, State>();
        var events = new List<Raw>();
        await using var cmd = tx is null ? conn.Sql(sql, args) : tx.Sql(sql, args);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var e = ReadRaw(r);
            events.Add(e);
            if (!states.TryGetValue(e.WoId, out var s))
                states[e.WoId] = s = new State { WoId = e.WoId, ItemCode = e.ItemCode, CreatedAt = e.RecordedAt, CreatedBy = e.UserName };
            if (e.Action == "update" && (e.Title ?? e.Severity ?? e.Deadline ?? e.AssigneeName) is not null)
                s.Olds[e.Id] = new(
                    e.Title is null ? null : s.Title,
                    e.Severity is null ? null : s.Severity,
                    e.Deadline is null ? null : s.Deadline,
                    e.AssigneeId is null ? null : s.AssigneeName);
            if (e.Title is not null) { s.Title = e.Title; s.Texts.Add(e.Title); }
            if (e.Severity is not null) s.Severity = e.Severity;
            if (e.Deadline is not null) s.Deadline = e.Deadline;
            if (e.Summary is not null) { s.Summary = e.Summary; s.Texts.Add(e.Summary); }
            if (e.AssigneeId is { } a) { s.AssigneeId = a; s.AssigneeName = e.AssigneeName!; }
            Access.Apply(s.Members, e.Members);
            if (e.Action == "close") s.Closed = true;
            s.LastAt = e.RecordedAt;
            s.LastUser = e.UserName;
            s.Count++;
        }
        return (states, events);
    }

    static Raw ReadRaw(MySqlDataReader r) =>
        new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetStringOrNull(3), r.GetStringOrNull(4),
            r.GetStringOrNull(5), r.IsDBNull(6) ? null : r.GetDateTime(6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            r.GetStringOrNull(7), r.GetString(8), AttributeSchema.FormatUtc(r.GetUtc(9)),
            r.IsDBNull(10) ? [] : (JsonNode.Parse(r.GetString(10)) as JsonArray ?? []).Select(x => (long)x!).ToList(),
            r.IsDBNull(11) ? null : r.GetInt32(11), r.GetStringOrNull(12),
            r.IsDBNull(13) ? null : JsonNode.Parse(r.GetString(13)) as JsonObject);

    /// <summary>工单事件所附的附件 id。</summary>
    internal static IEnumerable<long> AttachmentIds(IEnumerable<WorkOrderEventDto> events) => events.SelectMany(e => e.Attachments);

    public static string WoNo(string woId) => woId[..8].ToUpperInvariant();

    static PersonDto Person(int id, IReadOnlyDictionary<int, string> people) => new(id, people.GetValueOrDefault(id) ?? "");

    static WorkOrderDto Dto(State s, IReadOnlyDictionary<string, string?> names, IReadOnlyDictionary<int, string> people, Access access) => new(
        s.WoId, WoNo(s.WoId), s.Title, s.Severity, s.Deadline, s.ItemCode,
        s.ItemCode is null ? null : names.GetValueOrDefault(s.ItemCode), s.AssigneeId, s.AssigneeName,
        s.Members.Select(id => Person(id, people)).ToList(), s.Closed ? "closed" : "open",
        s.Summary, s.CreatedAt, s.CreatedBy, s.LastAt, s.LastUser, s.Count, access.CanEditOrder(s.WoId), access.CanManageOrder(s.WoId));

    static MembersChangeDto? MembersDto(JsonObject? d, IReadOnlyDictionary<int, string> people)
    {
        List<PersonDto> List(string key) => (d[key] as JsonArray ?? []).Select(x => Person((int)x!, people)).ToList();
        return d is null ? null : new(List("add"), List("remove"));
    }

    static WorkOrderEventDto EventDto(Raw e, State s, IReadOnlyDictionary<int, string> people) => new(
        e.Id, e.WoId, WoNo(e.WoId), s.Title, e.Action, s.ItemCode, e.Title, e.Severity, e.Deadline, e.Summary, e.Attachments,
        e.AssigneeId, e.AssigneeName, MembersDto(e.Members, people), e.UserName, e.RecordedAt, s.Olds.GetValueOrDefault(e.Id));

    /// <summary>工单列表（契约 8.6）：status 为 open（默认）、closed、all；assignee 为所有者或负责人的用户 id。只含自己能看到的。</summary>
    public async Task<WorkOrderPage> ListAsync(string? q, string? status, string? severity, int? assignee, Me me)
    {
        await using var conn = await db.OpenAsync();
        var access = await Access.LoadAsync(conn, me);
        var (filter, args) = access.OrderFilter("c.wo_id");
        var (states, _) = await LoadAsync(conn, null, filter, args);
        var names = await ItemStore.NamesAsync(conn, null);
        var people = await UserStore.NamesAsync(conn);

        IEnumerable<State> rows = states.Values;
        status = string.IsNullOrWhiteSpace(status) ? "open" : status.Trim();
        if (status == "open") rows = rows.Where(s => !s.Closed);
        else if (status == "closed") rows = rows.Where(s => s.Closed);
        if (!string.IsNullOrWhiteSpace(severity)) rows = rows.Where(s => s.Severity == severity.Trim());
        if (assignee is { } who) rows = rows.Where(s => s.AssigneeId == who || s.Members.Contains(who));
        var keyword = q?.Trim();
        if (!string.IsNullOrEmpty(keyword))
            rows = rows.Where(s => string.Join("\n", s.Texts.Append(WoNo(s.WoId)).Append(s.ItemCode ?? "").Append(s.AssigneeName)
                    .Concat(s.Members.Select(id => people.GetValueOrDefault(id) ?? ""))
                    .Append(s.ItemCode is null ? "" : names.GetValueOrDefault(s.ItemCode) ?? ""))
                .Contains(keyword, StringComparison.CurrentCultureIgnoreCase));

        // 处理中：特急在前，截止日期早的在前；已关闭：最近更新在前
        var list = (status == "open"
            ? rows.OrderByDescending(s => Array.IndexOf(Severities, s.Severity))
                .ThenBy(s => s.Deadline ?? "9999-12-31", StringComparer.Ordinal)
                .ThenByDescending(s => s.LastAt, StringComparer.Ordinal)
            : rows.OrderByDescending(s => s.LastAt, StringComparer.Ordinal)).ToList();
        return new(list.Take(MaxRows).Select(s => Dto(s, names, people, access)).ToList(), list.Count);
    }

    /// <summary>单个工单：当前状态和全部事件（新的在前）。</summary>
    public async Task<WorkOrderView> GetAsync(string rawWoId, Me me)
    {
        var woId = WoId(rawWoId);
        await using var conn = await db.OpenAsync();
        var access = await Access.LoadAsync(conn, me);
        if (!access.CanSeeOrder(woId)) throw access.OrderNotFound;
        var (states, events) = await LoadAsync(conn, null, "c.wo_id = @w", ("@w", woId));
        if (!states.TryGetValue(woId, out var s)) throw access.OrderNotFound;
        var names = await ItemStore.NamesAsync(conn, s.ItemCode);
        var people = await UserStore.NamesAsync(conn);
        var list = events.AsEnumerable().Reverse().Select(e => EventDto(e, s, people)).ToList();
        return new(Dto(s, names, people, access), list, await AttachmentStore.MetaAsync(conn, AttachmentIds(list)));
    }

    /// <summary>一个商品所绑的工单和它们的事件（新的在前），只含自己能看到的。</summary>
    public async Task<(List<WorkOrderDto> WorkOrders, List<WorkOrderEventDto> Events)> ForItemAsync(
        MySqlConnection conn, Access access, string itemCode)
    {
        var (filter, args) = access.OrderFilter("c.wo_id");
        var (states, events) = await LoadAsync(conn, null, $"c.item_code = @item AND {filter}", [("@item", itemCode), .. args]);
        var people = await UserStore.NamesAsync(conn);
        var names = await ItemStore.NamesAsync(conn, itemCode);
        return (states.Values.Reverse().Select(s => Dto(s, names, people, access)).ToList(),
            events.AsEnumerable().Reverse().Select(e => EventDto(e, states[e.WoId], people)).ToList());
    }

    // ───────────────────────── 全部事件 ─────────────────────────

    /// <summary>
    /// 全部事件（契约 11.2），只含自己能看到的商品和工单：修改记录（来源 1）和工单事件（来源 2）各取一页，按 (时间, 来源, id) 倒序合并。
    /// 游标为最后一条的 "时间|来源|id"。
    /// </summary>
    public async Task<EventPage> EventsAsync(string? before, int limit, Me me)
    {
        limit = Math.Clamp(limit, 1, 200);
        DateTime? t = null;
        int src = 0;
        long id = 0;
        if (!string.IsNullOrWhiteSpace(before))
        {
            var parts = before.Split('|');
            if (parts.Length != 3
                || !DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
                || !int.TryParse(parts[1], out src) || !long.TryParse(parts[2], out id))
                throw new ValidationException("before", "游标格式不正确");
            t = parsed;
        }

        await using var conn = await db.OpenAsync();
        var access = await Access.LoadAsync(conn, me);
        var people = await UserStore.NamesAsync(conn);
        var changes = await ItemStore.ChangesBeforeAsync(conn, access, t, src, id, limit + 1);
        changes = await ItemStore.WithPrevAsync(conn, changes);

        var (visible, args) = access.OrderFilter("e.wo_id");
        var raws = new List<Raw>();
        await using (var cmd = conn.Sql(
            $"""
            {Columns}
            FROM work_order e {Joins}
            WHERE {visible} AND (@t IS NULL OR e.recorded_at < @t OR (e.recorded_at = @t AND (2 < @s OR (2 = @s AND e.id < @id))))
            ORDER BY e.recorded_at DESC, e.id DESC LIMIT @limit
            """, [("@t", t), ("@s", src), ("@id", id), ("@limit", limit + 1), .. args]))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync()) raws.Add(ReadRaw(r));
        }

        // 工单的当前标题：取这一页涉及的工单的全部事件推导
        var ids = raws.Select(x => x.WoId).Distinct().ToList();
        var states = new Dictionary<string, State>();
        if (ids.Count > 0)
            (states, _) = await LoadAsync(conn, null,
                $"c.wo_id IN ({string.Join(", ", ids.Select((_, i) => $"@w{i}"))})",
                ids.Select((w, i) => ($"@w{i}", (object?)w)).ToArray());

        var merged = changes.Select(c => (At: c.RecordedAt, Src: 1, c.Id, Event: new EventDto("change", c.RecordedAt, c, null)))
            .Concat(raws.Select(e => (At: e.RecordedAt, Src: 2, e.Id,
                Event: new EventDto("work_order", e.RecordedAt, null, EventDto(e, states[e.WoId], people)))))
            .OrderByDescending(x => x.At, StringComparer.Ordinal).ThenByDescending(x => x.Src).ThenByDescending(x => x.Id)
            .Take(limit + 1).ToList();
        var more = merged.Count > limit;
        if (more) merged.RemoveAt(limit);
        var last = merged.LastOrDefault();
        var page = merged.Select(x => x.Event).ToList();
        var attachmentIds = ItemStore.AttachmentIds(page.Where(x => x.Change is not null).Select(x => x.Change!))
            .Concat(AttachmentIds(page.Where(x => x.WorkOrder is not null).Select(x => x.WorkOrder!)));
        return new(page, more ? $"{last.At}|{last.Src}|{last.Id}" : null, await AttachmentStore.MetaAsync(conn, attachmentIds),
            await ItemStore.PeopleAsync(conn, page.Where(x => x.Change is not null).Select(x => x.Change!).ToList()));
    }
}
