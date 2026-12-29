using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WarehouseMvc.Data;
using WarehouseMvc.Models;
using WarehouseMvc.Services;

namespace WarehouseMvc.Controllers;

// 首頁：系統狀態總覽
public class HomeController(WarehouseDbContext db, OneM2MClient m2m, PlannerClient planner,
                            StateSyncService sync) : Controller
{
    public async Task<IActionResult> Index()
    {
        // 同時檢查 IN-CSE 與規劃服務，節省等待時間
        var cseTask = m2m.CheckAsync();
        var plannerTask = planner.HealthAsync();
        await Task.WhenAll(cseTask, plannerTask);

        var (online, remotes, msg) = cseTask.Result;
        ViewBag.CseOnline = online;
        ViewBag.CseMessage = msg;
        ViewBag.RemoteCses = remotes;
        ViewBag.Planner = plannerTask.Result;

        ViewBag.NodeCount = await db.Nodes.CountAsync();
        ViewBag.AgvCount = await db.Devices.CountAsync(d => d.Kind == "AGV");
        ViewBag.CargoCount = await db.Cargos.CountAsync();
        ViewBag.TaskCount = await db.DispatchTasks.CountAsync();
        ViewBag.Devices = await db.Devices.OrderBy(d => d.Kind).ThenBy(d => d.DeviceId).ToListAsync();
        ViewBag.RecentTasks = await db.DispatchTasks.OrderByDescending(t => t.TaskId).Take(5).ToListAsync();
        ViewBag.RecentEvents = await db.EventLogs.OrderByDescending(e => e.EventId).Take(5).ToListAsync();
        return View();
    }

    // 按下【從 oneM2M 同步狀態】
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Sync()
    {
        OneM2MClient.ResetRegistration();
        var r = await sync.SyncAsync();
        TempData[r.Ok ? "Msg" : "Err"] = r.Message;
        return RedirectToAction(nameof(Index));
    }

    public IActionResult Privacy() => View();

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
    {
        return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
    }
}
