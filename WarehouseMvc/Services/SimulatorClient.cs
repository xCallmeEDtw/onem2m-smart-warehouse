using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace WarehouseMvc.Services;

// 倉儲模擬器的管理介面（非 oneM2M）：重置、套用場景
// 這是 Demo / 測試用的「上帝視角」操作，正式的設備控制一律走 oneM2M。
public class SimulatorClient(HttpClient http, IOptions<WarehouseOptions> options)
{
    private string Url(string path) => $"{options.Value.SimulatorUrl.TrimEnd('/')}/{path}";

    public async Task<(bool Ok, string Message)> ResetAsync()
    {
        try
        {
            var res = await http.PostAsync(Url("admin/reset"), null);
            return res.IsSuccessStatusCode ? (true, "模擬器已重置為預設場景") : (false, await res.Content.ReadAsStringAsync());
        }
        catch (Exception ex)
        {
            return (false, $"無法連線模擬器：{ex.Message}");
        }
    }

    // scenario = { agvs: { id: { node, battery } }, cargo: [ { id, weight, at } ], blocked: [ ... ] }
    public async Task<(bool Ok, string Message)> ApplyScenarioAsync(object scenario)
    {
        try
        {
            var res = await http.PostAsJsonAsync(Url("admin/scenario"), scenario);
            if (res.IsSuccessStatusCode) return (true, "場景已套用到模擬器");
            var body = await res.Content.ReadAsStringAsync();
            return (false, $"模擬器拒絕此場景：{body}");
        }
        catch (Exception ex)
        {
            return (false, $"無法連線模擬器：{ex.Message}");
        }
    }
}
