using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using WarehouseMvc.Data;
using WarehouseMvc.Models;

namespace WarehouseMvc.Controllers;

// 設備管理：AGV / 攝影機 / 進貨區（每一台對應 MN-CSE 上的 oneM2M AE）
public class DevicesController(WarehouseDbContext db) : Controller
{
    public async Task<IActionResult> Index()
    {
        var list = await db.Devices.Include(d => d.CurrentNode)
                                   .OrderBy(d => d.Kind).ThenBy(d => d.DeviceId)
                                   .ToListAsync();
        return View(list);
    }

    public async Task<IActionResult> Create()
    {
        await FillSelectListsAsync();
        return View(new Device { Kind = "AGV", Capability = "light", Battery = 100 });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(Device device)
    {
        device.DeviceId = device.DeviceId?.Trim().ToLower() ?? "";
        if (await db.Devices.AnyAsync(d => d.DeviceId == device.DeviceId))
            ModelState.AddModelError(nameof(Device.DeviceId), $"設備代號 {device.DeviceId} 已存在");
        await ValidateDeviceAsync(device);
        if (!ModelState.IsValid)
        {
            await FillSelectListsAsync();
            return View(device);
        }

        device.Status = "offline";
        device.ResourcePath ??= $"/id-mn/cse-mn/{device.AeName}";
        db.Devices.Add(device);
        await db.SaveChangesAsync();
        TempData["Msg"] = $"已新增設備 {device.DeviceId}";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Edit(string id)
    {
        var device = await db.Devices.FindAsync(id);
        if (device is null) return NotFound();
        await FillSelectListsAsync();
        return View(device);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(Device input)
    {
        await ValidateDeviceAsync(input);
        if (!ModelState.IsValid)
        {
            await FillSelectListsAsync();
            return View(input);
        }

        var device = await db.Devices.FindAsync(input.DeviceId);
        if (device is null) return NotFound();

        device.AeName = input.AeName;
        device.Kind = input.Kind;
        device.Capability = input.Capability;
        device.Battery = input.Battery;
        device.CurrentNodeId = input.CurrentNodeId;
        device.ResourcePath = input.ResourcePath;
        await db.SaveChangesAsync();
        TempData["Msg"] = $"已更新設備 {device.DeviceId}";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Delete(string id)
    {
        var device = await db.Devices.FindAsync(id);
        if (device is null) return NotFound();

        if (await db.Cargos.AnyAsync(c => c.HeldByDeviceId == id))
        {
            TempData["Err"] = $"{id} 正在搬運貨物，無法刪除";
            return RedirectToAction(nameof(Index));
        }
        if (await db.PlanSteps.AnyAsync(s => s.DeviceId == id))
        {
            TempData["Err"] = $"{id} 已有執行紀錄（計畫步驟），無法刪除；如需停用請改位置或狀態";
            return RedirectToAction(nameof(Index));
        }

        db.Devices.Remove(device);
        await db.SaveChangesAsync();
        TempData["Msg"] = $"已刪除設備 {id}";
        return RedirectToAction(nameof(Index));
    }

    // 【共用】檢查設備資料的合理性
    private async Task ValidateDeviceAsync(Device d)
    {
        if (!Device.Kinds.Contains(d.Kind))
            ModelState.AddModelError(nameof(Device.Kind), "種類不正確");

        if (d.Kind == "AGV")
        {
            if (d.Capability is null || !Device.Capabilities.Contains(d.Capability))
                ModelState.AddModelError(nameof(Device.Capability), "AGV 必須選擇載重等級");
            if (d.Battery is null)
                ModelState.AddModelError(nameof(Device.Battery), "AGV 必須填寫電量");
            if (string.IsNullOrEmpty(d.CurrentNodeId))
                ModelState.AddModelError(nameof(Device.CurrentNodeId), "AGV 必須指定目前位置");
            else
            {
                // 同一個節點只能停一台 AGV（對應 PDDL 的 free 謂詞）
                var other = await db.Devices.FirstOrDefaultAsync(x =>
                    x.Kind == "AGV" && x.CurrentNodeId == d.CurrentNodeId && x.DeviceId != d.DeviceId);
                if (other is not null)
                    ModelState.AddModelError(nameof(Device.CurrentNodeId), $"節點 {d.CurrentNodeId} 已有 {other.DeviceId}");
            }
        }
        else
        {
            // 非 AGV 不需要載重與電量
            d.Capability = null;
            d.Battery = null;
        }
    }

    private async Task FillSelectListsAsync()
    {
        var nodes = await db.Nodes.OrderBy(n => n.NodeId).ToListAsync();
        ViewBag.Nodes = new SelectList(nodes.Select(n => new { n.NodeId, Text = $"{n.NodeId}（{n.Label}）" }),
                                       "NodeId", "Text");
        ViewBag.Kinds = new SelectList(Device.Kinds);
        ViewBag.Capabilities = new SelectList(Device.Capabilities);
    }
}
