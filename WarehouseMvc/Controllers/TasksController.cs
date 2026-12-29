using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WarehouseMvc.Data;
using WarehouseMvc.Models;
using WarehouseMvc.Services;

namespace WarehouseMvc.Controllers;

// 調度任務：輸入自然語言 → LLM 轉譯 goal → PDDL 求解 → 計畫
public class TasksController(WarehouseDbContext db, DispatchService dispatch, PlanExecutor executor) : Controller
{
    // /Tasks/Index：任務列表（新的在上）
    public async Task<IActionResult> Index()
    {
        var list = await db.DispatchTasks.Include(t => t.Plans).ThenInclude(p => p.Steps)
                                         .OrderByDescending(t => t.TaskId)
                                         .ToListAsync();
        return View(list);
    }

    // /Tasks/Create：輸入指令
    public IActionResult Create() => View(new DispatchTask());

    // 按下【送出規劃】：建立任務並規劃（LLM 轉譯約需 10~40 秒）
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create([Bind("Instruction,GoalPddl")] DispatchTask input)
    {
        if (!ModelState.IsValid) return View(input);
        var id = await dispatch.CreateAndPlanAsync(input.Instruction, input.GoalPddl);
        return RedirectToAction(nameof(Details), new { id });
    }

    // /Tasks/Details/5：goal、PDDL、計畫步驟、事件
    public async Task<IActionResult> Details(int id)
    {
        var task = await db.DispatchTasks
            .Include(t => t.Plans).ThenInclude(p => p.Steps)
            .Include(t => t.EventLogs)
            .FirstOrDefaultAsync(t => t.TaskId == id);
        return task is null ? NotFound() : View(task);
    }

    // 以目前最新狀態重新規劃（沿用同一個 goal）
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Replan(int id)
    {
        var task = await db.DispatchTasks.Include(t => t.Plans).FirstOrDefaultAsync(t => t.TaskId == id);
        if (task is null) return NotFound();
        if (string.IsNullOrEmpty(task.GoalPddl))
        {
            TempData["Err"] = "此任務沒有 goal，無法重新規劃";
            return RedirectToAction(nameof(Details), new { id });
        }
        if (task.Status == TaskStatuses.Executing)
        {
            TempData["Err"] = "任務執行中，不能重新規劃";
            return RedirectToAction(nameof(Details), new { id });
        }
        int attempt = task.Plans.Count == 0 ? 1 : task.Plans.Max(p => p.Attempt) + 1;
        await dispatch.ReplanAsync(task, attempt);
        TempData["Msg"] = $"已重新規劃（第 {attempt} 次）";
        return RedirectToAction(nameof(Details), new { id });
    }

    // 按下【開始執行】：交給背景執行器逐步下發到 oneM2M
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Execute(int id)
    {
        var task = await db.DispatchTasks.FindAsync(id);
        if (task is null) return NotFound();
        if (task.Status != TaskStatuses.Planned)
        {
            TempData["Err"] = "只有「待執行」的任務可以開始執行";
            return RedirectToAction(nameof(Details), new { id });
        }
        if (await db.DispatchTasks.AnyAsync(t => t.Status == TaskStatuses.Executing))
        {
            TempData["Err"] = "已有其他任務正在執行，請等它完成";
            return RedirectToAction(nameof(Details), new { id });
        }
        task.Status = TaskStatuses.Executing;
        task.ResultMessage = "已排入執行佇列…";
        await db.SaveChangesAsync();
        executor.Enqueue(id);
        return RedirectToAction(nameof(Details), new { id });
    }

    // 按下【停止執行】：目前這一步完成後停止
    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Stop(int id)
    {
        executor.RequestStop(id);
        TempData["Msg"] = "已要求停止，目前這一步完成後就會停下";
        return RedirectToAction(nameof(Details), new { id });
    }

    // /Tasks/Delete/5：連同計畫、步驟一起刪除（事件紀錄保留）
    public async Task<IActionResult> Delete(int id)
    {
        var task = await db.DispatchTasks.FindAsync(id);
        if (task is null) return NotFound();
        if (task.Status == TaskStatuses.Executing)
        {
            TempData["Err"] = "任務執行中，不能刪除";
            return RedirectToAction(nameof(Index));
        }
        db.DispatchTasks.Remove(task);
        await db.SaveChangesAsync();
        TempData["Msg"] = $"已刪除任務 #{id}";
        return RedirectToAction(nameof(Index));
    }
}
