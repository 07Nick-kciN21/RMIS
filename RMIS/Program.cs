using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RMIS.Data;
using RMIS.Middleware;
using RMIS.ViewEngines;
using RMIS.Models.Auth;
using RMIS.Repositories;
using Serilog;
using Microsoft.AspNetCore.Identity.UI.Services;
using RMIS.Utils;


var builder = WebApplication.CreateBuilder(args);

// 將 FilePaths 中的 {RootPath} 替換為 FilePaths:RootPath 的值，統一管理根目錄
var rootPath = builder.Configuration["FilePaths:RootPath"] ?? "C:/RMIS/";
var expandedFilePaths = builder.Configuration.GetSection("FilePaths").GetChildren()
    .Where(c => c.Value != null)
    .ToDictionary(c => c.Path, c => (string?)c.Value!.Replace("{RootPath}", rootPath));
builder.Configuration.AddInMemoryCollection(expandedFilePaths);

// 上傳大小上限（單一請求總大小）：Kestrel / IIS in-process / 表單解析統一使用同一個值，
// 超過時由 RequestSizeLimitMiddleware 回傳 413 JSON 與明確錯誤訊息
var maxRequestBodyMB = builder.Configuration.GetValue<int?>("UploadLimits:MaxRequestBodyMB") ?? 100;
long maxRequestBodyBytes = maxRequestBodyMB * 1024L * 1024L;

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = maxRequestBodyBytes;
});
builder.Services.Configure<Microsoft.AspNetCore.Builder.IISServerOptions>(options =>
{
    options.MaxRequestBodySize = maxRequestBodyBytes;
});
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = maxRequestBodyBytes;
});

// 圖形驗證用
// 加入 Session 支援
builder.Services.AddDistributedMemoryCache(); // 必須的
builder.Services.AddSession(options =>
{
    options.IdleTimeout = TimeSpan.FromMinutes(10); // Session 過期時間
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true; // GDPR 相關，確保 Cookie 總是可用
});
builder.Services.AddMemoryCache();

// ✅ HSTS 設定：延長有效期並納入子網域，降低 SSL-stripping / 降級攻擊風險
builder.Services.AddHsts(options =>
{
    options.Preload = true;
    options.IncludeSubDomains = true;
    options.MaxAge = TimeSpan.FromDays(365);
});

// ✅ 明確指定 HTTPS 對外埠號：站台前面由 Cloudflare 終止 TLS，Kestrel 本身沒有 HTTPS endpoint 可供自動推斷，
// 若不指定 HttpsPort，UseHttpsRedirection() 會無法產生跳轉網址而直接放棄跳轉
builder.Services.AddHttpsRedirection(options =>
{
    options.HttpsPort = 443;
});
var mvcBuilder = builder.Services.AddControllersWithViews();
if (builder.Environment.IsDevelopment())
{
    mvcBuilder.AddRazorRuntimeCompilation();
}


// 設定log
builder.Host.UseSerilog((context, services, configuration) =>
{
    configuration
        .ReadFrom.Configuration(context.Configuration)
        .Enrich.FromLogContext()
        .WriteTo.Console(
            outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] UserId: {UserId} | IP: {IP} | Operation: {Operation} | Status: {Status} | Reason: {Reason}{NewLine}{Exception}"
        )
        .WriteTo.File(
            path: context.Configuration["FilePaths:Log"] ?? Path.Combine(rootPath, "Logs/log-.log"),
            rollingInterval: RollingInterval.Day,
            shared: true,
            outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] UserId: {UserId} | IP: {IP} | Operation: {Operation} | Status: {Status} | Reason: {Reason}{NewLine}{Exception}"
        );
});


//  註冊 AuthDbContext
builder.Services.AddDbContext<AuthDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("AuthDbConnectionString")));

// 設定 Identity
builder.Services.AddIdentity<ApplicationUser, ApplicationRole>(options =>
{
    // 設定密碼重設 Token 有效時間
    options.Tokens.PasswordResetTokenProvider = TokenOptions.DefaultProvider;
    options.Tokens.EmailConfirmationTokenProvider = TokenOptions.DefaultProvider;

    // 設定 Token 有效期
    options.Password.RequireDigit = true;
    options.Password.RequireLowercase = true;

    // 設定 Token 壽命，例如 5分鐘
    options.Tokens.ProviderMap[TokenOptions.DefaultProvider] =
        new TokenProviderDescriptor(typeof(DataProtectorTokenProvider<IdentityUser>));

    //options.SignIn.RequireConfirmedAccount = true; 
})
.AddEntityFrameworkStores<AuthDbContext>() // ✅ 讓 `UserManager<ApplicationUser>` 和 `RoleManager<ApplicationRole>` 使用 `EF Core`
.AddDefaultTokenProviders();

// ✅ 設定 Token 有效時間，例如 5分鐘
builder.Services.Configure<DataProtectionTokenProviderOptions>(opt =>
    opt.TokenLifespan = TimeSpan.FromSeconds(300));

