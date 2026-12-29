using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using WarehouseMvc.Data;
using WarehouseMvc.Models;

namespace WarehouseMvc.Services;

// Act：計畫執行器（背景服務，整個網站只有一個）
// 依序把計畫步驟寫入 AGV 的 cnt_command（oneM2M <contentInstance>），
// 每一步等 AGV 在 cnt_status 回報完成（lastCmdId 相符）才送下一步。
// 下發 move 前先查攝影機的 cnt_aisle_status；遇到障礙或步驟失敗 → 以最新狀態自動重新規劃。
public class PlanExecutor(IServiceScopeFactory scopes, ILogger<PlanExecutor> log) : BackgroundService
{
    public const int MaxReplans = 3;                         // 一個任務最多自動重新規劃幾次
    private static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(20);

    private readonly Channel<int> _queue = Channel.CreateUnbounded<int>();
    private readonly ConcurrentDictionary<int, bool> _stopRequests = new();

    public int? CurrentTaskId { get; private set; }

    private enum Outcome { Completed, NeedReplan, Stopped }

    // ---------- 給 Controller 呼叫 ----------
    public void Enqueue(int taskId) => _queue.Writer.TryWrite(taskId);
    public void RequestStop(int taskId) => _stopRequests[taskId] = true;

    // ---------- 背景主迴圈：一次只執行一個任務，避免兩個計畫互相干擾 ----------
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await RecoverInterruptedAsync();
        await foreach (var taskId in _queue.Reader.ReadAllAsync(ct))
        {
            CurrentTaskId = taskId;
            try
            {
                await RunTaskAsync(taskId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Task {Id} execution crashed", taskId);
                await MarkFailedAsync(taskId, $"執行時發生錯誤：{ex.Message}");
            }
            finally
            {
                CurrentTaskId = null;
                _stopRequests.TryRemove(taskId, out _);
            }
        }
    }

