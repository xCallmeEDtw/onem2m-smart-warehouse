using Microsoft.EntityFrameworkCore;
using WarehouseMvc.Data;
using WarehouseMvc.Services;

var builder = WebApplication.CreateBuilder(args);

// 註冊 MVC 服務（Controller + View）
builder.Services.AddControllersWithViews();

// 註冊 EF Core，連線字串取自 appsettings.json 的 "WarehouseDb"
builder.Services.AddDbContext<WarehouseDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("WarehouseDb")));

// 系統設定：appsettings.json 的 "Warehouse" 區段（CSE、規劃服務位址等）
builder.Services.Configure<WarehouseOptions>(builder.Configuration.GetSection("Warehouse"));

// 對外連線的 HTTP 客戶端
builder.Services.AddHttpClient<OneM2MClient>(c => c.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddHttpClient<PlannerClient>(c => c.Timeout = TimeSpan.FromSeconds(300)); // LLM 可能較慢
builder.Services.AddHttpClient<SimulatorClient>(c => c.Timeout = TimeSpan.FromSeconds(10));

// 調度核心服務（每個 Request 一份）
builder.Services.AddScoped<PddlBuilder>();
builder.Services.AddScoped<StateSyncService>();
builder.Services.AddScoped<DispatchService>();

// 計畫執行器：背景服務（整個網站一個），逐步把指令寫入 oneM2M
builder.Services.AddSingleton<PlanExecutor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PlanExecutor>());

// 自動同步：每隔幾秒從 oneM2M 讀取全場狀態寫回資料庫
builder.Services.AddHostedService<AutoSyncService>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseRouting();

app.UseAuthorization();

app.MapStaticAssets();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();

app.Run();
