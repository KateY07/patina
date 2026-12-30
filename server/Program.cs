using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Tldb;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);

var connectionString = builder.Configuration.GetConnectionString("Tldb")
    ?? throw new InvalidOperationException("缺少连接字符串 ConnectionStrings:Tldb");
builder.Services.AddSingleton(new Db(connectionString));
builder.Services.AddSingleton<AttributeStore>();
builder.Services.AddSingleton<ItemStore>();
builder.Services.AddSingleton<WorkOrderStore>();
builder.Services.AddSingleton<TagStore>();
builder.Services.AddSingleton<AttachmentStore>();
builder.Services.AddSingleton<UserStore>();

builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, ".keys")));
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = "tldb.auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Strict;
        // 记住 30 天（手机主屏应用每次打开不用重新登录），期间使用会自动延期
        o.ExpireTimeSpan = TimeSpan.FromDays(30);
        o.SlidingExpiration = true;
        o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
        o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
        // 每次请求都按 id 重新读取用户：停用、改角色、改密码立即生效（不用等登录过期）
        o.Events.OnValidatePrincipal = async ctx =>
        {
            var id = int.TryParse(ctx.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var v) ? v : 0;
            var u = await ctx.HttpContext.RequestServices.GetRequiredService<UserStore>().FindAsync(id);
            if (u is null || !u.IsActive || Passwords.Stamp(u.PasswordHash) != ctx.Principal!.FindFirstValue("stamp"))
            {
                ctx.RejectPrincipal();
                await ctx.HttpContext.SignOutAsync();
                return;
            }
            if (u.Role != ctx.Principal!.FindFirstValue(ClaimTypes.Role) || u.DisplayName != ctx.Principal!.FindFirstValue(ClaimTypes.Name))
            {
                ctx.ReplacePrincipal(Me.Principal(u));
                ctx.ShouldRenew = true;
            }
        };
    });
// 写数据：系统管理员和用户；审阅者只读。管理：只有系统管理员（契约 D25）
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("write", p => p.RequireRole(Roles.Admin, Roles.User))
    .AddPolicy("admin", p => p.RequireRole(Roles.Admin));

var app = builder.Build();

// 部署在反向代理（Caddy）后面时：按代理转发的 X-Forwarded-Proto 识别 HTTPS，登录 cookie 随之带上 Secure。
// 只信任本机的代理（默认 KnownProxies 为回环地址）
app.UseForwardedHeaders(new Microsoft.AspNetCore.Builder.ForwardedHeadersOptions
{
    ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
        | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
});

// 部署在子路径下时（如 https://example.com/patina），在配置里设 "PathBase": "/patina"；本地不设
if (builder.Configuration["PathBase"] is { Length: > 0 } pathBase) app.UsePathBase(pathBase);

// 错误统一返回 { message, errors? }
app.Use(async (ctx, next) =>
{
    try
    {
        await next();
    }
    catch (ValidationException ex)
    {
        ctx.Response.StatusCode = 400;
        await ctx.Response.WriteAsJsonAsync(new
        {
            message = string.Join("；", ex.Errors.Select(e => e.Message)),
            errors = ex.Errors.Select(e => new { field = e.Field, message = e.Message }),
        });
    }
    catch (ApiException ex)
    {
        ctx.Response.StatusCode = ex.Status;
        await ctx.Response.WriteAsJsonAsync(new { message = ex.Message });
    }
    catch (BadHttpRequestException ex)
    {
        ctx.Response.StatusCode = 400;
        await ctx.Response.WriteAsJsonAsync(new { message = $"请求格式不正确：{ex.Message}" });
    }
    catch (InvalidOperationException ex) when (ex.InnerException is System.Text.DecoderFallbackException)
    {
        ctx.Response.StatusCode = 400;
        await ctx.Response.WriteAsJsonAsync(new { message = "请求内容不是合法的 UTF-8" });
    }
    catch (Exception ex) when (!ctx.Response.HasStarted)
    {
        app.Logger.LogError(ex, "未处理的异常：{Path}", ctx.Request.Path);
        ctx.Response.StatusCode = 500;
        await ctx.Response.WriteAsJsonAsync(new { message = "服务器内部错误，详情见服务端日志" });
    }
});

// 前端版本（见 FrontendVersion）：每个响应带版本号；index.html 由这里输出，不缓存
var frontend = new FrontendVersion(app.Environment.WebRootPath);
app.Use(async (ctx, next) =>
{
    var v = frontend.Version;
    ctx.Response.Headers["X-Patina-Version"] = v;
    var path = ctx.Request.Path.Value;
    if (HttpMethods.IsGet(ctx.Request.Method) && (path is "/" or "" or "/index.html"))
    {
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers.ETag = $"\"{v}\"";
        if (ctx.Request.Headers.IfNoneMatch == $"\"{v}\"") { ctx.Response.StatusCode = 304; return; }
        await ctx.Response.WriteAsync(frontend.IndexHtml);
        return;
    }
    await next();
});
app.UseStaticFiles(new StaticFileOptions
{
    // 带版本号的地址（?v=…）内容永不变化，长期缓存；其余（sw.js、图标、manifest）每次向服务端确认（ETag，未变化时 304）
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl =
        ctx.Context.Request.Query.ContainsKey("v") ? "public, max-age=31536000, immutable" : "no-cache",
});
app.UseAuthentication();
app.UseAuthorization();

