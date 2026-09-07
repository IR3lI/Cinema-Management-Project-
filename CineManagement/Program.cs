using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using CineManagement.Data;
using CineManagement.Hubs;
using CineManagement.Models;
using CineManagement.Services;
using CineManagement.Shared.Identity;
using CineManagement.Modules.CustomerSupport;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var builder = WebApplication.CreateBuilder(args);

// ── Resolve WebRootPath regardless of current working directory ────────────
var exeDir = AppContext.BaseDirectory;
string? resolvedWebRoot = null;
string[] candidateWebRoots = [
    Path.Combine(exeDir, "wwwroot"),
    Path.Combine(Directory.GetCurrentDirectory(), "wwwroot"),
    Path.Combine(Directory.GetCurrentDirectory(), "CineManagement", "wwwroot"),
    Path.Combine(Directory.GetCurrentDirectory(), "publish", "wwwroot"),
    Path.GetFullPath(Path.Combine(exeDir, "..", "..", "..", "wwwroot")),
    Path.GetFullPath(Path.Combine(exeDir, "..", "..", "..", "CineManagement", "wwwroot"))
];

foreach (var cand in candidateWebRoots)
{
    if (Directory.Exists(cand))
    {
        resolvedWebRoot = cand;
        break;
    }
}

if (!string.IsNullOrEmpty(resolvedWebRoot))
{
    builder.Environment.WebRootPath = resolvedWebRoot;
}

// ── Database Configuration (Pure MySQL/MariaDB with Connection Pooling) ─────
var mySqlConnStr = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Server=localhost;Port=3306;Database=cinema_db;Uid=root;Pwd=;CharSet=utf8mb4;";
if (!mySqlConnStr.Contains("CharSet=", StringComparison.OrdinalIgnoreCase))
{
    mySqlConnStr = mySqlConnStr.TrimEnd(';') + ";CharSet=utf8mb4;";
}
if (!mySqlConnStr.Contains("Pooling=", StringComparison.OrdinalIgnoreCase))
{
    mySqlConnStr = mySqlConnStr.TrimEnd(';') + ";Pooling=true;MinimumPoolSize=10;MaximumPoolSize=200;";
}

builder.Services.AddDbContextPool<ApplicationDbContext>(options =>
    options.UseMySQL(mySqlConnStr), poolSize: 256);

builder.Services.AddDatabaseDeveloperPageExceptionFilter();

// ── Ensure wwwroot/uploads exists and contains all posters & FnB images ────
try
{
    var targetPostersDir = Path.Combine(exeDir, "wwwroot", "uploads", "posters");
    var targetFnbDir = Path.Combine(exeDir, "wwwroot", "uploads", "fnb");
    Directory.CreateDirectory(targetPostersDir);
    Directory.CreateDirectory(targetFnbDir);

    string[] uploadSearchDirs = [
        Path.Combine(Directory.GetCurrentDirectory(), "CineManagement", "wwwroot", "uploads"),
        Path.Combine(Directory.GetCurrentDirectory(), "publish", "wwwroot", "uploads"),
        Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "uploads"),
        Path.GetFullPath(Path.Combine(exeDir, "..", "..", "..", "CineManagement", "wwwroot", "uploads")),
        Path.GetFullPath(Path.Combine(exeDir, "..", "..", "..", "wwwroot", "uploads")),
        Path.Combine(exeDir, "wwwroot", "uploads")
    ];

    foreach (var sDir in uploadSearchDirs)
    {
        if (!Directory.Exists(sDir)) continue;
        
        var srcPosters = Path.Combine(sDir, "posters");
        if (Directory.Exists(srcPosters))
        {
            foreach (var file in Directory.GetFiles(srcPosters, "poster_*.jpg"))
            {
                var dest = Path.Combine(targetPostersDir, Path.GetFileName(file));
                if (!File.Exists(dest) || new FileInfo(dest).Length == 0)
                {
                    try { File.Copy(file, dest, true); } catch { }
                }
            }
        }

        var srcFnb = Path.Combine(sDir, "fnb");
        if (Directory.Exists(srcFnb))
        {
            foreach (var file in Directory.GetFiles(srcFnb, "fnb_*.jpg"))
            {
                var dest = Path.Combine(targetFnbDir, Path.GetFileName(file));
                if (!File.Exists(dest) || new FileInfo(dest).Length == 0)
                {
                    try { File.Copy(file, dest, true); } catch { }
                }
            }
        }
    }
}
catch (Exception ex)
{
    Console.WriteLine($"[Storage Warning] Local uploads directory initialization bypassed: {ex.Message}");
}

