using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace WarehouseMvc.Models;

// 對應資料表 EventLogs：系統事件（障礙、攔截、重新規劃、拒絕…）
public class EventLog
{
    [Key]
    public int EventId { get; set; }

    [Required]
    [StringLength(20)]
    [Display(Name = "事件類型")]
    public string EventType { get; set; } = EventTypes.Info;

    [StringLength(10)]
    [Display(Name = "相關節點")]
    public string? NodeId { get; set; }

    [Display(Name = "相關任務")]
    public int? TaskId { get; set; }

    [Required]
    [StringLength(500)]
    [Display(Name = "內容")]
    public string Message { get; set; } = string.Empty;

    [Display(Name = "時間")]
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    // ---- 導覽屬性 ----
    [ForeignKey(nameof(NodeId))]
    public Node? Node { get; set; }

    [ForeignKey(nameof(TaskId))]
    public DispatchTask? Task { get; set; }
}

public static class EventTypes
{
    public const string Obstacle = "obstacle";
    public const string Intercept = "intercept";
    public const string Replan = "replan";
    public const string Reject = "reject";
    public const string Info = "info";
}