// ───────────────────────── 登录 ─────────────────────────

app.MapPost("/api/login", async (LoginInput input, UserStore users, HttpContext http) =>
{
    var u = await users.FindByUsernameAsync(input.Username?.Trim().ToLowerInvariant() ?? "");
    if (u is null || !u.IsActive || !Passwords.Verify(input.Password ?? "", u.PasswordHash))
        throw new ApiException(401, "用户名或密码不正确");
    await http.SignInAsync(Me.Principal(u), new AuthenticationProperties { IsPersistent = true });
    return Me.From(u);
});

app.MapPost("/api/logout", async (HttpContext http) =>
{
    await http.SignOutAsync();
    return Results.NoContent();
});

var api = app.MapGroup("/api").RequireAuthorization();

api.MapGet("/me", (ClaimsPrincipal user) => Me.From(user));

// 修改自己的密码；成功后刷新本机的登录（其他设备上的登录随之失效）
api.MapPost("/me/password", async (ChangePasswordInput input, UserStore users, ClaimsPrincipal user, HttpContext http) =>
{
    var me = Me.From(user);
    await users.ChangePasswordAsync(me.Id, input);
    var u = (await users.FindAsync(me.Id))!;
    await http.SignInAsync(Me.Principal(u), new AuthenticationProperties { IsPersistent = true });
    return Results.NoContent();
});

// ───────────────────────── 用户管理（只有系统管理员） ─────────────────────────

api.MapGet("/users", (UserStore users) => users.ListAsync()).RequireAuthorization("admin");

api.MapPost("/users", (CreateUserInput input, UserStore users, ClaimsPrincipal user) =>
    users.CreateAsync(input, Me.From(user).Id)).RequireAuthorization("admin");

api.MapPut("/users/{id:int}", (int id, UpdateUserInput input, UserStore users, ClaimsPrincipal user) =>
    users.UpdateAsync(id, input, Me.From(user).Id)).RequireAuthorization("admin");

// 可以做所有者、负责人的用户（所有人可读）
api.MapGet("/assignees", (UserStore users) => users.AssigneesAsync());

// ───────────────────────── 属性字典 ─────────────────────────

api.MapGet("/attributes", (AttributeStore attributes) => attributes.ListAsync());

api.MapPut("/attributes", (List<AttributeInput> input, AttributeStore attributes, ClaimsPrincipal user) =>
    attributes.SaveAllAsync(input, Me.From(user).Id)).RequireAuthorization("admin");

// 维护表单里的"＋ 新属性"：只需名称和类型
api.MapPost("/attributes", (NewAttributeInput input, AttributeStore attributes, ClaimsPrincipal user) =>
    attributes.CreateAsync(input, Me.From(user).Id)).RequireAuthorization("admin");

// ───────────────────────── 标签字典 ─────────────────────────

api.MapGet("/tags", (TagStore tags, ClaimsPrincipal user) => tags.ListAsync(Me.From(user)));

api.MapPost("/tags", (TagInput input, TagStore tags, ClaimsPrincipal user) => tags.CreateAsync(input, Me.From(user)))
    .RequireAuthorization("write");

api.MapPut("/tags/{id:int}", (int id, TagInput input, TagStore tags, ClaimsPrincipal user) =>
    tags.UpdateAsync(id, input, Me.From(user))).RequireAuthorization("write");

// ───────────────────────── 附件 ─────────────────────────

// multipart/form-data，字段名 file。自己上传过相同内容时返回已有的附件（duplicate = true）
api.MapPost("/attachments", async (HttpRequest request, AttachmentStore attachments, ClaimsPrincipal user) =>
{
    if (!request.HasFormContentType) throw new ValidationException("file", "请用 multipart/form-data 上传");
    var form = await request.ReadFormAsync();
    return await attachments.UploadAsync(form.Files.GetFile("file"), Me.From(user).Id);
}).RequireAuthorization("write");

// 每次打开都检查权限（契约 F7），所以浏览器不能直接用缓存，要先向服务端确认；内容不会变化，有权限时返回 304。类型已由服务端判定，禁止浏览器另行猜测
api.MapGet("/attachments/{id:long}", async (long id, AttachmentStore attachments, ClaimsPrincipal user, HttpContext http) =>
{
    await attachments.CheckAsync(id, Me.From(user));
    var etag = $"\"a{id}\"";
    http.Response.Headers.ETag = etag;
    http.Response.Headers.CacheControl = "private, no-cache";
    if (http.Request.Headers.IfNoneMatch == etag) return Results.StatusCode(304);
    var (meta, content) = await attachments.GetAsync(id);
    http.Response.Headers.XContentTypeOptions = "nosniff";
    http.Response.Headers.ContentDisposition =
        new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("inline") { FileNameStar = meta.FileName }.ToString();
    return Results.Bytes(content, meta.ContentType);
});

