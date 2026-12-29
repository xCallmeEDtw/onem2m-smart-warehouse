using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using WarehouseMvc.Data;
using WarehouseMvc.Models;

namespace WarehouseMvc.Services;

public record SyncResult(bool Ok, string Message, int DevicesOnline);

// Sense：從 oneM2M 讀取各設備最新狀態（<cin>），同步回資料庫
public class StateSyncService(WarehouseDbContext db, OneM2MClient m2m, ILogger<StateSyncService> log)
{
    public async Task<SyncResult> SyncAsync()
    {
        try
        {
            await m2m.EnsureRegisteredAsync();
        }
        catch (Exception ex)
        {
            return new SyncResult(false, $"無法連線 IN-CSE（{ex.Message}）", 0);
        }

        var errors = new List<string>();
        int online = 0;
        var now = DateTime.Now;
        var nodes = await db.Nodes.ToListAsync();
        var nodeIds = nodes.Select(n => n.NodeId).ToHashSet();
        var devices = await db.Devices.ToListAsync();
        var cargos = await db.Cargos.ToListAsync();

        var heldBy = new Dictionary<string, string>();       // cargo -> agv
        var slotCargo = new Dictionary<string, string>();    // cargo -> slot
        var dockCargo = new Dictionary<string, string>();    // cargo -> dock node
        bool cameraOk = false, dockOk = false;

        foreach (var d in devices.Where(d => !string.IsNullOrEmpty(d.ResourcePath)))
        {
            try
            {
                switch (d.Kind)
                {
                    case "AGV":
                    {
                        var s = await m2m.GetLatestContentAsync($"{d.ResourcePath}/cnt_status");
                        var node = Str(s, "node");
                        if (node is not null && nodeIds.Contains(node)) d.CurrentNodeId = node;
                        if (s.TryGetProperty("battery", out var b) && b.ValueKind == JsonValueKind.Number)
                            d.Battery = Math.Clamp(b.GetInt32(), 0, 100);
                        d.Status = Str(s, "state") ?? "idle";
                        var holding = Str(s, "holding");
                        if (holding is not null) heldBy[holding] = d.DeviceId;
                        break;
                    }
                    case "Camera":
                    {
                        var aisle = await m2m.GetLatestContentAsync($"{d.ResourcePath}/cnt_aisle_status");
                        var blocked = aisle.TryGetProperty("blocked", out var bl) && bl.ValueKind == JsonValueKind.Array
                            ? bl.EnumerateArray().Select(x => x.GetString()).ToHashSet()
                            : new HashSet<string?>();
                        foreach (var n in nodes) n.IsBlocked = blocked.Contains(n.NodeId);

                        var shelf = await m2m.GetLatestContentAsync($"{d.ResourcePath}/cnt_shelf_status");
                        if (shelf.TryGetProperty("slots", out var slots) && slots.ValueKind == JsonValueKind.Object)
                            foreach (var p in slots.EnumerateObject())
                                if (Str(p.Value, "cargo") is string c) slotCargo[c] = p.Name;
                        cameraOk = true;
                        d.Status = "idle";
                        break;
                    }
                    case "Dock":
                    {
                        var q = await m2m.GetLatestContentAsync($"{d.ResourcePath}/cnt_cargo_queue");
                        var dockNode = Str(q, "node") ?? d.CurrentNodeId ?? "d";
                        if (q.TryGetProperty("queue", out var items) && items.ValueKind == JsonValueKind.Array)
                            foreach (var it in items.EnumerateArray())
                                if (Str(it, "id") is string c) dockCargo[c] = dockNode;
                        dockOk = true;
                        d.Status = "idle";
                        break;
                    }
                }
                d.LastSeen = now;
                online++;
            }
            catch (Exception ex)
            {
                d.Status = "offline";
                errors.Add($"{d.DeviceId}: {Short(ex.Message)}");
                log.LogWarning("sync {Device} failed: {Msg}", d.DeviceId, ex.Message);
            }
        }

        // 貨物位置：只有攝影機與進貨區都讀到時才更新，避免用不完整的資訊覆蓋
        if (cameraOk && dockOk)
        {
            foreach (var c in cargos)
            {
                if (heldBy.TryGetValue(c.CargoId, out var agv)) { c.HeldByDeviceId = agv; c.CurrentNodeId = null; }
                else if (slotCargo.TryGetValue(c.CargoId, out var slot)) { c.HeldByDeviceId = null; c.CurrentNodeId = slot; }
                else if (dockCargo.TryGetValue(c.CargoId, out var dn)) { c.HeldByDeviceId = null; c.CurrentNodeId = dn; }
            }
        }

        await db.SaveChangesAsync();
        return errors.Count == 0
            ? new SyncResult(true, $"已同步 {online} 台設備", online)
            : new SyncResult(false, $"部分設備無法同步：{string.Join("；", errors)}", online);
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static string Short(string s) => s.Length > 120 ? s[..120] + "…" : s;
}
