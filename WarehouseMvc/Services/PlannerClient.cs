using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace WarehouseMvc.Services;

// ---------- 規劃服務的回傳格式（對應 python/planner/app.py） ----------
public class GoalResult
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("rejected")] public bool Rejected { get; set; }
    [JsonPropertyName("goal_pddl")] public string? GoalPddl { get; set; }
    [JsonPropertyName("conditions")] public List<string> Conditions { get; set; } = new();
    [JsonPropertyName("desc")] public string? Desc { get; set; }
    [JsonPropertyName("attempts")] public int Attempts { get; set; }
    [JsonPropertyName("llm_ms")] public int LlmMs { get; set; }
}

public class PlanStepDto
{
    [JsonPropertyName("action")] public string Action { get; set; } = "";
    [JsonPropertyName("args")] public List<string> Args { get; set; } = new();
}

public class PlanResult
{
    [JsonPropertyName("solvable")] public bool Solvable { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("engine")] public string? Engine { get; set; }
    [JsonPropertyName("timeMs")] public int TimeMs { get; set; }
    [JsonPropertyName("length")] public int Length { get; set; }
    [JsonPropertyName("steps")] public List<PlanStepDto> Steps { get; set; } = new();
    [JsonPropertyName("error")] public string? Error { get; set; }
}

public class PlannerHealth
{
    public bool Online { get; set; }
    public bool LlmReachable { get; set; }
    public string? LlmModel { get; set; }
    public string Message { get; set; } = "";
}

public class LlmUnavailableException(string message) : Exception(message);

// 呼叫 Python 規劃服務（LLM 轉譯 goal + Fast Downward 求解）
public class PlannerClient(HttpClient http, IOptions<WarehouseOptions> options)
{
    private string Url(string path) => $"{options.Value.PlannerUrl.TrimEnd('/')}/{path}";

    // 自然語言 → PDDL goal
    public async Task<GoalResult> TranslateGoalAsync(string instruction,
        Dictionary<string, List<string>> objects, List<string> facts)
    {
        var res = await http.PostAsJsonAsync(Url("goal"), new { instruction, objects, facts });
        if ((int)res.StatusCode == 503)
            throw new LlmUnavailableException(await res.Content.ReadAsStringAsync());
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<GoalResult>())!;
    }

    // PDDL problem → 計畫（domain 使用規劃服務內建的 domain.pddl）
    public async Task<PlanResult> PlanAsync(string problem)
    {
        var res = await http.PostAsJsonAsync(Url("plan"), new { problem });
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<PlanResult>())!;
    }

    public async Task<PlannerHealth> HealthAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var doc = await http.GetFromJsonAsync<System.Text.Json.JsonElement>(Url("health"), cts.Token);
            var llm = doc.GetProperty("llm");
            return new PlannerHealth
            {
                Online = true,
                LlmReachable = llm.GetProperty("reachable").GetBoolean(),
                LlmModel = llm.GetProperty("model").GetString(),
                Message = llm.GetProperty("detail").GetString() ?? ""
            };
        }
        catch (Exception ex)
        {
            return new PlannerHealth { Online = false, Message = ex.Message };
        }
    }
}
