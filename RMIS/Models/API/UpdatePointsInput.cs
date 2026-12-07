using RMIS.Models.Admin;

namespace RMIS.Models.API
{
    public class UpdatePointsInput
    {
        public int ProjectId { get; set; }
        public List<range> RangePoints { get; set; } = new();
        public List<photo> PhotoPoints { get; set; } = new();
        // 起點 / 終點在 RangePoints 中的索引（從 0 開始）
        public int? StartPointIndex { get; set; }
        public int? EndPointIndex { get; set; }
    }
}

