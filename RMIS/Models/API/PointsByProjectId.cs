using RMIS.Models.sql;

namespace RMIS.Models.API
{
    public class PointsByProjectId
    {
        public List<rangeCoordinate> rangePoints { get; set; }
        public List<photoCoordinate> photoPoints { get; set; }
        // 起點 / 終點在 rangePoints 中的索引；皆為 null 時（舊資料）前端沿用第一點 / 最後一點
        public int? startIndex { get; set; }
        public int? endIndex { get; set; }
    }

    public class rangeCoordinate
    {
        public double Latitude { get; set; }
        public double Longitude { get; set; }
        public string Prop { get; set; }
        public int Index { get; set; }
    }

    public class photoCoordinate
    {
        public double Latitude { get; set; }
        public double Longitude { get; set; }
        public string url { get; set; }
    }
}
