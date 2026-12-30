using System.Text.Json.Nodes;
using MySqlConnector;

namespace Tldb;

public sealed record PersonDto(int Id, string Name);

/// <summary>
/// 一个用户能看到、能改哪些商品和工单（契约 D27、10.3）。每次请求从事件推导当前名单，不缓存。
/// 所有读取和写入入口都必须经过它。
/// <list type="bullet">
/// <item>直接相关：自己是所有者或负责人，能看能改。</item>
/// <item>直接相关的商品所绑的工单、直接相关的工单所绑的商品：只能看，不再往外传递。</item>
/// <item>系统管理员看和改全部；审阅者看全部，不能改。</item>
/// </list>
/// </summary>
public sealed class Access
{
    sealed class People
    {
        public int Owner;
        public readonly HashSet<int> Members = [];
        public string? ItemCode; // 只用于工单：所绑的商品
    }

    public Me Me { get; }

    /// <summary>能看全部：系统管理员和审阅者。</summary>
    public bool SeesAll => Me.Role is Roles.Admin or Roles.Reviewer;

    bool IsAdmin => Me.Role == Roles.Admin;

    readonly Dictionary<string, People> items = [];
    readonly Dictionary<string, People> orders = [];
    readonly HashSet<string> visibleItems = [];
    readonly HashSet<string> visibleOrders = [];

    Access(Me me) => Me = me;

    public static async Task<Access> LoadAsync(MySqlConnection conn, Me me, MySqlTransaction? tx = null)
    {
        var a = new Access(me);
        if (a.SeesAll) return a;

        await using (var cmd = Command(conn, tx,
            """
            SELECT item_code, changes FROM item_change
            WHERE JSON_EXISTS(changes, '$.owner') OR JSON_EXISTS(changes, '$.members') ORDER BY id
            """))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                var p = Get(a.items, r.GetString(0));
                var changes = JsonNode.Parse(r.GetString(1)) as JsonObject ?? [];
                if (changes["owner"] is { } owner) p.Owner = (int)owner;
                Apply(p.Members, changes["members"]);
            }
        }
        await using (var cmd = Command(conn, tx,
            """
            SELECT wo_id, item_code, assignee_id, members FROM work_order
            WHERE action = 'create' OR assignee_id IS NOT NULL OR members IS NOT NULL ORDER BY id
            """))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                var p = Get(a.orders, r.GetString(0));
                p.ItemCode ??= r.GetStringOrNull(1);
                if (!r.IsDBNull(2)) p.Owner = r.GetInt32(2);
                if (!r.IsDBNull(3)) Apply(p.Members, JsonNode.Parse(r.GetString(3)));
            }
        }

        foreach (var (code, p) in a.items) if (a.Direct(p)) a.visibleItems.Add(code);
        foreach (var (wo, p) in a.orders)
        {
            // 按商品的直接相关判断，不能用 visibleItems：那里面随后会加入"因工单而可见"的商品，会一层层传下去
            if (a.Direct(p) || (p.ItemCode is { } c && a.items.TryGetValue(c, out var item) && a.Direct(item))) a.visibleOrders.Add(wo);
        }
        foreach (var p in a.orders.Values) if (a.Direct(p) && p.ItemCode is { } code) a.visibleItems.Add(code);
        return a;
    }

    static MySqlCommand Command(MySqlConnection conn, MySqlTransaction? tx, string sql) => tx is null ? conn.Sql(sql) : tx.Sql(sql);

    static People Get(Dictionary<string, People> map, string key)
    {
        if (!map.TryGetValue(key, out var p)) map[key] = p = new();
        return p;
    }

    /// <summary>把 {add, remove} 应用到名单上。</summary>
    internal static void Apply(ICollection<int> members, JsonNode? delta)
    {
        if (delta is not JsonObject d) return;
        foreach (var id in d["remove"] as JsonArray ?? []) members.Remove((int)id!);
        foreach (var id in d["add"] as JsonArray ?? []) if (!members.Contains((int)id!)) members.Add((int)id!);
    }

    bool Direct(People p) => p.Owner == Me.Id || p.Members.Contains(Me.Id);

    // ───────────────────────── 判断 ─────────────────────────

    public bool CanSeeItem(string code) => SeesAll || visibleItems.Contains(code);

    public bool CanSeeOrder(string woId) => SeesAll || visibleOrders.Contains(woId);

    /// <summary>改内容：直接相关的人和系统管理员。</summary>
    public bool CanEditItem(string code) =>
        IsAdmin || (Me.Role == Roles.User && items.TryGetValue(code, out var p) && Direct(p));

    public bool CanEditOrder(string woId) =>
        IsAdmin || (Me.Role == Roles.User && orders.TryGetValue(woId, out var p) && Direct(p));

    /// <summary>改所有者、负责人：所有者和系统管理员。</summary>
    public bool CanManageItem(string code) =>
        IsAdmin || (Me.Role == Roles.User && items.TryGetValue(code, out var p) && p.Owner == Me.Id);

    public bool CanManageOrder(string woId) =>
        IsAdmin || (Me.Role == Roles.User && orders.TryGetValue(woId, out var p) && p.Owner == Me.Id);

    public static ApiException ManageDenied => new(403, "只有所有者和系统管理员能改所有者、负责人");

    /// <summary>商品不存在，或无权查看：对普通用户不区分这两种情况（P3）。</summary>
    public ApiException ItemNotFound(string code) =>
        new(404, SeesAll ? $"商品 {code} 未建档" : $"商品 {code} 不存在或没有权限");

    public ApiException OrderNotFound => new(404, SeesAll ? "工单不存在" : "工单不存在或没有权限");

    // ───────────────────────── 查询条件 ─────────────────────────

    /// <summary>
    /// 限定可见范围的 SQL 条件：看全部时为 1=1，一个都看不到时为 1=0。
    /// editable = true 时只含能改的商品（用于绑定工单）。
    /// </summary>
    public (string Sql, (string, object?)[] Args) ItemFilter(string column, bool editable = false) =>
        SeesAll && (!editable || IsAdmin) ? ("1=1", [])
            : In(column, "vi", editable ? visibleItems.Where(CanEditItem) : visibleItems);

    public (string Sql, (string, object?)[] Args) OrderFilter(string column) =>
        SeesAll ? ("1=1", []) : In(column, "vo", visibleOrders);

    static (string, (string, object?)[]) In(string column, string prefix, IEnumerable<string> values)
    {
        var args = values.Select((v, i) => ($"@{prefix}{i}", (object?)v)).ToArray();
        return args.Length == 0 ? ("1=0", []) : ($"{column} IN ({string.Join(", ", args.Select(a => a.Item1))})", args);
    }
}
