using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace WarehouseMvc.Models;

// 對應資料表 Cargos：貨物
public class Cargo
{
    [Key]
    [Required(ErrorMessage = "貨物代號為必填")]
    [StringLength(20)]
    [RegularExpression("^[a-z][a-z0-9]*$", ErrorMessage = "只能用小寫英文與數字，且以英文開頭（需對應 PDDL 物件名）")]
    [Display(Name = "貨物代號")]
    public string CargoId { get; set; } = string.Empty;

    [Required]
    [StringLength(10)]
    [Display(Name = "重量等級")]
    public string WeightClass { get; set; } = "light";  // light / heavy

    [StringLength(100)]
    [Display(Name = "說明")]
    public string? Description { get; set; }

    [StringLength(10)]
    [Display(Name = "所在節點")]
    public string? CurrentNodeId { get; set; }          // 搬運中為 null

    [StringLength(20)]
    [Display(Name = "搬運中 AGV")]
    public string? HeldByDeviceId { get; set; }

    // ---- 導覽屬性 ----
    [ForeignKey(nameof(CurrentNodeId))]
    public Node? CurrentNode { get; set; }

    [ForeignKey(nameof(HeldByDeviceId))]
    public Device? HeldByDevice { get; set; }

    public static readonly string[] WeightClasses = ["light", "heavy"];
}