// ───────────────────────── 商品、修改记录与事件 ─────────────────────────

api.MapPost("/items", (CreateItemInput input, ItemStore items, ClaimsPrincipal user) =>
    items.CreateAsync(input, Me.From(user))).RequireAuthorization("write");

api.MapGet("/items", (ItemStore items, ClaimsPrincipal user, string? q, string? tag) => items.ListAsync(q, tag, Me.From(user)));

// 商品码可能含 "/"，因此用查询参数传递。未建档或无权查看返回 404
// 返回商品、它的修改记录，以及它所绑的（自己能看到的）工单和工单事件（界面合并为"事件"）；
// 另附标签字典（当前标签按最新定义显示）和涉及的附件的元数据、用户的名字；
// can_edit、can_manage 为当前用户的权限（契约 10.3）
api.MapGet("/item", async (string code, ItemStore items, WorkOrderStore workOrders, ClaimsPrincipal user, Db db) =>
{
    var errors = new List<FieldError>();
    var itemCode = ItemStore.NormalizeItemCode(code, errors);
    if (errors.Count > 0) throw new ValidationException(errors);
    await using var conn = await db.OpenAsync();
    var access = await Access.LoadAsync(conn, Me.From(user));
    var item = (access.CanSeeItem(itemCode) ? await items.GetAsync(itemCode) : null) ?? throw access.ItemNotFound(itemCode);
    var (orders, orderEvents) = await workOrders.ForItemAsync(conn, access, itemCode);
    var changes = await items.HistoryAsync(itemCode);
    var attachments = await AttachmentStore.MetaAsync(conn,
        ItemStore.AttachmentIds(changes).Concat(WorkOrderStore.AttachmentIds(orderEvents)));
    return new
    {
        item, changes, work_orders = orders, work_order_events = orderEvents, tags = await TagStore.ListAsync(conn, access), attachments,
        people = await ItemStore.PeopleAsync(conn, changes),
        can_edit = access.CanEditItem(itemCode), can_manage = access.CanManageItem(itemCode),
    };
});

// 维护：只传改动的属性
api.MapPost("/item/changes", (string code, MaintainInput input, ItemStore items, ClaimsPrincipal user) =>
    items.MaintainAsync(code, input, Me.From(user))).RequireAuthorization("write");

// 全部事件（自己能看到的）：修改记录与工单事件按时间合并，游标分页
api.MapGet("/events", (WorkOrderStore workOrders, ClaimsPrincipal user, string? before, int? limit) =>
    workOrders.EventsAsync(before, limit ?? 50, Me.From(user)));

// editable=true：只提示能改的商品（绑定工单用）
api.MapGet("/suggest/items", (ItemStore items, ClaimsPrincipal user, string? q, bool? editable) =>
    items.SuggestAsync(q, Me.From(user), editable == true));

// ───────────────────────── 工单 ─────────────────────────

api.MapPost("/work-orders", (CreateWorkOrderInput input, WorkOrderStore workOrders, ClaimsPrincipal user) =>
    workOrders.CreateAsync(input, Me.From(user))).RequireAuthorization("write");

// assignee：所有者或负责人的用户 id，或 me（自己）
api.MapGet("/work-orders", (WorkOrderStore workOrders, ClaimsPrincipal user, string? q, string? status, string? severity, string? assignee) =>
    workOrders.ListAsync(q, status, severity,
        assignee == "me" ? Me.From(user).Id : int.TryParse(assignee, out var a) ? a : null, Me.From(user)));

api.MapGet("/work-order", (string id, WorkOrderStore workOrders, ClaimsPrincipal user) => workOrders.GetAsync(id, Me.From(user)));

// 更新或关闭工单
api.MapPost("/work-order/events", (string id, WorkOrderEventInput input, WorkOrderStore workOrders, ClaimsPrincipal user) =>
    workOrders.AddEventAsync(id, input, Me.From(user))).RequireAuthorization("write");

app.Run();

record LoginInput(string? Username, string? Password);

public record Me(int Id, string Username, string DisplayName, string Role)
{
    public static Me From(ClaimsPrincipal user) => new(
        int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!),
        user.FindFirstValue("username")!,
        user.FindFirstValue(ClaimTypes.Name)!,
        user.FindFirstValue(ClaimTypes.Role)!);

    public static Me From(AuthUser u) => new(u.Id, u.Username, u.DisplayName, u.Role);

    public static ClaimsPrincipal Principal(AuthUser u) => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, u.Id.ToString()),
        new Claim(ClaimTypes.Name, u.DisplayName),
        new Claim(ClaimTypes.Role, u.Role),
        new Claim("username", u.Username),
        new Claim("stamp", Passwords.Stamp(u.PasswordHash)),
    ], CookieAuthenticationDefaults.AuthenticationScheme));
}
