using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WarehouseMvc.Data;
using WarehouseMvc.Models;

namespace WarehouseMvc.Controllers;

// 節點管理：倉儲拓撲的節點與連線（CRUD）
public class NodesController(WarehouseDbContext db) : Controller
{
    // /Nodes/Index：節點列表 + 拓撲預覽 + 連線管理
    public async Task<IActionResult> Index()
    {
        var nodes = await db.Nodes.OrderBy(n => n.Y).ThenBy(n => n.X).ToListAsync();
        ViewBag.Edges = await db.NodeEdges.OrderBy(e => e.FromNodeId).ThenBy(e => e.ToNodeId).ToListAsync();
        // 每個節點目前停了哪台 AGV、放了哪件貨（拓撲圖用）
        ViewBag.AgvAt = await db.Devices.Where(d => d.Kind == "AGV" && d.CurrentNodeId != null)
                                        .ToDictionaryAsync(d => d.CurrentNodeId!, d => d.DeviceId);
        ViewBag.CargoAt = await db.Cargos.Where(c => c.CurrentNodeId != null)
                                         .GroupBy(c => c.CurrentNodeId!)
                                         .ToDictionaryAsync(g => g.Key, g => string.Join(",", g.Select(c => c.CargoId)));
        return View(nodes);
    }

    // /Nodes/Create：顯示新增表單
    public IActionResult Create() => View(new Node());

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(Node node)
    {
        node.NodeId = node.NodeId?.Trim().ToLower() ?? "";
        if (!Node.Types.Contains(node.NodeType))
            ModelState.AddModelError(nameof(Node.NodeType), "類型不正確");
        if (await db.Nodes.AnyAsync(n => n.NodeId == node.NodeId))
            ModelState.AddModelError(nameof(Node.NodeId), $"節點代號 {node.NodeId} 已存在");
        if (!ModelState.IsValid) return View(node);

        db.Nodes.Add(node);
        await db.SaveChangesAsync();
        TempData["Msg"] = $"已新增節點 {node.NodeId}";
        return RedirectToAction(nameof(Index));
    }

    // /Nodes/Edit/a1：帶入舊資料
    public async Task<IActionResult> Edit(string id)
    {
        var node = await db.Nodes.FindAsync(id);
        return node is null ? NotFound() : View(node);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(Node input)
    {
        if (!Node.Types.Contains(input.NodeType))
            ModelState.AddModelError(nameof(Node.NodeType), "類型不正確");
        if (!ModelState.IsValid) return View(input);

        var node = await db.Nodes.FindAsync(input.NodeId);
        if (node is null) return NotFound();

        // 儲位改成其他類型時，若上面還有貨物就不允許
        if (node.NodeType == "slot" && input.NodeType != "slot" &&
            await db.Cargos.AnyAsync(c => c.CurrentNodeId == node.NodeId))
        {
            ModelState.AddModelError(nameof(Node.NodeType), "此儲位上還有貨物，不能改成其他類型");
            return View(input);
        }

        node.Label = input.Label;
        node.NodeType = input.NodeType;
        node.X = input.X;
        node.Y = input.Y;
        node.IsBlocked = input.IsBlocked;
        await db.SaveChangesAsync();
        TempData["Msg"] = $"已更新節點 {node.NodeId}";
        return RedirectToAction(nameof(Index));
    }

    // /Nodes/Delete/a1：刪除前先檢查有沒有被設備、貨物、事件使用
    public async Task<IActionResult> Delete(string id)
    {
        var node = await db.Nodes.FindAsync(id);
        if (node is null) return NotFound();

        var usedBy = new List<string>();
        if (await db.Devices.AnyAsync(d => d.CurrentNodeId == id)) usedBy.Add("設備位置");
        if (await db.Cargos.AnyAsync(c => c.CurrentNodeId == id)) usedBy.Add("貨物位置");
        if (await db.EventLogs.AnyAsync(e => e.NodeId == id)) usedBy.Add("事件紀錄");
        if (usedBy.Count > 0)
        {
            TempData["Err"] = $"節點 {id} 仍被 {string.Join("、", usedBy)} 使用，無法刪除";
            return RedirectToAction(nameof(Index));
        }

        // 先刪掉與它相連的連線，再刪節點
        db.NodeEdges.RemoveRange(db.NodeEdges.Where(e => e.FromNodeId == id || e.ToNodeId == id));
        db.Nodes.Remove(node);
        await db.SaveChangesAsync();
        TempData["Msg"] = $"已刪除節點 {id}（含相連的連線）";
        return RedirectToAction(nameof(Index));
    }

    // ---------------- 連線（NodeEdges）----------------

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddEdge(string fromNodeId, string toNodeId)
    {
        if (string.IsNullOrEmpty(fromNodeId) || string.IsNullOrEmpty(toNodeId) || fromNodeId == toNodeId)
        {
            TempData["Err"] = "請選擇兩個不同的節點";
            return RedirectToAction(nameof(Index));
        }
        // 無向連線：A-B 與 B-A 視為同一條
        bool exists = await db.NodeEdges.AnyAsync(e =>
            (e.FromNodeId == fromNodeId && e.ToNodeId == toNodeId) ||
            (e.FromNodeId == toNodeId && e.ToNodeId == fromNodeId));
        if (exists)
        {
            TempData["Err"] = $"{fromNodeId} — {toNodeId} 的連線已存在";
            return RedirectToAction(nameof(Index));
        }
        db.NodeEdges.Add(new NodeEdge { FromNodeId = fromNodeId, ToNodeId = toNodeId });
        await db.SaveChangesAsync();
        TempData["Msg"] = $"已新增連線 {fromNodeId} — {toNodeId}";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> DeleteEdge(int id)
    {
        var edge = await db.NodeEdges.FindAsync(id);
        if (edge is null) return NotFound();
        db.NodeEdges.Remove(edge);
        await db.SaveChangesAsync();
        TempData["Msg"] = $"已刪除連線 {edge.FromNodeId} — {edge.ToNodeId}";
        return RedirectToAction(nameof(Index));
    }
}
