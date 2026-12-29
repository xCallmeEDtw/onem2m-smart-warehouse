using WarehouseMvc.Data;
using WarehouseMvc.Models;

namespace WarehouseMvc.Services;

// 調度流程：Sense（同步狀態）→ Plan（LLM 轉譯 goal + PDDL 求解）→ 存檔
// （Act：逐步下發指令，下一階段實作）
public class DispatchService(
    WarehouseDbContext db,
    StateSyncService sync,
    PddlBuilder builder,
    PlannerClient planner,
    ILogger<DispatchService> log)
{
    private static readonly HashSet<string> AgvActions = ["move", "move-low", "pick", "pick-from-slot", "drop", "charge"];

    // 建立任務並立即規劃，回傳任務編號
    public async Task<int> CreateAndPlanAsync(string instruction, string? manualGoal)
    {
        var task = new DispatchTask { Instruction = instruction.Trim(), Status = TaskStatuses.Planning };
        db.DispatchTasks.Add(task);
        await db.SaveChangesAsync();
        await PlanAsync(task, manualGoal, attempt: 1);
        return task.TaskId;
    }

    // 重新規劃（沿用已轉譯好的 goal，不再呼叫 LLM）
    public async Task ReplanAsync(DispatchTask task, int attempt)
    {
        task.Status = TaskStatuses.Planning;
        task.FinishedAt = null;
        await db.SaveChangesAsync();
        await PlanAsync(task, task.GoalPddl, attempt);
    }

    private async Task PlanAsync(DispatchTask task, string? fixedGoal, int attempt)
    {
        // ---------- 1. Sense：同步 oneM2M 狀態 ----------
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var syncResult = await sync.SyncAsync();
        int syncMs = (int)sw.ElapsedMilliseconds;
        if (!syncResult.Ok)
            AddEvent(task, EventTypes.Info, $"狀態同步不完整，使用資料庫現有狀態規劃：{syncResult.Message}");

        var state = await builder.LoadStateAsync();
        if (state.Agvs.Count == 0)
        {
            await FinishAsync(task, TaskStatuses.Failed, "沒有可用的 AGV（請確認設備資料的位置）");
            return;
        }

        // ---------- 2. 自然語言 → PDDL goal ----------
        int? llmMs = null;
        string goal;
        if (!string.IsNullOrWhiteSpace(fixedGoal))
        {
            goal = fixedGoal.Trim();
        }
        else
        {
            GoalResult g;
            try
            {
                g = await planner.TranslateGoalAsync(task.Instruction, state.Objects, state.Facts);
            }
            catch (LlmUnavailableException ex)
            {
                await FinishAsync(task, TaskStatuses.Failed, $"LLM 無法使用：{ex.Message}（可改用「手動輸入 Goal」）");
                return;
            }
            catch (Exception ex)
            {
                await FinishAsync(task, TaskStatuses.Failed, $"無法連線規劃服務：{ex.Message}");
                return;
            }
            llmMs = g.LlmMs;

            if (g.Rejected)
            {
                AddEvent(task, EventTypes.Reject, $"LLM 拒絕：{g.Desc}");
                await FinishAsync(task, TaskStatuses.Rejected, g.Desc ?? "不是有效的倉儲任務");
                return;
            }
            if (!g.Ok || string.IsNullOrEmpty(g.GoalPddl))
            {
                await FinishAsync(task, TaskStatuses.Failed, $"LLM 無法產生合法的 goal（嘗試 {g.Attempts} 次）");
                return;
            }
            goal = g.GoalPddl;
        }
        task.GoalPddl = goal;

        // ---------- 3. 組 problem 並求解 ----------
        var problem = builder.BuildProblem(state, goal, $"task{task.TaskId}-{attempt}");
        PlanResult r;
        try
        {
            r = await planner.PlanAsync(problem);
        }
        catch (Exception ex)
        {
            await FinishAsync(task, TaskStatuses.Failed, $"規劃服務錯誤：{ex.Message}");
            return;
        }

        var agvIds = state.Agvs.Select(a => a.DeviceId).ToHashSet();
        var plan = new Plan
        {
            TaskId = task.TaskId,
            Attempt = attempt,
            ProblemPddl = problem,
            IsSolvable = r.Solvable,
            PlannerStatus = r.Status,
            SyncMs = syncMs,
            LlmMs = llmMs,
            PlanMs = r.TimeMs
        };
        int seq = 1;
        foreach (var st in r.Steps)
        {
            var first = st.Args.FirstOrDefault();
            plan.Steps.Add(new PlanStep
            {
                Seq = seq++,
                ActionName = st.Action,
                Args = string.Join(" ", st.Args),
                DeviceId = AgvActions.Contains(st.Action) && first is not null && agvIds.Contains(first) ? first : null
            });
        }
        db.Plans.Add(plan);

        // ---------- 4. 依求解結果決定任務狀態 ----------
        if (r.Solvable && plan.Steps.Count == 0)
        {
            await FinishAsync(task, TaskStatuses.Completed, "目前狀態已滿足目標，不需要任何動作");
        }
        else if (r.Solvable)
        {
            task.Status = TaskStatuses.Planned;
            task.ResultMessage = $"規劃完成，共 {plan.Steps.Count} 步，等待執行";
            await db.SaveChangesAsync();
        }
        else if (r.Status == "UNSOLVABLE")
        {
            AddEvent(task, EventTypes.Intercept, $"規劃器證明目標 {goal} 在目前狀態下無解，已攔截，未下發任何指令");
            await FinishAsync(task, TaskStatuses.Intercepted,
                "目標在目前狀態下不可達（例如儲位已滿、走道阻塞或載重不符），已攔截");
        }
        else
        {
            await FinishAsync(task, TaskStatuses.Failed, $"規劃失敗：{r.Error}");
        }
        log.LogInformation("Task {Id} attempt {A}: {Status}", task.TaskId, attempt, task.Status);
    }

    private void AddEvent(DispatchTask task, string type, string message)
    {
        db.EventLogs.Add(new EventLog { TaskId = task.TaskId, EventType = type, Message = Trim(message, 500) });
    }

    private async Task FinishAsync(DispatchTask task, string status, string message)
    {
        task.Status = status;
        task.ResultMessage = Trim(message, 500);
        task.FinishedAt = DateTime.Now;
        await db.SaveChangesAsync();
    }

    private static string Trim(string s, int max) => s.Length > max ? s[..(max - 1)] + "…" : s;
}
