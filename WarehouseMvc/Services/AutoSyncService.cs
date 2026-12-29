using Microsoft.Extensions.Options;

namespace WarehouseMvc.Services;

// 背景自動同步：每隔幾秒從 oneM2M 讀取全場狀態，寫回資料庫
// 讓「控制台」的即時地圖能反映模擬器中的變化（手動操作、障礙物…）
public class AutoSyncService(IServiceScopeFactory scopes, IOptions<WarehouseOptions> options,
                             ILogger<AutoSyncService> log) : BackgroundService
{
    // 給畫面顯示的最近一次同步結果
    public static DateTime? LastSyncAt { get; private set; }
    public static bool LastOk { get; private set; }
    public static string LastMessage { get; private set; } = "尚未同步";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        int seconds = options.Value.AutoSyncSeconds;
        if (seconds <= 0) return;
        await Task.Delay(TimeSpan.FromSeconds(3), ct);   // 等網站啟動完成

        bool? lastOk = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var sync = scope.ServiceProvider.GetRequiredService<StateSyncService>();
                var r = await sync.SyncAsync();
                LastSyncAt = DateTime.Now;
                LastOk = r.Ok;
                LastMessage = r.Message;
                if (lastOk != r.Ok)   // 狀態改變時才寫 log，避免洗版
                {
                    log.LogInformation("AutoSync {State}: {Msg}", r.Ok ? "online" : "offline", r.Message);
                    if (!r.Ok) OneM2MClient.ResetRegistration();
                    lastOk = r.Ok;
                }
            }
            catch (Exception ex)
            {
                LastOk = false;
                LastMessage = ex.Message;
            }
            await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
        }
    }
}
