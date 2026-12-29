using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace WarehouseMvc.Models;

// 對應資料表 NodeEdges：兩個節點之間的連線（無向，只存一次）
public class NodeEdge
{
    [Key]
    public int EdgeId { get; set; }

    [Required]
    [StringLength(10)]
    [Display(Name = "起點")]
    public string FromNodeId { get; set; } = string.Empty;

    [Required]
    [StringLength(10)]
    [Display(Name = "終點")]
    public string ToNodeId { get; set; } = string.Empty;

    [ForeignKey(nameof(FromNodeId))]
    public Node? FromNode { get; set; }

    [ForeignKey(nameof(ToNodeId))]
    public Node? ToNode { get; set; }
}
