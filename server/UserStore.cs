using System.Text.RegularExpressions;
using MySqlConnector;

namespace Tldb;

public static class Roles
{
    public const string Admin = "admin";
    public const string User = "user";
    public const string Reviewer = "reviewer";
    public static readonly string[] All = [Admin, User, Reviewer];

    /// <summary>能写数据的角色（审阅者只读，契约 D25）。</summary>
    public const string Writers = "admin,user";
}

/// <summary>用户管理里的一行。</summary>
public sealed record UserDto(
    int Id, string Username, string DisplayName, string Role, bool IsActive, int OpenWorkOrders,
    string CreatedAt, string UpdatedAt, string? UpdatedBy);

/// <summary>可以做所有者、负责人的用户。</summary>
public sealed record AssigneeDto(int Id, string Username, string DisplayName);

public sealed record CreateUserInput(string? Username, string? DisplayName, string? Role, string? Password);

/// <summary>修改用户：各项为空表示不变；Password 非空即重置密码。</summary>
public sealed record UpdateUserInput(string? DisplayName, string? Role, bool? IsActive, string? Password);

public sealed record ChangePasswordInput(string? OldPassword, string? NewPassword);

/// <summary>登录校验用：每次请求都按 id 重新读取，停用、改角色、改密码立即生效。</summary>
public sealed record AuthUser(int Id, string Username, string DisplayName, string Role, bool IsActive, string? PasswordHash);

/// <summary>
/// 用户（契约 5.1、8.8）：可修改，不可删除，停用代替删除。
/// id 1 为 system（预置数据的作者），不能登录，不出现在用户管理中。
/// </summary>
public sealed partial class UserStore(Db db)
{
    public const int SystemUserId = 1;

    [GeneratedRegex("^[a-z][a-z0-9_.-]{1,31}$")]
    private static partial Regex UsernamePattern();

    public async Task<AuthUser?> FindAsync(int id)
    {
        await using var conn = await db.OpenAsync();
        return await FindAsync(conn, null, "id = @v", id);
    }

    public async Task<AuthUser?> FindByUsernameAsync(string username)
    {
        await using var conn = await db.OpenAsync();
        return await FindAsync(conn, null, "username = @v", username);
    }

