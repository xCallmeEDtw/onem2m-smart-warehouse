using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace WarehouseMvc.Models;

// 對應資料表 Devices：場域設備，每一台對應 MN-CSE 上的一個 oneM2M AE
public class Device
{
    [Key]
    [Required(ErrorMessage = "設備代號為必填")]
    [StringLength(20)]
    [RegularExpression("^[a-z][a-z0-9]*$", ErrorMessage = "只能用小寫英文與數字，且以英文開頭")]
    [Display(Name = "設備代號")]
    public string DeviceId { get; set; } = string.Empty;

    [Required(ErrorMessage = "AE 名稱為必填")]
    [StringLength(50)]
    [Display(Name = "AE 名稱")]
    public string AeName { get; set; } = string.Empty;

    [Required]
    [StringLength(10)]
    [Display(Name = "種類")]
    public string Kind { get; set; } = "AGV";          // AGV / Camera / Dock

    [StringLength(10)]
    [Display(Name = "載重等級")]
    public string? Capability { get; set; }            // heavy / light（僅 AGV）

    [Range(0, 100, ErrorMessage = "電量須介於 0 ~ 100")]
    [Display(Name = "電量 (%)")]
    public int? Battery { get; set; }

    [StringLength(10)]
    [Display(Name = "目前位置")]
    public string? CurrentNodeId { get; set; }

    [Required]
    [StringLength(20)]
    [Display(Name = "狀態")]
    public string Status { get; set; } = "offline";    // idle / busy / offline / error

    [StringLength(200)]
    [Display(Name = "oneM2M 資源路徑")]
    public string? ResourcePath { get; set; }

    [Display(Name = "最後回報")]
    public DateTime? LastSeen { get; set; }

    // ---- 導覽屬性 ----
    [ForeignKey(nameof(CurrentNodeId))]
    public Node? CurrentNode { get; set; }

    [InverseProperty(nameof(Cargo.HeldByDevice))]
    public ICollection<Cargo> HeldCargos { get; set; } = new List<Cargo>();

    public ICollection<PlanStep> PlanSteps { get; set; } = new List<PlanStep>();

    public static readonly string[] Kinds = ["AGV", "Camera", "Dock"];
    public static readonly string[] Capabilities = ["heavy", "light"];
}
