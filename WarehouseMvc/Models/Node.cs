using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace WarehouseMvc.Models;

// 對應資料表 Nodes：倉儲拓撲節點（進貨區、走道、儲位、充電站…）
public class Node
{
    [Key]
    [Required(ErrorMessage = "節點代號為必填")]
    [StringLength(10)]
    [RegularExpression("^[a-z][a-z0-9]*$", ErrorMessage = "只能用小寫英文與數字，且以英文開頭（需對應 PDDL 物件名）")]
    [Display(Name = "節點代號")]
    public string NodeId { get; set; } = string.Empty;

    [Required(ErrorMessage = "顯示名稱為必填")]
    [StringLength(20)]
    [Display(Name = "顯示名稱")]
    public string Label { get; set; } = string.Empty;

    [Required]
    [StringLength(10)]
    [Display(Name = "類型")]
    public string NodeType { get; set; } = "aisle";   // dock / hub / aisle / slot / charger

    [Range(0, 50, ErrorMessage = "X 座標須介於 0 ~ 50")]
    [Display(Name = "X 座標")]
    public int X { get; set; }

    [Range(0, 50, ErrorMessage = "Y 座標須介於 0 ~ 50")]
    [Display(Name = "Y 座標")]
    public int Y { get; set; }

    [Display(Name = "有障礙")]
    public bool IsBlocked { get; set; }

    // ---- 導覽屬性（關聯） ----
    [InverseProperty(nameof(NodeEdge.FromNode))]
    public ICollection<NodeEdge> OutEdges { get; set; } = new List<NodeEdge>();

    [InverseProperty(nameof(NodeEdge.ToNode))]
    public ICollection<NodeEdge> InEdges { get; set; } = new List<NodeEdge>();

    public ICollection<Device> Devices { get; set; } = new List<Device>();
    public ICollection<Cargo> Cargos { get; set; } = new List<Cargo>();
    public ICollection<EventLog> EventLogs { get; set; } = new List<EventLog>();

    // 可選的節點類型（給下拉選單用）
    public static readonly string[] Types = ["dock", "hub", "aisle", "slot", "charger"];
}