    static async Task<AuthUser?> FindAsync(MySqlConnection conn, MySqlTransaction? tx, string where, object value)
    {
        var sql = $"SELECT id, username, display_name, role, is_active, password_hash FROM app_user WHERE {where}";
        await using var cmd = tx is null ? conn.Sql(sql, ("@v", value)) : tx.Sql(sql, ("@v", value));
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync()
            ? new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetBoolean(4), r.GetStringOrNull(5))
            : null;
    }

    public async Task<List<UserDto>> ListAsync()
    {
        await using var conn = await db.OpenAsync();
        // 处理中的工单数：按每个工单当前的所有者统计
        var open = new Dictionary<int, int>();
        await using (var cmd = conn.Sql(
            """
            SELECT x.assignee_id, COUNT(*) FROM (
              SELECT c.wo_id,
                     (SELECT e.assignee_id FROM work_order e
                       WHERE e.wo_id = c.wo_id AND e.assignee_id IS NOT NULL ORDER BY e.id DESC LIMIT 1) AS assignee_id
              FROM work_order c
              WHERE c.action = 'create' AND NOT EXISTS (SELECT 1 FROM work_order z WHERE z.close_key = c.wo_id)
            ) x GROUP BY x.assignee_id
            """))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync()) open[r.GetInt32(0)] = r.GetInt32(1);
        }

        var list = new List<UserDto>();
        await using (var cmd = conn.Sql(
            """
            SELECT u.id, u.username, u.display_name, u.role, u.is_active, u.created_at, u.updated_at, b.display_name
            FROM app_user u LEFT JOIN app_user b ON b.id = u.updated_by
            WHERE u.id <> @sys
            ORDER BY u.is_active DESC, FIELD(u.role, 'admin', 'user', 'reviewer'), u.id
            """, ("@sys", SystemUserId)))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
                list.Add(new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetBoolean(4),
                    open.GetValueOrDefault(r.GetInt32(0)), AttributeSchema.FormatUtc(r.GetUtc(5)),
                    AttributeSchema.FormatUtc(r.GetUtc(6)), r.GetStringOrNull(7)));
        }
        return list;
    }

    /// <summary>可以做所有者、负责人的：启用的管理员和用户。</summary>
    public async Task<List<AssigneeDto>> AssigneesAsync()
    {
        await using var conn = await db.OpenAsync();
        var list = new List<AssigneeDto>();
        await using var cmd = conn.Sql(
            "SELECT id, username, display_name FROM app_user WHERE is_active = 1 AND role IN ('admin', 'user') AND id <> @sys ORDER BY id",
            ("@sys", SystemUserId));
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(new(r.GetInt32(0), r.GetString(1), r.GetString(2)));
        return list;
    }

    /// <summary>所有者、负责人校验：必须是启用的管理员或用户（契约 D26）。what 为"所有者"或"负责人"。</summary>
    public static async Task CheckPersonAsync(MySqlConnection conn, MySqlTransaction? tx, long id, string field, string what, List<FieldError> errors)
    {
        var u = id == SystemUserId ? null : await FindAsync(conn, tx, "id = @v", id);
        if (u is null || !u.IsActive) errors.Add(new(field, $"{what}不存在或已停用"));
        else if (u.Role == Roles.Reviewer) errors.Add(new(field, $"审阅者不能做{what}"));
    }

    /// <summary>全部用户的显示名（含已停用的）。</summary>
    internal static async Task<Dictionary<int, string>> NamesAsync(MySqlConnection conn)
    {
        var map = new Dictionary<int, string>();
        await using var cmd = conn.Sql("SELECT id, display_name FROM app_user");
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) map[r.GetInt32(0)] = r.GetString(1);
        return map;
    }

    public async Task<UserDto> CreateAsync(CreateUserInput input, int actorId)
    {
        var errors = new List<FieldError>();
        var username = input.Username?.Trim().ToLowerInvariant() ?? "";
        if (!UsernamePattern().IsMatch(username))
            errors.Add(new("username", "用户名为 2～32 位小写字母、数字或 _ . -，以字母开头"));
        var name = DisplayName(input.DisplayName, errors) ?? Required(errors, "display_name", "显示名必填");
        var role = Role(input.Role, errors) ?? Required(errors, "role", "请选择角色");
        var password = Password(input.Password, errors) ?? Required(errors, "password", "初始密码必填");
        if (errors.Count > 0) throw new ValidationException(errors);

        await using var conn = await db.OpenAsync();
        try
        {
            await conn.Sql(
                """
                INSERT INTO app_user (username, display_name, password_hash, role, is_active, updated_by)
                VALUES (@u, @n, @p, @r, 1, @by)
                """, ("@u", username), ("@n", name), ("@p", Passwords.Hash(password)), ("@r", role), ("@by", actorId))
                .ExecuteNonQueryAsync();
        }
        catch (MySqlException ex) when (ex.IsDuplicateKey("uk_app_user_username"))
        {
            throw new ValidationException("username", $"用户名 {username} 已存在");
        }
        return (await ListAsync()).First(u => u.Username == username);
    }

    public async Task<UserDto> UpdateAsync(int id, UpdateUserInput input, int actorId)
    {
        var errors = new List<FieldError>();
        var name = DisplayName(input.DisplayName, errors);
        var role = Role(input.Role, errors);
        var password = Password(input.Password, errors);
        if (errors.Count > 0) throw new ValidationException(errors);

        await using var conn = await db.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        // 锁住全部管理员行，"至少保留一个管理员"的检查与修改之间不会被并发改动打破
        await tx.Sql("SELECT id FROM app_user WHERE role = 'admin' FOR UPDATE").ExecuteNonQueryAsync();
        var u = id == SystemUserId ? null : await FindAsync(conn, tx, "id = @v", id);
        if (u is null) throw new ApiException(404, "用户不存在");

        var newRole = role ?? u.Role;
        var newActive = input.IsActive ?? u.IsActive;
        if (id == actorId && !newActive) errors.Add(new("is_active", "不能停用自己"));
        if (id == actorId && newRole != u.Role) errors.Add(new("role", "不能修改自己的角色"));
        if (u.Role == Roles.Admin && u.IsActive && (newRole != Roles.Admin || !newActive))
        {
            var others = Convert.ToInt32(await tx.Sql(
                "SELECT COUNT(*) FROM app_user WHERE role = 'admin' AND is_active = 1 AND id <> @id AND id <> @sys",
                ("@id", id), ("@sys", SystemUserId)).ExecuteScalarAsync());
            if (others == 0) errors.Add(new("role", "至少要保留一个启用的系统管理员"));
        }
        if (errors.Count > 0) throw new ValidationException(errors);

        await tx.Sql(
            """
            UPDATE app_user SET display_name = @n, role = @r, is_active = @a,
                   password_hash = COALESCE(@p, password_hash), updated_by = @by
            WHERE id = @id
            """, ("@n", name ?? u.DisplayName), ("@r", newRole), ("@a", newActive),
            ("@p", password is null ? null : Passwords.Hash(password)), ("@by", actorId), ("@id", id))
            .ExecuteNonQueryAsync();
        await tx.CommitAsync();
        return (await ListAsync()).First(x => x.Id == id);
    }

    /// <summary>修改自己的密码：需要旧密码。返回新的密码哈希（用于刷新登录）。</summary>
    public async Task<string> ChangePasswordAsync(int id, ChangePasswordInput input)
    {
        var errors = new List<FieldError>();
        var password = Password(input.NewPassword, errors, "new_password") ?? Required(errors, "new_password", "请填写新密码");
        if (errors.Count > 0) throw new ValidationException(errors);

        await using var conn = await db.OpenAsync();
        var u = await FindAsync(conn, null, "id = @v", id) ?? throw new ApiException(404, "用户不存在");
        if (!Passwords.Verify(input.OldPassword ?? "", u.PasswordHash))
            throw new ValidationException("old_password", "当前密码不正确");
        var hash = Passwords.Hash(password);
        await conn.Sql("UPDATE app_user SET password_hash = @p, updated_by = @id WHERE id = @id", ("@p", hash), ("@id", id))
            .ExecuteNonQueryAsync();
        return hash;
    }

    static string Required(List<FieldError> errors, string field, string message)
    {
        errors.Add(new(field, message));
        return "";
    }

    static string? DisplayName(string? value, List<FieldError> errors)
    {
        var s = value?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (s.Length > 64) errors.Add(new("display_name", "显示名最长 64 字"));
        return s;
    }

    static string? Role(string? value, List<FieldError> errors)
    {
        var s = value?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (!Roles.All.Contains(s)) errors.Add(new("role", "角色只能是 系统管理员、用户、审阅者"));
        return s;
    }

    static string? Password(string? value, List<FieldError> errors, string field = "password")
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length < 8) errors.Add(new(field, "密码至少 8 位"));
        else if (value.Length > 128) errors.Add(new(field, "密码最长 128 位"));
        return value;
    }
}
