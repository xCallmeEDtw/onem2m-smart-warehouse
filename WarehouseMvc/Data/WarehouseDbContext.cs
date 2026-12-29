using Microsoft.EntityFrameworkCore;
using WarehouseMvc.Models;

namespace WarehouseMvc.Data;

// 主要建構函式語法，注入 DbContextOptions（與課堂 BookDbContext 相同寫法）
public class WarehouseDbContext(DbContextOptions<WarehouseDbContext> options)
    : DbContext(options)
{
    // 每個 DbSet 對應資料庫中同名的資料表
    public DbSet<Node> Nodes => Set<Node>();
    public DbSet<NodeEdge> NodeEdges => Set<NodeEdge>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<Cargo> Cargos => Set<Cargo>();
    public DbSet<DispatchTask> DispatchTasks => Set<DispatchTask>();
    public DbSet<Plan> Plans => Set<Plan>();
    public DbSet<PlanStep> PlanSteps => Set<PlanStep>();
    public DbSet<EventLog> EventLogs => Set<EventLog>();

    // 補充標註無法表達的設定：刪除行為需與 WarehouseDB.sql 的外鍵一致
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<NodeEdge>()
            .HasIndex(e => new { e.FromNodeId, e.ToNodeId }).IsUnique();

        // 刪除節點/設備時不自動連帶刪除（資料庫端為 NO ACTION，由程式先檢查）
        modelBuilder.Entity<NodeEdge>().HasOne(e => e.FromNode).WithMany(n => n.OutEdges)
            .OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<NodeEdge>().HasOne(e => e.ToNode).WithMany(n => n.InEdges)
            .OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<Device>().HasOne(d => d.CurrentNode).WithMany(n => n.Devices)
            .OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<Cargo>().HasOne(c => c.CurrentNode).WithMany(n => n.Cargos)
            .OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<Cargo>().HasOne(c => c.HeldByDevice).WithMany(d => d.HeldCargos)
            .OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<PlanStep>().HasOne(s => s.Device).WithMany(d => d.PlanSteps)
            .OnDelete(DeleteBehavior.NoAction);
        modelBuilder.Entity<EventLog>().HasOne(e => e.Node).WithMany(n => n.EventLogs)
            .OnDelete(DeleteBehavior.NoAction);

        // 刪除任務時：計畫與步驟一併刪除，事件紀錄保留（TaskId 設為 NULL）
        modelBuilder.Entity<Plan>().HasOne(p => p.Task).WithMany(t => t.Plans)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<PlanStep>().HasOne(s => s.Plan).WithMany(p => p.Steps)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<EventLog>().HasOne(e => e.Task).WithMany(t => t.EventLogs)
            .OnDelete(DeleteBehavior.SetNull);
    }
}