    // 網站重新啟動時，上次停在「執行中」的任務改成失敗
    private async Task RecoverInterruptedAsync()
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
            var stuck = await db.DispatchTasks.Where(t => t.Status == TaskStatuses.Executing).ToListAsync();
            foreach (var t in stuck)
            {
                t.Status = TaskStatuses.Failed;
                t.ResultMessage = "系統重新啟動，執行被中斷（可按「以最新狀態重新規劃」後再執行）";
                t.FinishedAt = DateTime.Now;
            }
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            log.LogWarning("Recover interrupted tasks failed: {Msg}", ex.Message);
        }
    }

    private async Task RunTaskAsync(int taskId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<WarehouseDbContext>();
        var m2m = sp.GetRequiredService<OneM2MClient>();
        var sync = sp.GetRequiredService<StateSyncService>();
        var dispatch = sp.GetRequiredService<DispatchService>();

        var task = await db.DispatchTasks.FirstAsync(t => t.TaskId == taskId, ct);
        int replans = 0;

        while (true)
        {
            // 重新規劃後可能變成：已攔截 / 失敗 / 已完成 → 結束
            if (task.Status != TaskStatuses.Planned && task.Status != TaskStatuses.Executing) return;

            var plan = await db.Plans.Include(p => p.Steps)
                                     .Where(p => p.TaskId == taskId)
                                     .OrderByDescending(p => p.Attempt)
                                     .FirstAsync(ct);
            task.Status = TaskStatuses.Executing;
            task.ResultMessage = $"執行中（第 {plan.Attempt} 次規劃的計畫，共 {plan.Steps.Count} 步）";
            await db.SaveChangesAsync(ct);

            var (outcome, reason) = await RunPlanAsync(db, m2m, sync, task, plan, ct);

            if (outcome == Outcome.Completed)
            {
                task.Status = TaskStatuses.Completed;
                task.ResultMessage = $"執行完成（共重新規劃 {replans} 次）";
                task.FinishedAt = DateTime.Now;
                await db.SaveChangesAsync(ct);
                return;
            }

            AbortRemaining(plan);
            if (outcome == Outcome.Stopped)
            {
                db.EventLogs.Add(new EventLog { TaskId = taskId, EventType = EventTypes.Info, Message = "使用者停止執行" });
                task.Status = TaskStatuses.Failed;
                task.ResultMessage = "使用者停止執行（可重新規劃後再執行）";
                task.FinishedAt = DateTime.Now;
                await db.SaveChangesAsync(ct);
                return;
            }

            // NeedReplan
            replans++;
            if (replans > MaxReplans)
            {
                task.Status = TaskStatuses.Failed;
                task.ResultMessage = $"已重新規劃 {MaxReplans} 次仍無法完成：{reason}";
                task.FinishedAt = DateTime.Now;
                await db.SaveChangesAsync(ct);
                return;
            }
            db.EventLogs.Add(new EventLog
            {
                TaskId = taskId, EventType = EventTypes.Replan,
                Message = $"第 {replans} 次自動重新規劃，原因：{reason}"
            });
            await db.SaveChangesAsync(ct);
            await dispatch.ReplanAsync(task, plan.Attempt + 1);   // 會先同步 oneM2M 狀態，再求解
        }
    }

    private async Task<(Outcome, string)> RunPlanAsync(WarehouseDbContext db, OneM2MClient m2m,
        StateSyncService sync, DispatchTask task, Plan plan, CancellationToken ct)
    {
        var devices = await db.Devices.AsNoTracking().ToDictionaryAsync(d => d.DeviceId, ct);
        var camera = devices.Values.FirstOrDefault(d => d.Kind == "Camera" && d.ResourcePath != null);

        foreach (var step in plan.Steps.Where(s => s.Status == StepStatuses.Pending).OrderBy(s => s.Seq))
        {
            if (_stopRequests.ContainsKey(task.TaskId)) return (Outcome.Stopped, "使用者停止");
            ct.ThrowIfCancellationRequested();

            if (step.DeviceId is null || !devices.TryGetValue(step.DeviceId, out var dev) || dev.ResourcePath is null)
            {
                await FailStepAsync(db, step, "找不到執行設備");
                return (Outcome.NeedReplan, $"步驟 {step.Seq} 找不到執行設備");
            }

            var args = step.Args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var cmdId = $"t{task.TaskId}-p{plan.PlanId}-s{step.Seq}";
            var command = BuildCommand(step.ActionName, args, cmdId);

            // ---- 下發前檢查：目標節點是否被攝影機偵測到障礙 ----
            if (step.ActionName is "move" or "move-low" && args.Length >= 3 && camera is not null)
            {
                var target = args[2];
                if (await IsBlockedAsync(m2m, camera.ResourcePath!, target))
                {
                    db.EventLogs.Add(new EventLog
                    {
                        TaskId = task.TaskId, NodeId = target, EventType = EventTypes.Obstacle,
                        Message = $"攝影機回報 {target} 有障礙，暫停下發步驟 {step.Seq}（{step.ActionName} {step.Args}）"
                    });
                    await db.SaveChangesAsync(ct);
                    return (Outcome.NeedReplan, $"{target} 出現障礙");
                }
            }

            // ---- 寫入 cnt_command ----
            try
            {
                await m2m.CreateContentInstanceAsync($"{dev.ResourcePath}/cnt_command", command);
            }
            catch (Exception ex)
            {
                await FailStepAsync(db, step, $"下發失敗：{ex.Message}");
                return (Outcome.NeedReplan, $"步驟 {step.Seq} 下發失敗");
            }
            step.Status = StepStatuses.Sent;
            step.SentAt = DateTime.Now;
            await db.SaveChangesAsync(ct);

            // ---- 等 AGV 在 cnt_status 回報（lastCmdId 相符）----
            var ack = await WaitAckAsync(m2m, dev.ResourcePath, cmdId, ct);
            if (ack is null)
            {
                await FailStepAsync(db, step, "等待回報逾時");
                return (Outcome.NeedReplan, $"步驟 {step.Seq} 等待回報逾時");
            }

            var (result, error) = ack.Value;
            if (result != "ok")
            {
                await FailStepAsync(db, step, error ?? "設備回報錯誤");
                db.EventLogs.Add(new EventLog
                {
                    TaskId = task.TaskId, EventType = EventTypes.Info,
                    Message = $"步驟 {step.Seq}（{step.ActionName} {step.Args}）被設備拒絕：{error}"
                });
                await db.SaveChangesAsync(ct);
                return (Outcome.NeedReplan, $"步驟 {step.Seq} 失敗：{error}");
            }

            step.Status = StepStatuses.Done;
            step.AckAt = DateTime.Now;
            await db.SaveChangesAsync(ct);
            await sync.SyncAsync();     // 更新資料庫中的 AGV 位置、電量、貨物
        }
        return (Outcome.Completed, "");
    }

    // PDDL 動作 → 設備指令（格式需與 python/devices/world.py 一致）
    private static Dictionary<string, object> BuildCommand(string action, string[] a, string cmdId) => action switch
    {
        "move" or "move-low" => new() { ["cmdId"] = cmdId, ["action"] = "move", ["to"] = a.ElementAtOrDefault(2) ?? "" },
        "pick" or "pick-from-slot" => new() { ["cmdId"] = cmdId, ["action"] = "pick", ["cargo"] = a.ElementAtOrDefault(1) ?? "" },
        "drop" => new() { ["cmdId"] = cmdId, ["action"] = "drop", ["cargo"] = a.ElementAtOrDefault(1) ?? "" },
        "charge" => new() { ["cmdId"] = cmdId, ["action"] = "charge" },
        _ => new() { ["cmdId"] = cmdId, ["action"] = action }
    };

    private static async Task<bool> IsBlockedAsync(OneM2MClient m2m, string cameraPath, string node)
    {
        try
        {
            var s = await m2m.GetLatestContentAsync($"{cameraPath}/cnt_aisle_status");
            return s.TryGetProperty("blocked", out var b) && b.ValueKind == JsonValueKind.Array &&
                   b.EnumerateArray().Any(x => x.GetString() == node);
        }
        catch
        {
            return false;   // 攝影機讀不到時不阻擋，交給設備端的物理檢查
        }
    }

    // 等設備在 cnt_status 回報指定 cmdId 的結果（手動控制頁也會用到）
    public static async Task<(string Result, string? Error)?> WaitAckAsync(
        OneM2MClient m2m, string devicePath, string cmdId, CancellationToken ct, TimeSpan? timeout = null)
    {
        var deadline = DateTime.Now + (timeout ?? AckTimeout);
        while (DateTime.Now < deadline)
        {
            await Task.Delay(300, ct);
            try
            {
                var s = await m2m.GetLatestContentAsync($"{devicePath}/cnt_status");
                if (Str(s, "lastCmdId") == cmdId)
                    return (Str(s, "result") ?? "error", Str(s, "error"));
            }
            catch
            {
                // 暫時讀不到就繼續等
            }
        }
        return null;
    }

    private static async Task FailStepAsync(WarehouseDbContext db, PlanStep step, string msg)
    {
        step.Status = StepStatuses.Failed;
        step.AckAt = DateTime.Now;
        step.ErrorMessage = msg.Length > 300 ? msg[..299] : msg;
        await db.SaveChangesAsync();
    }

    private static void AbortRemaining(Plan plan)
    {
        foreach (var s in plan.Steps.Where(s => s.Status is StepStatuses.Pending or StepStatuses.Sent))
            s.Status = StepStatuses.Aborted;
    }

    private async Task MarkFailedAsync(int taskId, string msg)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<WarehouseDbContext>();
            var t = await db.DispatchTasks.FindAsync(taskId);
            if (t is null) return;
            t.Status = TaskStatuses.Failed;
            t.ResultMessage = msg.Length > 500 ? msg[..499] : msg;
            t.FinishedAt = DateTime.Now;
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            log.LogError(ex, "MarkFailed {Id}", taskId);
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}
