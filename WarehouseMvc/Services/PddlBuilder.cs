using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using WarehouseMvc.Data;
using WarehouseMvc.Models;

namespace WarehouseMvc.Services;

// 一次規劃所需的倉儲狀態快照
public class WarehouseState
{
    public List<Node> Nodes { get; set; } = new();
    public List<NodeEdge> Edges { get; set; } = new();
    public List<Device> Agvs { get; set; } = new();
    public List<Cargo> Cargos { get; set; } = new();

    // 給 LLM 的物件清單與目前事實（只做參考，不參與求解）
    public Dictionary<string, List<string>> Objects { get; set; } = new();
    public List<string> Facts { get; set; } = new();
}

// 確定性地把資料庫狀態轉成 PDDL problem（domain 固定，不交給 LLM）
public class PddlBuilder(WarehouseDbContext db, IOptions<WarehouseOptions> options)
{
    public async Task<WarehouseState> LoadStateAsync()
    {
        var s = new WarehouseState
        {
            Nodes = await db.Nodes.AsNoTracking().OrderBy(n => n.NodeId).ToListAsync(),
            Edges = await db.NodeEdges.AsNoTracking().ToListAsync(),
            Agvs = await db.Devices.AsNoTracking()
                       .Where(d => d.Kind == "AGV" && d.CurrentNodeId != null && d.Status != "offline")
                       .OrderBy(d => d.DeviceId).ToListAsync(),
            Cargos = await db.Cargos.AsNoTracking().OrderBy(c => c.CargoId).ToListAsync()
        };
        // 離線的 AGV 不參與規劃；若全部離線（例如 oneM2M 沒開），退回使用資料庫中所有 AGV
        if (s.Agvs.Count == 0)
            s.Agvs = await db.Devices.AsNoTracking()
                         .Where(d => d.Kind == "AGV" && d.CurrentNodeId != null)
                         .OrderBy(d => d.DeviceId).ToListAsync();

        s.Objects = new Dictionary<string, List<string>>
        {
            ["agv"] = s.Agvs.Select(a => a.DeviceId).ToList(),
            ["node"] = s.Nodes.Select(n => n.NodeId).ToList(),
            ["cargo"] = s.Cargos.Select(c => c.CargoId).ToList(),
            ["slot"] = s.Nodes.Where(n => n.NodeType == "slot").Select(n => n.NodeId).ToList()
        };

        foreach (var a in s.Agvs)
        {
            s.Facts.Add($"(at {a.DeviceId} {a.CurrentNodeId})");
            if (IsBatteryLow(a)) s.Facts.Add($"(battery-low {a.DeviceId})");
            s.Facts.Add($"; {a.DeviceId} is a {a.Capability} AGV");
        }
        foreach (var c in s.Cargos)
        {
            if (c.HeldByDeviceId is not null) s.Facts.Add($"(holding {c.HeldByDeviceId} {c.CargoId})");
            else if (c.CurrentNodeId is not null)
                s.Facts.Add(IsSlot(s, c.CurrentNodeId) ? $"(stored {c.CargoId} {c.CurrentNodeId})"
                                                       : $"(cargo-at {c.CargoId} {c.CurrentNodeId})");
            s.Facts.Add($"; {c.CargoId} weight is {c.WeightClass}" +
                        (string.IsNullOrEmpty(c.Description) ? "" : $" ({c.Description})"));
        }
        foreach (var n in s.Nodes.Where(n => n.IsBlocked))
            s.Facts.Add($"; node {n.NodeId} is blocked by an obstacle");
        foreach (var n in s.Nodes)
            s.Facts.Add($"; node {n.NodeId} = {n.Label} ({n.NodeType})");
        return s;
    }

    public string BuildProblem(WarehouseState s, string goal, string problemName)
    {
        var init = new List<string>();
        var occupied = s.Agvs.Select(a => a.CurrentNodeId!).ToHashSet();

        // 拓撲：無向連線，兩個方向都要寫
        foreach (var e in s.Edges)
        {
            init.Add($"(connected {e.FromNodeId} {e.ToNodeId})");
            init.Add($"(connected {e.ToNodeId} {e.FromNodeId})");
        }

        foreach (var n in s.Nodes)
        {
            if (n.NodeType == "slot")
            {
                init.Add($"(is-slot {n.NodeId})");
                if (!s.Cargos.Any(c => c.CurrentNodeId == n.NodeId)) init.Add($"(slot-empty {n.NodeId})");
            }
            if (n.NodeType == "dock") init.Add($"(is-dock {n.NodeId})");
            if (n.NodeType == "charger") init.Add($"(charger {n.NodeId})");
            // free：沒有 AGV 停著、也沒有障礙
            if (!occupied.Contains(n.NodeId) && !n.IsBlocked) init.Add($"(free {n.NodeId})");
        }

        foreach (var a in s.Agvs)
        {
            init.Add($"(at {a.DeviceId} {a.CurrentNodeId})");
            init.Add(IsBatteryLow(a) ? $"(battery-low {a.DeviceId})" : $"(battery-ok {a.DeviceId})");
            var holding = s.Cargos.FirstOrDefault(c => c.HeldByDeviceId == a.DeviceId);
            init.Add(holding is null ? $"(hand-empty {a.DeviceId})" : $"(holding {a.DeviceId} {holding.CargoId})");
            // 載重匹配：heavy 車可搬全部，light 車只能搬 light 貨
            foreach (var c in s.Cargos)
                if (c.WeightClass == "light" || a.Capability == "heavy")
                    init.Add($"(can-carry {a.DeviceId} {c.CargoId})");
        }

        foreach (var c in s.Cargos.Where(c => c.CurrentNodeId is not null))
        {
            init.Add($"(cargo-at {c.CargoId} {c.CurrentNodeId})");
            if (IsSlot(s, c.CurrentNodeId!)) init.Add($"(stored {c.CargoId} {c.CurrentNodeId})");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"(define (problem {problemName})");
        sb.AppendLine("  (:domain warehouse)");
        sb.Append("  (:objects");
        if (s.Agvs.Count > 0) sb.Append($"\n    {string.Join(" ", s.Agvs.Select(a => a.DeviceId))} - agv");
        sb.Append($"\n    {string.Join(" ", s.Nodes.Select(n => n.NodeId))} - node");
        if (s.Cargos.Count > 0) sb.Append($"\n    {string.Join(" ", s.Cargos.Select(c => c.CargoId))} - cargo");
        sb.AppendLine(")");
        sb.AppendLine("  (:init");
        foreach (var f in init) sb.AppendLine($"    {f}");
        sb.AppendLine("  )");
        // 安全約束：任務結束時每台 AGV 都必須空手（貨物不能留在車上，一定要放進儲位）
        var handEmpty = string.Join(" ", s.Agvs.Select(a => $"(hand-empty {a.DeviceId})"));
        sb.AppendLine($"  (:goal (and {goal} {handEmpty}))");
        sb.AppendLine(")");
        return sb.ToString();
    }

    private bool IsBatteryLow(Device a) => (a.Battery ?? 100) < options.Value.BatteryLowThreshold;
    private static bool IsSlot(WarehouseState s, string nodeId) =>
        s.Nodes.Any(n => n.NodeId == nodeId && n.NodeType == "slot");
}