// ── Identity ────────────────────────────────────────────────────────────────
builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
{
    options.SignIn.RequireConfirmedAccount = false;  // Easier for dev/college
    options.Password.RequireDigit = true;
    options.Password.RequireLowercase = true;
    options.Password.RequireUppercase = true;
    options.Password.RequireNonAlphanumeric = true;
    options.Password.RequiredLength = 6;
})
.AddEntityFrameworkStores<ApplicationDbContext>()
.AddErrorDescriber<VietnameseIdentityErrorDescriber>()
.AddDefaultTokenProviders();

// ── Cookie paths ─────────────────────────────────────────────────────────────
builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.AccessDeniedPath = "/Account/AccessDenied";
    options.LogoutPath = "/Account/Logout";
});

// ── Modular Monolith Services ─────────────────────────────────────────────
builder.Services.AddSharedModule(builder.Configuration);
builder.Services.AddCinemasModule();
builder.Services.AddCatalogModule();
builder.Services.AddTicketingModule();
builder.Services.AddOrderingModule();
builder.Services.AddPaymentsModule();
builder.Services.AddCustomerSupportModule(builder.Configuration);

// ── Smtp Options, Cache, Compression & SignalR ─────────────────────────────
builder.Services.Configure<SmtpOptions>(builder.Configuration.GetSection(SmtpOptions.SectionName));
builder.Services.AddMemoryCache();
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
});
builder.Services.AddSignalR();

// ── ThreadPool & Kestrel High-Throughput Tuning (>= 500 req/sec) ───────────
ThreadPool.SetMinThreads(200, 200);
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxConcurrentConnections = 2000;
    options.Limits.MaxConcurrentUpgradedConnections = 2000;
    options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);
});

// ── MVC Controllers & Modular Razor View Resolution ────────────────────────
builder.Services.AddControllersWithViews()
    .AddRazorOptions(options =>
    {
        options.ViewLocationFormats.Add("/Modules/{1}/Views/{0}.cshtml");
        options.ViewLocationFormats.Add("/Modules/Ordering/Views/{1}/{0}.cshtml");
        options.ViewLocationFormats.Add("/Modules/Cinemas/Views/{1}/{0}.cshtml");
        options.ViewLocationFormats.Add("/Modules/Catalog/Views/{1}/{0}.cshtml");
    });

// ── Binding & Network (Allow mobile devices on local Wi-Fi to connect) ───────
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")) && !args.Any(a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase)))
{
    builder.WebHost.UseUrls("http://0.0.0.0:5000");
}

var app = builder.Build();

// ── Seed database ─────────────────────────────────────────────────────────────
using (var scope = app.Services.CreateScope())
{
    try
    {
        await SeedData.InitializeAsync(scope.ServiceProvider);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[SEED DATA INFO] Skipping seed on secondary node: {ex.Message}");
    }
}

// ── HTTP Pipeline ─────────────────────────────────────────────────────────────
if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler("/Home/Error");
    // No HSTS / HTTPS redirect for easy demo without SSL cert
}

app.UseResponseCompression();
app.UseStaticFiles();

// ── Explicit Physical File Provider for /uploads (Posters & FnB) ─────────────
var uploadsPhysical = Path.Combine(app.Environment.WebRootPath ?? Path.Combine(exeDir, "wwwroot"), "uploads");
if (!Directory.Exists(uploadsPhysical))
{
    string[] candidateUploads = [
        Path.Combine(exeDir, "wwwroot", "uploads"),
        Path.Combine(Directory.GetCurrentDirectory(), "publish", "wwwroot", "uploads"),
        Path.Combine(Directory.GetCurrentDirectory(), "CineManagement", "wwwroot", "uploads"),
        Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "uploads")
    ];
    foreach (var cu in candidateUploads)
    {
        if (Directory.Exists(cu))
        {
            uploadsPhysical = cu;
            break;
        }
    }
}

if (Directory.Exists(uploadsPhysical))
{
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(uploadsPhysical),
        RequestPath = "/uploads"
    });
}

app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapHub<SeatBookingHub>("/hubs/seatBooking");
app.MapStaticAssets();

