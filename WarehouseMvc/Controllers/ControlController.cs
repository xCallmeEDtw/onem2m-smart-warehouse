using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WarehouseMvc.Data;
using WarehouseMvc.Models;
using WarehouseMvc.Services;

namespace WarehouseMvc.Controllers;

// 控制台：即時地圖、手動控制 AGV（經 oneM2M）、場景設定（重置 / 套用）
public class ControlController(WarehouseDbContext db, OneM2MClient m2m, SimulatorClient sim,
                               StateSyncService sync, PlanExecutor executor) : Controller
{
    public async Task<IActionResult> Index()
    {
        ViewBag.Nodes = await db.Nodes.OrderBy(n => n.NodeId).ToListAsync();
        ViewBag.Agvs = await db.Devices.Where(d => d.Kind == "AGV").OrderBy(d => d.DeviceId).ToListAsync();
        ViewBag.Cargos = await db.Cargos.OrderBy(c => c.CargoId).ToListAsync();
        return View();
    }

    // 即時地圖用的 JSON（前端每秒呼叫一次）
    [HttpGet]
    public async Task<IActionResult> State()
    {
        var nodes = await db.Nodes.AsNoTracking().ToListAsync();
        var edges = await db.NodeEdges.AsNoTracking().ToListAsync();
        var agvs = await db.Devices.AsNoTracking().Where(d => d.Kind == "AGV").OrderBy(d => d.DeviceId).ToListAsync();
        var cargos = await db.Cargos.AsNoTracking().OrderBy(c => c.CargoId).ToListAsync();
        var running = await db.DispatchTasks.AsNoTracking()
                              .Where(t => t.Status == TaskStatuses.Executing)
                              .Select(t => new { t.TaskId, t.Instruction }).FirstOrDefaultAsync();
        return Json(new
        {
            nodes = nodes.Select(n => new { id = n.NodeId, n.Label, type = n.NodeType, n.X, n.Y, blocked = n.IsBlocked }),
            edges = edges.Select(e => new { from = e.FromNodeId, to = e.ToNodeId }),
            agvs = agvs.Select(a => new
            {
                id = a.DeviceId, node = a.CurrentNodeId, a.Battery, a.Status, a.Capability,
                holding = cargos.FirstOrDefault(c => c.HeldByDeviceId == a.DeviceId)?.CargoId
            }),
            cargos = cargos.Select(c => new { id = c.CargoId, weight = c.WeightClass, node = c.CurrentNodeId, heldBy = c.HeldByDeviceId }),
            running,
            sync = new
            {
                at = AutoSyncService.LastSyncAt?.ToString("HH:mm:ss"),
                ok = AutoSyncService.LastOk,
                message = AutoSyncService.LastMessage
            }
        });
    }

    // 手動控制：把一筆指令寫入 AGV 的 cnt_command（不經 PDDL 規劃），並等待設備回報
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Command(string agv, string action, string? target)
    {
        if (await db.DispatchTasks.AnyAsync(t => t.Status == TaskStatuses.Executing))
            return Json(new { ok = false, message = "有任務正在執行，請先等它完成或停止" });

        var dev = await db.Devices.FirstOrDefaultAsync(d => d.DeviceId == agv && d.Kind == "AGV");
        if (dev?.ResourcePath is null) return Json(new { ok = false, message = $"找不到 AGV {agv}" });

        var cmdId = $"manual-{DateTime.Now:HHmmssfff}";
        Dictionary<string, object> cmd = action switch
        {
            "move" => new() { ["cmdId"] = cmdId, ["action"] = "move", ["to"] = target ?? "" },
            "pick" or "drop" => new() { ["cmdId"] = cmdId, ["action"] = action, ["cargo"] = target ?? "" },
            "charge" => new() { ["cmdId"] = cmdId, ["action"] = "charge" },
            _ => new() { ["cmdId"] = cmdId, ["action"] = action }
        };

        try
        {
            await m2m.EnsureRegisteredAsync();
            await m2m.CreateContentInstanceAsync($"{dev.ResourcePath}/cnt_command", cmd);
        }
        catch (Exception ex)
        {
            return Json(new { ok = false, message = $"oneM2M 下發失敗：{ex.Message}" });
        }

        var ack = await PlanExecutor.WaitAckAsync(m2m, dev.ResourcePath, cmdId,
                                                  HttpContext.RequestAborted, TimeSpan.FromSeconds(10));
        await sync.SyncAsync();
        if (ack is null) return Json(new { ok = false, message = "已下發，但等待設備回報逾時" });
        var (result, error) = ack.Value;
        return result == "ok"
            ? Json(new { ok = true, message = $"{agv} {action} {target} 完成" })
            : Json(new { ok = false, message = $"設備拒絕：{error}" });
    }

    // 套用場景：把表單上的 AGV 位置 / 電量、貨物位置、障礙推送到模擬器
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ApplyScenario(IFormCollection form)
    {
        if (await db.DispatchTasks.AnyAsync(t => t.Status == TaskStatuses.Executing))
        {
            TempData["Err"] = "有任務正在執行，不能變更場景";
            return RedirectToAction(nameof(Index));
        }

        var agvs = await db.Devices.Where(d => d.Kind == "AGV").ToListAsync();
        var cargos = await db.Cargos.ToListAsync();

        var scenario = new
        {
            agvs = agvs.ToDictionary(a => a.DeviceId, a => new
            {
                node = form[$"agvNode_{a.DeviceId}"].ToString() is { Length: > 0 } n ? n : a.CurrentNodeId,
                battery = int.TryParse(form[$"agvBattery_{a.DeviceId}"], out var b) ? b : a.Battery ?? 100
            }),
            cargo = cargos
                .Select(c => new
                {
                    id = c.CargoId,
                    weight = c.WeightClass,
                    at = form[$"cargoNode_{c.CargoId}"].ToString()
                })
                .Where(c => c.at != "")            // 選「(不放入場景)」的貨物不出現在模擬器
                .ToList(),
            blocked = form["blocked"].Where(x => !string.IsNullOrEmpty(x)).ToList()
        };

        var (ok, msg) = await sim.ApplyScenarioAsync(scenario);
        if (ok)
        {
            await Task.Delay(800);                 // 等設備把新狀態寫進 oneM2M
            var r = await sync.SyncAsync();
            msg += r.Ok ? "，資料庫已同步" : $"（同步：{r.Message}）";
        }
        TempData[ok ? "Msg" : "Err"] = msg;
        return RedirectToAction(nameof(Index));
    }

    // 重置為預設場景（可選擇同時清除任務與事件紀錄）
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Reset(bool clearTasks)
    {
        if (executor.CurrentTaskId is not null)
        {
            TempData["Err"] = "有任務正在執行，請先停止";
            return RedirectToAction(nameof(Index));
        }
        var (ok, msg) = await sim.ResetAsync();
        if (!ok)
        {
            TempData["Err"] = msg;
            return RedirectToAction(nameof(Index));
        }
        if (clearTasks)
        {
            db.EventLogs.RemoveRange(db.EventLogs);
            db.DispatchTasks.RemoveRange(db.DispatchTasks);   // 計畫與步驟會一併刪除（CASCADE）
            await db.SaveChangesAsync();
            msg += "，任務與事件紀錄已清除";
        }
        await Task.Delay(800);
        var r = await sync.SyncAsync();
        TempData["Msg"] = msg + (r.Ok ? "，資料庫已同步" : $"（同步：{r.Message}）");
        return RedirectToAction(nameof(Index));
    }
}
