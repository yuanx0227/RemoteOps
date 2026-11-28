using System.Text;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using RemoteOps.Cloud;
using RemoteOps.Cloud.Code;
using RemoteOps.Cloud.Data;

// 读取 GBK 编码的老项目源码要用到。
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
try
{
    Console.OutputEncoding = Encoding.UTF8;
}
catch
{
    // 某些终端不支持设置编码，忽略。
}

// 内容根目录固定为程序所在目录，这样无论从哪里启动都能找到 appsettings.json、knowledge 和 wwwroot。
// --reset-admin-password：忘了管理员密码时，在服务器上运行一次，重置 admin 的密码并打印出来，然后退出。
bool resetAdminPassword = args.Contains("--reset-admin-password");
args = args.Where(a => a != "--reset-admin-password").ToArray();

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

CloudOptions options = builder.Configuration.GetSection("RemoteOps").Get<CloudOptions>() ?? new CloudOptions();
string contentRoot = builder.Environment.ContentRootPath;
string connectionString = builder.Configuration.GetConnectionString("RemoteOps")
    ?? throw new InvalidOperationException("缺少数据库连接串 ConnectionStrings:RemoteOps");

builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));
builder.Services.AddDbContextFactory<AppDb>(o => o.UseNpgsql(connectionString));
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<ExecutorHub>();
builder.Services.AddSingleton(new LlmClient(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }));
builder.Services.AddSingleton(new KnowledgeStore(Path.Combine(contentRoot, options.KnowledgeDir), options.MaxKnowledgeChars));
builder.Services.AddSingleton(sp => new CodeSnapshotService(options, contentRoot, sp.GetRequiredService<ILogger<CodeSnapshotService>>()));
builder.Services.AddSingleton(new CaseAttachmentStore(
    Path.IsPathRooted(options.AttachmentDir) ? options.AttachmentDir : Path.Combine(contentRoot, options.AttachmentDir)));
builder.Services.AddSingleton<CaseEventBus>();
builder.Services.AddSingleton<CaseEventWriter>();
builder.Services.AddSingleton<MemoryStore>();
builder.Services.AddSingleton<MemoryCurator>();
builder.Services.AddSingleton<ChangeStore>();
builder.Services.AddSingleton<CommandGrantStore>();
builder.Services.AddSingleton<Func<ChangeService>>(sp => sp.GetRequiredService<ChangeService>);
builder.Services.AddSingleton<CaseService>();
builder.Services.AddSingleton<ChangeService>();
builder.Services.AddHostedService<CaseIdleCloser>();
builder.Services.AddHostedService<MemoryCuratorWorker>();
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping);

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = "remoteops";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Strict; // 防跨站请求伪造
        o.ExpireTimeSpan = TimeSpan.FromDays(7);
        o.SlidingExpiration = true;
        // API 不跳转登录页，直接返回 401/403，由前端处理。
        o.Events.OnRedirectToLogin = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        o.Events.OnRedirectToAccessDenied = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorizationBuilder().AddPolicy("admin", p => p.RequireRole("admin"));

var app = builder.Build();

await Bootstrap.RunAsync(app.Services, options);

if (resetAdminPassword)
{
    return await Bootstrap.ResetAdminPasswordAsync(app.Services);
}

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.UseDefaultFiles();
// index.html 不缓存，否则发布新版本后浏览器还会加载旧页面；assets 下的文件名带内容哈希，可以长期缓存。
var staticFiles = new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers.CacheControl = ctx.File.Name.Equals("index.html", StringComparison.OrdinalIgnoreCase)
            ? "no-cache"
            : ctx.Context.Request.Path.StartsWithSegments("/assets") ? "public, max-age=31536000, immutable" : "no-cache";
    },
};
app.UseStaticFiles(staticFiles);
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => "ok");

// 现场执行器主动连到这里（只出站）。
app.Map("/ws/executor", async (HttpContext context, ExecutorHub hub) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    await hub.HandleAsync(socket, context.Connection.RemoteIpAddress?.ToString(), context.RequestAborted);
});

app.MapApi();

// Web 端是单页应用：除 /api 和 /ws 之外的路径都返回 index.html。
app.MapFallbackToFile("index.html", staticFiles);

if (!string.IsNullOrWhiteSpace(options.Llm.ApiKeyEnv) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(options.Llm.ApiKeyEnv)))
{
    Console.WriteLine($"提示：没有读到环境变量 {options.Llm.ApiKeyEnv}。使用 DeepSeek 官方 API 时必须设置；自己部署的模型可以忽略。");
}

if (!File.Exists(Path.Combine(contentRoot, "wwwroot", "index.html")))
{
    Console.WriteLine("提示：没有找到 Web 端文件（wwwroot/index.html）。请先在 web/ 目录执行 npm install 和 npm run build。");
}

string listenUrl = builder.Configuration["Urls"] ?? "http://localhost:5000";
Console.WriteLine($"RemoteOps 云端启动：模型 {options.Llm.Model}（{options.Llm.BaseUrl}）");
Console.WriteLine($"Web 端：{listenUrl.Replace("0.0.0.0", "localhost")}    执行器接入地址：{listenUrl}/ws/executor（执行器配置里要写实际 IP 或域名）");

await app.RunAsync();
return 0;