builder.Services.Configure<IdentityOptions>(options =>
{
    options.User.RequireUniqueEmail = true; // 要求信箱
    options.Password.RequireDigit = false; // 不要求數字
    options.Password.RequireLowercase = false; // 不要求小寫字母
    options.Password.RequireUppercase = false; // 不要求大寫字母
    options.Password.RequireNonAlphanumeric = false; // **不要求特殊字元**
    options.Password.RequiredLength = 6; // 最低密碼長度
    options.Password.RequiredUniqueChars = 0; // 不要求最少不同字元數
});

// 註冊 Controllers、ViewLocationExpander
builder.Services.AddControllersWithViews()
    .AddRazorOptions(options =>
    {
        options.ViewLocationExpanders.Add(new CustomViewLocationExpander());
    });

// 註冊 MapDBContext
builder.Services.AddDbContext<MapDBContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("MapDbConnectionString"),
        x => { x.EnableRetryOnFailure(); x.UseNetTopologySuite(); }));

// 註冊 HttpClient
builder.Services.AddHttpClient();

// 註冊 Repository
builder.Services.AddScoped<AdminInterface, AdminRepository>();
builder.Services.AddScoped<AccountInterface, AccountRepository>();
builder.Services.AddScoped<PortalInterface, PortalRepository>();
builder.Services.AddScoped<MapdataInterface, MapdataRepository>();
builder.Services.AddScoped<RoadProjectInterface, RoadProjectRepository>();

// ✅ 註冊 RoleManager<ApplicationRole>
builder.Services.AddScoped<RoleManager<ApplicationRole>>();
builder.Services.AddScoped<UserManager<ApplicationUser>>();

// 註冊 IEmailSender
builder.Services.Configure<EmailSettings>(builder.Configuration.GetSection("EmailSettings"));
builder.Services.AddTransient<IEmailSender, EmailSender>();

// 註冊 FilePathSettings
builder.Services.Configure<RMIS.Models.FilePathSettings>(builder.Configuration.GetSection("FilePaths"));

// 註冊 Google Maps Geocoding（地址 / 路名查詢座標）
builder.Services.Configure<RMIS.Helpers.GoogleMapsSettings>(builder.Configuration.GetSection("GoogleMaps"));
builder.Services.AddSingleton<RMIS.Helpers.GoogleGeocodingService>();

var app = builder.Build();

// ✅ 站前有 Cloudflare 代理：信任 X-Forwarded-Proto，讓 Request.IsHttps 能正確反映使用者端的原始連線協定
// 否則即使使用者是用 https 連線，UseHsts() 仍會因為判斷成 http 而不加上 Strict-Transport-Security 標頭
// 注意：若來源伺服器未限制僅接受 Cloudflare IP 的連線，此標頭理論上可被偽造，建議搭配防火牆白名單 Cloudflare IP 範圍
app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedProto
});

// ✅ 防止 Clickjacking：所有回應一律禁止被其他網站以 frame/iframe 嵌入
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'";
    await next();
});

// ✅ 上傳大小超過上限時回傳 413 JSON 明確錯誤訊息（需在讀取請求內容的 Middleware 之前）
app.UseMiddleware<RequestSizeLimitMiddleware>();

app.UseSession();
// ✅ 正確的 Middleware 執行順序
app.UseRouting(); // 🔹 必須先執行 Routing

app.UseAuthentication(); // ✅ 確保認證 Middleware 在 Authorization 之前
app.UseAuthorization();

app.UseMiddleware<SessionExpirationMiddleware>(); // ✅ 檢查 Session 過期，過期則清除 Cookie 並重導向
app.UseMiddleware<LoggingMiddleware>(); // ✅ 確保日誌記錄中間件啟動

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
}

// ✅ HSTS 不分環境一律套用，避免依賴伺服器上 ASPNETCORE_ENVIRONMENT 的實際設定值
app.UseHsts();

app.UseHttpsRedirection();

// ✅ 設定靜態檔案
app.UseStaticFiles(); // 允許讀取 wwwroot 內的靜態文件

// ✅ 設定自訂靜態檔案目錄
var staticFilePaths = new Dictionary<string, string>
{
    { "/roadProject", app.Configuration["FilePaths:RoadProjectPhoto"]! },
    { "/constructNotice", app.Configuration["FilePaths:ConstructNoticePhoto"]! }
};

foreach (var path in staticFilePaths)
{
    var absolutePath = Path.GetFullPath(path.Value, app.Environment.ContentRootPath);
    Directory.CreateDirectory(absolutePath); // 確保目錄存在（不存在時建立）
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(absolutePath),
        RequestPath = path.Key
    });
}

//app.Use(async (context, next) =>
//{
//    var path = context.Request.Path.ToString().ToLower(); // 確保小寫比較
//    if (!context.User.Identity.IsAuthenticated &&
//        !path.StartsWith("/portal") &&
//        !path.StartsWith("/api/test/") &&  // 確保匹配 /api/Test/ 及其子路徑
//        !path.StartsWith("/css") &&
//        !path.StartsWith("/js") &&
//        !path.StartsWith("/images") &&
//        !path.Equals("/favicon.ico"))
//    {
//        context.Response.Redirect("/Portal/Login");
//        return;
//    }

//    await next();
//});


// ✅ 設定路由與預設頁面
app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Portal}/{action=Login}/{id?}"
);

app.Run();