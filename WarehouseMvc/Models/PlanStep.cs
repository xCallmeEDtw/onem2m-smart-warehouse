using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace WarehouseMvc.Models;

// 對應資料表 PlanSteps：計畫中的每一步，對應一筆寫入 cnt_command 的 oneM2M 指令
public class PlanStep
{
    [Key]
    public int StepId { get; set; }

    public int PlanId { get; set; }

    [Display(Name = "步驟")]
    public int Seq { get; set; }

    [Required]
    [StringLength(20)]
    [Display(Name = "動作")]
    public string ActionName { get; set; } = string.Empty;   // move / move-low / pick / drop / charge

    [StringLength(20)]
    [Display(Name = "執行設備")]
    public string? DeviceId { get; set; }

    [Required]
    [StringLength(200)]
    [Display(Name = "參數")]
    public string Args { get; set; } = string.Empty;         // 例：heavy01 a2 a3

    [Required]
    [StringLength(20)]
    [Display(Name = "狀態")]
    public string Status { get; set; } = StepStatuses.Pending;

    [Display(Name = "下發時間")]
    public DateTime? SentAt { get; set; }

    [Display(Name = "回報時間")]
    public DateTime? AckAt { get; set; }

    [StringLength(300)]
    [Display(Name = "錯誤訊息")]
    public string? ErrorMessage { get; set; }

    // ---- 導覽屬性 ----
    [ForeignKey(nameof(PlanId))]
    public Plan? Plan { get; set; }

    [ForeignKey(nameof(DeviceId))]
    public Device? Device { get; set; }
}

public static class StepStatuses
{
    public const string Pending = "Pending";
    public const string Sent = "Sent";
    public const string Done = "Done";
    public const string Failed = "Failed";
    public const string Aborted = "Aborted";
}
