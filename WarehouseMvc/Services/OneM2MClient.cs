using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace WarehouseMvc.Services;

// appsettings.json 的 "Warehouse" 區段
public class WarehouseOptions
{
    public string InCseUrl { get; set; } = "http://127.0.0.1:8080";   // IN-CSE 位址
    public string InCseName { get; set; } = "cse-in";
    public string Originator { get; set; } = "COrchestrator";         // 本系統（IN-AE）的 originator
    public string AeName { get; set; } = "AE_Orchestrator";
    public string NotifyUrl { get; set; } = "http://127.0.0.1:5216/api/notify";
    public string PlannerUrl { get; set; } = "http://127.0.0.1:8000";  // Python 規劃服務
    public string SimulatorUrl { get; set; } = "http://127.0.0.1:9000"; // 倉儲模擬器（場景設定用）
    public int AutoSyncSeconds { get; set; } = 2;                       // 自動同步間隔，0 = 關閉
    public int BatteryLowThreshold { get; set; } = 30;
}

public class OneM2MException(HttpStatusCode status, string body)
    : Exception($"oneM2M HTTP {(int)status}: {body}")
{
    public HttpStatusCode Status { get; } = status;
}

// oneM2M HTTP 客戶端（TS-0009 HTTP binding、JSON 序列化）
// 本系統是註冊在 IN-CSE 的 IN-AE；存取 MN-CSE 上的設備資源時，
// 使用 SP-relative 路徑 "~/id-mn/cse-mn/..."，由 IN-CSE 透過 Mcc 轉送到 MN-CSE。
public class OneM2MClient(HttpClient http, IOptions<WarehouseOptions> options, ILogger<OneM2MClient> log)
{
    private readonly WarehouseOptions _opt = options.Value;
    private static bool _registered;   // AE 只需註冊一次

    public WarehouseOptions Options => _opt;

    private string Url(string path) => $"{_opt.InCseUrl.TrimEnd('/')}/{path.TrimStart('/')}";

    private HttpRequestMessage NewRequest(HttpMethod method, string path, string? originator = null)
    {
        var req = new HttpRequestMessage(method, Url(path));
        req.Headers.Add("X-M2M-Origin", originator ?? _opt.Originator);
        req.Headers.Add("X-M2M-RI", Guid.NewGuid().ToString("N")[..12]);
        req.Headers.Add("X-M2M-RVI", "3");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }

    private async Task<JsonElement> SendAsync(HttpRequestMessage req)
    {
        using var res = await http.SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) throw new OneM2MException(res.StatusCode, body);
        return string.IsNullOrWhiteSpace(body)
            ? default
            : JsonDocument.Parse(body).RootElement.Clone();
    }

    // RETRIEVE
    public Task<JsonElement> RetrieveAsync(string path, string? originator = null)
        => SendAsync(NewRequest(HttpMethod.Get, path, originator));

    // CREATE（ty = 資源類型，例如 2=AE、4=contentInstance）
    public Task<JsonElement> CreateAsync(string parentPath, int ty, object body, string? originator = null)
    {
        var req = NewRequest(HttpMethod.Post, parentPath, originator);
        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8);
        req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse($"application/json;ty={ty}");
        return SendAsync(req);
    }

    // 把 "/id-mn/cse-mn/AE_x/cnt" 這種絕對 CSE 路徑轉成 IN-CSE 可轉送的 SP-relative 路徑
    public static string SpRelative(string absolutePath) => "~/" + absolutePath.TrimStart('/');

    // 讀取某容器最新一筆 <contentInstance> 的 con（JSON）
    public async Task<JsonElement> GetLatestContentAsync(string containerAbsolutePath)
    {
        var root = await RetrieveAsync(SpRelative(containerAbsolutePath) + "/la");
        var con = root.GetProperty("m2m:cin").GetProperty("con");
        return con.ValueKind == JsonValueKind.String
            ? JsonDocument.Parse(con.GetString()!).RootElement.Clone()
            : con.Clone();
    }

    // 在某容器新增一筆 <contentInstance>（之後下發 AGV 指令會用到）
    public Task<JsonElement> CreateContentInstanceAsync(string containerAbsolutePath, object content)
        => CreateAsync(SpRelative(containerAbsolutePath), 4, new Dictionary<string, object>
        {
            ["m2m:cin"] = new Dictionary<string, object>
            {
                ["cnf"] = "application/json:0",
                ["con"] = JsonSerializer.Serialize(content)
            }
        });

    // 在 IN-CSE 註冊本系統的 AE（AE_Orchestrator）；已存在（409）視為成功
    public async Task EnsureRegisteredAsync()
    {
        if (_registered) return;
        try
        {
            await CreateAsync(_opt.InCseName, 2, new Dictionary<string, object>
            {
                ["m2m:ae"] = new Dictionary<string, object>
                {
                    ["rn"] = _opt.AeName,
                    ["api"] = "Nwarehouse.orchestrator",
                    ["rr"] = true,
                    ["srv"] = new[] { "3" },
                    ["poa"] = new[] { _opt.NotifyUrl },
                    ["lbl"] = new[] { "role:orchestrator" }
                }
            });
            log.LogInformation("Registered {Ae} on IN-CSE", _opt.AeName);
        }
        catch (OneM2MException ex) when (ex.Status is HttpStatusCode.Conflict or HttpStatusCode.Forbidden)
        {
            // 已註冊過（ACME 對重複註冊的 originator 回 403，其他 CSE 可能回 409）
        }
        _registered = true;
    }

    // 系統狀態頁用：IN-CSE 是否在線、底下註冊了哪些 remoteCSE
    public async Task<(bool Online, List<string> RemoteCses, string Message)> CheckAsync()
    {
        try
        {
            var root = await RetrieveAsync($"{_opt.InCseName}?fu=1&ty=16", "CAdmin");
            var list = root.TryGetProperty("m2m:uril", out var u) && u.ValueKind == JsonValueKind.Array
                ? u.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
                : new List<string>();
            return (true, list, "ok");
        }
        catch (Exception ex)
        {
            return (false, new List<string>(), ex.Message);
        }
    }

    // 系統啟動或 CSE 重啟後，讓下次重新註冊
    public static void ResetRegistration() => _registered = false;
}
