using System.ComponentModel.DataAnnotations;

namespace WarehouseMvc.Models;

// 對應資料表 DispatchTasks：使用者以自然語言下達的調度任務
public class DispatchTask
{
    [Key]
    [Display(Name = "任務編號")]
    public int TaskId { get; set; }

    [Required(ErrorMessage = "請輸入調度指令")]
    [StringLength(500)]
    [Display(Name = "自然語言指令")]
    public string Instruction { get; set; } = string.Empty;

    [Display(Name = "PDDL Goal")]
    public string? GoalPddl { get; set; }

    [Required]
    [StringLength(20)]
    [Display(Name = "狀態")]
    public string Status { get; set; } = TaskStatuses.Pending;

    [StringLength(500)]
    [Display(Name = "結果說明")]
    public string? ResultMessage { get; set; }

    [Display(Name = "建立時間")]
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    [Display(Name = "完成時間")]
    public DateTime? FinishedAt { get; set; }

    // ---- 導覽屬性 ----
    public ICollection<Plan> Plans { get; set; } = new List<Plan>();
    public ICollection<EventLog> EventLogs { get; set; } = new List<EventLog>();
}

// 任務狀態常數，避免各處手打字串打錯
public static class TaskStatuses
{
    public const string Pending = "Pending";          // 剛建立
    public const string Planning = "Planning";        // LLM 轉譯 / 求解中
    public const string Planned = "Planned";          // 已有可行計畫，等待執行
    public const string Executing = "Executing";      // 逐步下發指令中
    public const string Completed = "Completed";      // 全部步驟完成
    public const string Intercepted = "Intercepted";  // 規劃器判定無解，被攔截
    public const string Rejected = "Rejected";        // LLM 判定不是倉儲任務 / 物件不存在
    public const string Failed = "Failed";            // 執行或系統錯誤

    // 畫面用：中文名稱
    public static string Label(string s) => s switch
    {
        Pending => "待處理", Planning => "規劃中", Planned => "待執行", Executing => "執行中",
        Completed => "已完成", Intercepted => "已攔截", Rejected => "已拒絕", Failed => "失敗", _ => s
    };

    // 畫面用：Bootstrap 標籤顏色
    public static string Badge(string s) => s switch
    {
        Planned => "bg-primary", Executing => "bg-warning text-dark", Completed => "bg-success",
        Intercepted => "bg-danger", Rejected => "bg-secondary", Failed => "bg-dark",
        _ => "bg-info text-dark"
    };
}