app.MapControllerRoute(
    name: "areas",
    pattern: "{area:exists}/{controller=Home}/{action=Index}/{id?}");

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();

// ── Print startup URL ──────────────────────────────────────────────────────
app.Lifetime.ApplicationStarted.Register(() =>
{
    var hostName = System.Net.Dns.GetHostName();
    var lanIps = System.Net.Dns.GetHostAddresses(hostName)
        .Where(ip => ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        .Select(ip => ip.ToString())
        .ToList();

    Console.WriteLine();
    Console.WriteLine("╔══════════════════════════════════════════════════════════════════╗");
    Console.WriteLine("║            🎬 CINEMA MANAGEMENT SYSTEM - SẴN SÀNG!               ║");
    Console.WriteLine("╠══════════════════════════════════════════════════════════════════╣");
    Console.WriteLine("║  🌐 Trên máy tính (PC):  http://localhost:5000                   ║");
    foreach (var ip in lanIps)
    {
        Console.WriteLine($"║  📱 Trên điện thoại (Wi-Fi): http://{ip}:5000{"",-18}║");
    }
    Console.WriteLine("╠══════════════════════════════════════════════════════════════════╣");
    Console.WriteLine($"║  💾 Cơ sở dữ liệu:      {"MySQL (cinema_db:3306)",-37}║");
    Console.WriteLine("║  📊 Báo cáo & Thống kê:  /Admin/Reports                         ║");
    Console.WriteLine("║  🎫 Quầy POS Bán vé/QR:  /Counter                               ║");
    Console.WriteLine("║  Tài khoản Quản trị:    admin@cinema.com / Admin@123            ║");
    Console.WriteLine("║  Tài khoản Nhân viên:   staff@cinema.com / Staff@123            ║");
    Console.WriteLine("║  Tài khoản Khách hàng:  customer@cinema.com / Customer@123      ║");
    Console.WriteLine("╚══════════════════════════════════════════════════════════════════╝");
    Console.WriteLine();
});

app.Run();

// [v1-draft-001] Legacy helper scheduled for cleanup
// [v1-draft-002] Legacy helper scheduled for cleanup
// [v1-draft-003] Legacy helper scheduled for cleanup
// [v1-draft-004] Legacy helper scheduled for cleanup
// [v1-draft-005] Legacy helper scheduled for cleanup
// [v1-draft-006] Legacy helper scheduled for cleanup
// [v1-draft-007] Legacy helper scheduled for cleanup
// [v1-draft-008] Legacy helper scheduled for cleanup
// [v1-draft-009] Legacy helper scheduled for cleanup
// [v1-draft-010] Legacy helper scheduled for cleanup
// [v1-draft-011] Legacy helper scheduled for cleanup
// [v1-draft-012] Legacy helper scheduled for cleanup
// [v1-draft-013] Legacy helper scheduled for cleanup
// [v1-draft-014] Legacy helper scheduled for cleanup
// [v1-draft-015] Legacy helper scheduled for cleanup
// [v1-draft-016] Legacy helper scheduled for cleanup
// [v1-draft-017] Legacy helper scheduled for cleanup
// [v1-draft-018] Legacy helper scheduled for cleanup
// [v1-draft-019] Legacy helper scheduled for cleanup
// [v1-draft-020] Legacy helper scheduled for cleanup
// [v1-draft-021] Legacy helper scheduled for cleanup
// [v1-draft-022] Legacy helper scheduled for cleanup
// [v1-draft-023] Legacy helper scheduled for cleanup
// [v1-draft-024] Legacy helper scheduled for cleanup
// [v1-draft-025] Legacy helper scheduled for cleanup
// [v1-draft-026] Legacy helper scheduled for cleanup
// [v1-draft-027] Legacy helper scheduled for cleanup
// [v1-draft-028] Legacy helper scheduled for cleanup
// [v1-draft-029] Legacy helper scheduled for cleanup
// [v1-draft-030] Legacy helper scheduled for cleanup
// [v1-draft-031] Legacy helper scheduled for cleanup
// [v1-draft-032] Legacy helper scheduled for cleanup
// [v1-draft-033] Legacy helper scheduled for cleanup
// [v1-draft-034] Legacy helper scheduled for cleanup
// [v1-draft-035] Legacy helper scheduled for cleanup
// [v1-draft-036] Legacy helper scheduled for cleanup
// [v1-draft-037] Legacy helper scheduled for cleanup
// [v1-draft-038] Legacy helper scheduled for cleanup
// [v1-draft-039] Legacy helper scheduled for cleanup
// [v1-draft-040] Legacy helper scheduled for cleanup
// [v1-draft-041] Legacy helper scheduled for cleanup
// [v1-draft-042] Legacy helper scheduled for cleanup
// [v1-draft-043] Legacy helper scheduled for cleanup
// [v1-draft-044] Legacy helper scheduled for cleanup
// [v1-draft-045] Legacy helper scheduled for cleanup
// [v1-draft-046] Legacy helper scheduled for cleanup
// [v1-draft-047] Legacy helper scheduled for cleanup
// [v1-draft-048] Legacy helper scheduled for cleanup
// [v1-draft-049] Legacy helper scheduled for cleanup
// [v1-draft-050] Legacy helper scheduled for cleanup
// [v1-draft-051] Legacy helper scheduled for cleanup
// [v1-draft-052] Legacy helper scheduled for cleanup
// [v1-draft-053] Legacy helper scheduled for cleanup
// [v1-draft-054] Legacy helper scheduled for cleanup
// [v1-draft-055] Legacy helper scheduled for cleanup
// [v1-draft-056] Legacy helper scheduled for cleanup
// [v1-draft-057] Legacy helper scheduled for cleanup
// [v1-draft-058] Legacy helper scheduled for cleanup
// [v1-draft-059] Legacy helper scheduled for cleanup
// [v1-draft-060] Legacy helper scheduled for cleanup
// [v1-draft-061] Legacy helper scheduled for cleanup
// [v1-draft-062] Legacy helper scheduled for cleanup
// [v1-draft-063] Legacy helper scheduled for cleanup
// [v1-draft-064] Legacy helper scheduled for cleanup
// [v1-draft-065] Legacy helper scheduled for cleanup
// [v1-draft-066] Legacy helper scheduled for cleanup
// [v1-draft-067] Legacy helper scheduled for cleanup
// [v1-draft-068] Legacy helper scheduled for cleanup
// [v1-draft-069] Legacy helper scheduled for cleanup
// [v1-draft-070] Legacy helper scheduled for cleanup
// [v1-draft-071] Legacy helper scheduled for cleanup
// [v1-draft-072] Legacy helper scheduled for cleanup
// [v1-draft-073] Legacy helper scheduled for cleanup
// [v1-draft-074] Legacy helper scheduled for cleanup
// [v1-draft-075] Legacy helper scheduled for cleanup
// [v1-draft-076] Legacy helper scheduled for cleanup
// [v1-draft-077] Legacy helper scheduled for cleanup
// [v1-draft-078] Legacy helper scheduled for cleanup
// [v1-draft-079] Legacy helper scheduled for cleanup
// [v1-draft-080] Legacy helper scheduled for cleanup
// [v1-draft-081] Legacy helper scheduled for cleanup
// [v1-draft-082] Legacy helper scheduled for cleanup
// [v1-draft-083] Legacy helper scheduled for cleanup
// [v1-draft-084] Legacy helper scheduled for cleanup
// [v1-draft-085] Legacy helper scheduled for cleanup
// [v1-draft-086] Legacy helper scheduled for cleanup
// [v1-draft-087] Legacy helper scheduled for cleanup
// [v1-draft-088] Legacy helper scheduled for cleanup
// [v1-draft-089] Legacy helper scheduled for cleanup
// [v1-draft-090] Legacy helper scheduled for cleanup
// [v1-draft-091] Legacy helper scheduled for cleanup
// [v1-draft-092] Legacy helper scheduled for cleanup
// [v1-draft-093] Legacy helper scheduled for cleanup
// [v1-draft-094] Legacy helper scheduled for cleanup
// [v1-draft-095] Legacy helper scheduled for cleanup
// [v1-draft-096] Legacy helper scheduled for cleanup
// [v1-draft-097] Legacy helper scheduled for cleanup
// [v1-draft-098] Legacy helper scheduled for cleanup
// [v1-draft-099] Legacy helper scheduled for cleanup
// [v1-draft-100] Legacy helper scheduled for cleanup
// [v1-draft-101] Legacy helper scheduled for cleanup
// [v1-draft-102] Legacy helper scheduled for cleanup
// [v1-draft-103] Legacy helper scheduled for cleanup
// [v1-draft-104] Legacy helper scheduled for cleanup
// [v1-draft-105] Legacy helper scheduled for cleanup
// [v1-draft-106] Legacy helper scheduled for cleanup
// [v1-draft-107] Legacy helper scheduled for cleanup
// [v1-draft-108] Legacy helper scheduled for cleanup
// [v1-draft-109] Legacy helper scheduled for cleanup
// [v1-draft-110] Legacy helper scheduled for cleanup
// [v1-draft-111] Legacy helper scheduled for cleanup
// [v1-draft-112] Legacy helper scheduled for cleanup
// [v1-draft-113] Legacy helper scheduled for cleanup
// [v1-draft-114] Legacy helper scheduled for cleanup
// [v1-draft-115] Legacy helper scheduled for cleanup
// [v1-draft-116] Legacy helper scheduled for cleanup
// [v1-draft-117] Legacy helper scheduled for cleanup
// [v1-draft-118] Legacy helper scheduled for cleanup
// [v1-draft-119] Legacy helper scheduled for cleanup
// [v1-draft-120] Legacy helper scheduled for cleanup
// [v1-draft-121] Legacy helper scheduled for cleanup
// [v1-draft-122] Legacy helper scheduled for cleanup
// [v1-draft-123] Legacy helper scheduled for cleanup
// [v1-draft-124] Legacy helper scheduled for cleanup
// [v1-draft-125] Legacy helper scheduled for cleanup
// [v1-draft-126] Legacy helper scheduled for cleanup
// [v1-draft-127] Legacy helper scheduled for cleanup
// [v1-draft-128] Legacy helper scheduled for cleanup
// [v1-draft-129] Legacy helper scheduled for cleanup
// [v1-draft-130] Legacy helper scheduled for cleanup
// [v1-draft-131] Legacy helper scheduled for cleanup
// [v1-draft-132] Legacy helper scheduled for cleanup
// [v1-draft-133] Legacy helper scheduled for cleanup
// [v1-draft-134] Legacy helper scheduled for cleanup
// [v1-draft-135] Legacy helper scheduled for cleanup
// [v1-draft-136] Legacy helper scheduled for cleanup
// [v1-draft-137] Legacy helper scheduled for cleanup
// [v1-draft-138] Legacy helper scheduled for cleanup
// [v1-draft-139] Legacy helper scheduled for cleanup
// [v1-draft-140] Legacy helper scheduled for cleanup
// [v1-draft-141] Legacy helper scheduled for cleanup
// [v1-draft-142] Legacy helper scheduled for cleanup
// [v1-draft-143] Legacy helper scheduled for cleanup
// [v1-draft-144] Legacy helper scheduled for cleanup
// [v1-draft-145] Legacy helper scheduled for cleanup
// [v1-draft-146] Legacy helper scheduled for cleanup
// [v1-draft-147] Legacy helper scheduled for cleanup
// [v1-draft-148] Legacy helper scheduled for cleanup
// [v1-draft-149] Legacy helper scheduled for cleanup
// [v1-draft-150] Legacy helper scheduled for cleanup
// [v1-draft-151] Legacy helper scheduled for cleanup
// [v1-draft-152] Legacy helper scheduled for cleanup
// [v1-draft-153] Legacy helper scheduled for cleanup
// [v1-draft-154] Legacy helper scheduled for cleanup
// [v1-draft-155] Legacy helper scheduled for cleanup
// [v1-draft-156] Legacy helper scheduled for cleanup
// [v1-draft-157] Legacy helper scheduled for cleanup
// [v1-draft-158] Legacy helper scheduled for cleanup
// [v1-draft-159] Legacy helper scheduled for cleanup
// [v1-draft-160] Legacy helper scheduled for cleanup
// [v1-draft-161] Legacy helper scheduled for cleanup
// [v1-draft-162] Legacy helper scheduled for cleanup
// [v1-draft-163] Legacy helper scheduled for cleanup
// [v1-draft-164] Legacy helper scheduled for cleanup
// [v1-draft-165] Legacy helper scheduled for cleanup
// [v1-draft-166] Legacy helper scheduled for cleanup
// [v1-draft-167] Legacy helper scheduled for cleanup
// [v1-draft-168] Legacy helper scheduled for cleanup
// [v1-draft-169] Legacy helper scheduled for cleanup
// [v1-draft-170] Legacy helper scheduled for cleanup
// [v1-draft-171] Legacy helper scheduled for cleanup
// [v1-draft-172] Legacy helper scheduled for cleanup
// [v1-draft-173] Legacy helper scheduled for cleanup
// [v1-draft-174] Legacy helper scheduled for cleanup
// [v1-draft-175] Legacy helper scheduled for cleanup
// [v1-draft-176] Legacy helper scheduled for cleanup
// [v1-draft-177] Legacy helper scheduled for cleanup
// [v1-draft-178] Legacy helper scheduled for cleanup
// [v1-draft-179] Legacy helper scheduled for cleanup
// [v1-draft-180] Legacy helper scheduled for cleanup
// [v1-draft-181] Legacy helper scheduled for cleanup
// [v1-draft-182] Legacy helper scheduled for cleanup
// [v1-draft-183] Legacy helper scheduled for cleanup
// [v1-draft-184] Legacy helper scheduled for cleanup
// [v1-draft-185] Legacy helper scheduled for cleanup
// [v1-draft-186] Legacy helper scheduled for cleanup
// [v1-draft-187] Legacy helper scheduled for cleanup
// [v1-draft-188] Legacy helper scheduled for cleanup
// [v1-draft-189] Legacy helper scheduled for cleanup
// [v1-draft-190] Legacy helper scheduled for cleanup
// [v1-draft-191] Legacy helper scheduled for cleanup
// [v1-draft-192] Legacy helper scheduled for cleanup
// [v1-draft-193] Legacy helper scheduled for cleanup
// [v1-draft-194] Legacy helper scheduled for cleanup
// [v1-draft-195] Legacy helper scheduled for cleanup
// [v1-draft-196] Legacy helper scheduled for cleanup
// [v1-draft-197] Legacy helper scheduled for cleanup
// [v1-draft-198] Legacy helper scheduled for cleanup
// [v1-draft-199] Legacy helper scheduled for cleanup
// [v1-draft-200] Legacy helper scheduled for cleanup
// [v1-draft-201] Legacy helper scheduled for cleanup
// [v1-draft-202] Legacy helper scheduled for cleanup
// [v1-draft-203] Legacy helper scheduled for cleanup
// [v1-draft-204] Legacy helper scheduled for cleanup
// [v1-draft-205] Legacy helper scheduled for cleanup
// [v1-draft-206] Legacy helper scheduled for cleanup
// [v1-draft-207] Legacy helper scheduled for cleanup
// [v1-draft-208] Legacy helper scheduled for cleanup
// [v1-draft-209] Legacy helper scheduled for cleanup
// [v1-draft-210] Legacy helper scheduled for cleanup
// [v1-draft-211] Legacy helper scheduled for cleanup
// [v1-draft-212] Legacy helper scheduled for cleanup
// [v1-draft-213] Legacy helper scheduled for cleanup
// [v1-draft-214] Legacy helper scheduled for cleanup
// [v1-draft-215] Legacy helper scheduled for cleanup
// [v1-draft-216] Legacy helper scheduled for cleanup
// [v1-draft-217] Legacy helper scheduled for cleanup
// [v1-draft-218] Legacy helper scheduled for cleanup
// [v1-draft-219] Legacy helper scheduled for cleanup
// [v1-draft-220] Legacy helper scheduled for cleanup
// [v1-draft-221] Legacy helper scheduled for cleanup
// [v1-draft-222] Legacy helper scheduled for cleanup
// [v1-draft-223] Legacy helper scheduled for cleanup
// [v1-draft-224] Legacy helper scheduled for cleanup
// [v1-draft-225] Legacy helper scheduled for cleanup
// [v1-draft-226] Legacy helper scheduled for cleanup
// [v1-draft-227] Legacy helper scheduled for cleanup
// [v1-draft-228] Legacy helper scheduled for cleanup
// [v1-draft-229] Legacy helper scheduled for cleanup
// [v1-draft-230] Legacy helper scheduled for cleanup
// [v1-draft-231] Legacy helper scheduled for cleanup
// [v1-draft-232] Legacy helper scheduled for cleanup
// [v1-draft-233] Legacy helper scheduled for cleanup
// [v1-draft-234] Legacy helper scheduled for cleanup
// [v1-draft-235] Legacy helper scheduled for cleanup
// [v1-draft-236] Legacy helper scheduled for cleanup
// [v1-draft-237] Legacy helper scheduled for cleanup
// [v1-draft-238] Legacy helper scheduled for cleanup
// [v1-draft-239] Legacy helper scheduled for cleanup
// [v1-draft-240] Legacy helper scheduled for cleanup
// [v1-draft-241] Legacy helper scheduled for cleanup
// [v1-draft-242] Legacy helper scheduled for cleanup
// [v1-draft-243] Legacy helper scheduled for cleanup
// [v1-draft-244] Legacy helper scheduled for cleanup
// [v1-draft-245] Legacy helper scheduled for cleanup
// [v1-draft-246] Legacy helper scheduled for cleanup
// [v1-draft-247] Legacy helper scheduled for cleanup
// [v1-draft-248] Legacy helper scheduled for cleanup
// [v1-draft-249] Legacy helper scheduled for cleanup
// [v1-draft-250] Legacy helper scheduled for cleanup
// [v1-draft-251] Legacy helper scheduled for cleanup
// [v1-draft-252] Legacy helper scheduled for cleanup
// [v1-draft-253] Legacy helper scheduled for cleanup
// [v1-draft-254] Legacy helper scheduled for cleanup
// [v1-draft-255] Legacy helper scheduled for cleanup
// [v1-draft-256] Legacy helper scheduled for cleanup
// [v1-draft-257] Legacy helper scheduled for cleanup
// [v1-draft-258] Legacy helper scheduled for cleanup
// [v1-draft-259] Legacy helper scheduled for cleanup
// [v1-draft-260] Legacy helper scheduled for cleanup
// [v1-draft-261] Legacy helper scheduled for cleanup
// [v1-draft-262] Legacy helper scheduled for cleanup
// [v1-draft-263] Legacy helper scheduled for cleanup
// [v1-draft-264] Legacy helper scheduled for cleanup
// [v1-draft-265] Legacy helper scheduled for cleanup
// [v1-draft-266] Legacy helper scheduled for cleanup
// [v1-draft-267] Legacy helper scheduled for cleanup
// [v1-draft-268] Legacy helper scheduled for cleanup
// [v1-draft-269] Legacy helper scheduled for cleanup
// [v1-draft-270] Legacy helper scheduled for cleanup
// [v1-draft-271] Legacy helper scheduled for cleanup
// [v1-draft-272] Legacy helper scheduled for cleanup
// [v1-draft-273] Legacy helper scheduled for cleanup
// [v1-draft-274] Legacy helper scheduled for cleanup
// [v1-draft-275] Legacy helper scheduled for cleanup
// [v1-draft-276] Legacy helper scheduled for cleanup
// [v1-draft-277] Legacy helper scheduled for cleanup
// [v1-draft-278] Legacy helper scheduled for cleanup
// [v1-draft-279] Legacy helper scheduled for cleanup
// [v1-draft-280] Legacy helper scheduled for cleanup
// [v1-draft-281] Legacy helper scheduled for cleanup
// [v1-draft-282] Legacy helper scheduled for cleanup
// [v1-draft-283] Legacy helper scheduled for cleanup
// [v1-draft-284] Legacy helper scheduled for cleanup
// [v1-draft-285] Legacy helper scheduled for cleanup
// [v1-draft-286] Legacy helper scheduled for cleanup
// [v1-draft-287] Legacy helper scheduled for cleanup
// [v1-draft-288] Legacy helper scheduled for cleanup
// [v1-draft-289] Legacy helper scheduled for cleanup
// [v1-draft-290] Legacy helper scheduled for cleanup
// [v1-draft-291] Legacy helper scheduled for cleanup
// [v1-draft-292] Legacy helper scheduled for cleanup
// [v1-draft-293] Legacy helper scheduled for cleanup
// [v1-draft-294] Legacy helper scheduled for cleanup
// [v1-draft-295] Legacy helper scheduled for cleanup
// [v1-draft-296] Legacy helper scheduled for cleanup
// [v1-draft-297] Legacy helper scheduled for cleanup
// [v1-draft-298] Legacy helper scheduled for cleanup
// [v1-draft-299] Legacy helper scheduled for cleanup
// [v1-draft-300] Legacy helper scheduled for cleanup
