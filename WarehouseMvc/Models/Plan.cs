using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace WarehouseMvc.Models;

// 對應資料表 Plans：一次規劃的結果（遇到障礙重新規劃時，同一任務會有多筆）
public class Plan
{
    [Key]
    public int PlanId { get; set; }

    [Display(Name = "任務編號")]
    public int TaskId { get; set; }

    [Display(Name = "第幾次規劃")]
    public int Attempt { get; set; } = 1;

    [Display(Name = "PDDL Problem")]
    public string? ProblemPddl { get; set; }

    [Display(Name = "有解")]
    public bool IsSolvable { get; set; }

    [StringLength(20)]
    [Display(Name = "求解結果")]
    public string? PlannerStatus { get; set; }         // SOLVED / UNSOLVABLE / ERROR

    [Display(Name = "狀態同步 (ms)")]
    public int? SyncMs { get; set; }

    [Display(Name = "LLM 轉譯 (ms)")]
    public int? LlmMs { get; set; }

    [Display(Name = "求解 (ms)")]
    public int? PlanMs { get; set; }

    [Display(Name = "建立時間")]
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    // ---- 導覽屬性 ----
    [ForeignKey(nameof(TaskId))]
    public DispatchTask? Task { get; set; }

    public ICollection<PlanStep> Steps { get; set; } = new List<PlanStep>();
}
