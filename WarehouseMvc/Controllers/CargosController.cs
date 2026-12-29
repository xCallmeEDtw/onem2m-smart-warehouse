using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using WarehouseMvc.Data;
using WarehouseMvc.Models;

namespace WarehouseMvc.Controllers;

// 貨物管理
public class CargosController(WarehouseDbContext db) : Controller
{
    public async Task<IActionResult> Index()
    {
        var list = await db.Cargos.Include(c => c.CurrentNode)
                                  .Include(c => c.HeldByDevice)
                                  .OrderBy(c => c.CargoId)
                                  .ToListAsync();
        return View(list);
    }

    public async Task<IActionResult> Create()
    {
        await FillSelectListsAsync();
        return View(new Cargo { CurrentNodeId = "d" });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(Cargo cargo)
    {
        cargo.CargoId = cargo.CargoId?.Trim().ToLower() ?? "";
        if (await db.Cargos.AnyAsync(c => c.CargoId == cargo.CargoId))
            ModelState.AddModelError(nameof(Cargo.CargoId), $"貨物代號 {cargo.CargoId} 已存在");
        // 貨物代號不能和節點 / 設備撞名（PDDL 物件名稱不能重複）
        if (await db.Nodes.AnyAsync(n => n.NodeId == cargo.CargoId) ||
            await db.Devices.AnyAsync(d => d.DeviceId == cargo.CargoId))
            ModelState.AddModelError(nameof(Cargo.CargoId), "代號與節點或設備重複");
        await ValidateCargoAsync(cargo);
        if (!ModelState.IsValid)
        {
            await FillSelectListsAsync();
            return View(cargo);
        }

        cargo.HeldByDeviceId = null;
        db.Cargos.Add(cargo);
        await db.SaveChangesAsync();
        TempData["Msg"] = $"已新增貨物 {cargo.CargoId}";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Edit(string id)
    {
        var cargo = await db.Cargos.FindAsync(id);
        if (cargo is null) return NotFound();
        await FillSelectListsAsync();
        return View(cargo);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(Cargo input)
    {
        var cargo = await db.Cargos.FindAsync(input.CargoId);
        if (cargo is null) return NotFound();

        // 搬運中的貨物位置由系統控制，不允許手動修改
        if (cargo.HeldByDeviceId is not null && input.CurrentNodeId != cargo.CurrentNodeId)
            ModelState.AddModelError(nameof(Cargo.CurrentNodeId), $"此貨物正由 {cargo.HeldByDeviceId} 搬運中，不能修改位置");
        await ValidateCargoAsync(input);
        if (!ModelState.IsValid)
        {
            input.HeldByDeviceId = cargo.HeldByDeviceId;
            await FillSelectListsAsync();
            return View(input);
        }

        cargo.WeightClass = input.WeightClass;
        cargo.Description = input.Description;
        if (cargo.HeldByDeviceId is null) cargo.CurrentNodeId = input.CurrentNodeId;
        await db.SaveChangesAsync();
        TempData["Msg"] = $"已更新貨物 {cargo.CargoId}";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Delete(string id)
    {
        var cargo = await db.Cargos.FindAsync(id);
        if (cargo is null) return NotFound();
        if (cargo.HeldByDeviceId is not null)
        {
            TempData["Err"] = $"{id} 正由 {cargo.HeldByDeviceId} 搬運中，無法刪除";
            return RedirectToAction(nameof(Index));
        }
        db.Cargos.Remove(cargo);
        await db.SaveChangesAsync();
        TempData["Msg"] = $"已刪除貨物 {id}";
        return RedirectToAction(nameof(Index));
    }

    // 【共用】重量等級正確；儲位一格只能放一件貨
    private async Task ValidateCargoAsync(Cargo c)
    {
        if (!Cargo.WeightClasses.Contains(c.WeightClass))
            ModelState.AddModelError(nameof(Cargo.WeightClass), "重量等級不正確");
        if (string.IsNullOrEmpty(c.CurrentNodeId)) return;

        var node = await db.Nodes.FindAsync(c.CurrentNodeId);
        if (node is null)
        {
            ModelState.AddModelError(nameof(Cargo.CurrentNodeId), "節點不存在");
            return;
        }
        if (node.NodeType == "slot" &&
            await db.Cargos.AnyAsync(x => x.CurrentNodeId == c.CurrentNodeId && x.CargoId != c.CargoId))
            ModelState.AddModelError(nameof(Cargo.CurrentNodeId), $"儲位 {c.CurrentNodeId} 已經有貨物了");
    }

    private async Task FillSelectListsAsync()
    {
        // 貨物只能放在進貨區或儲位
        var nodes = await db.Nodes.Where(n => n.NodeType == "dock" || n.NodeType == "slot")
                                  .OrderBy(n => n.NodeId).ToListAsync();
        ViewBag.Nodes = new SelectList(nodes.Select(n => new { n.NodeId, Text = $"{n.NodeId}（{n.Label}）" }),
                                       "NodeId", "Text");
        ViewBag.Weights = new SelectList(Cargo.WeightClasses);
    }
}
