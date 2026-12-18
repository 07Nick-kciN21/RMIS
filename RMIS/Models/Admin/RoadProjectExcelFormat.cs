using RMIS.Models.Account.Mapdatas;

namespace RMIS.Models.Admin
{
    public class RoadProjectExcelFormat
    {
        public Guid Id { get; set; }
        public string ProjectId { get; set; }
        public int Index { get; set; }
        /// 提案人
        public string Proposer { get; set; }
        /// 行政區
        public string AdministrativeDistrict { get; set; }
        /// 起點
        public string StartPoint { get; set; }
        /// 終點
        public string EndPoint { get; set; }
        /// 起訖位置
        public string StartEndLocation { get; set; }
        /// 道路長度
        public float RoadLength { get; set; }
        /// 現況路寬
        public string CurrentRoadWidth { get; set; }
        /// 計畫路寬
        public string PlannedRoadWidth { get; set; }
        /// 公有土地數量
        public int PublicLand { get; set; }
        /// 私有土地數量
        public int PrivateLand { get; set; }
        /// 公私土地數量
        public int PublicPrivateLand { get; set; }
        /// 工程經費（單位：萬元）
        public long ConstructionBudget { get; set; }
        /// 用地經費（單位：萬元）
        public long LandAcquisitionBudget { get; set; }
        /// 補償經費（單位：萬元）
        public long CompensationBudget { get; set; }
        /// 合計經費（單位：萬元）
        public long TotalBudget { get; set; }
        public string Remarks { get; set; }

        /// 預拓範圍（經緯度陣列，格式：["緯度,經度", ...]）
        public string PlannedExpansionRange { get; set; }
        /// 街景照片（JSON 格式，鍵為檔名，值為經緯度）
        public string StreetViewPhotos { get; set; }
        /// 備註
        // 預拓範圍的AreaId
        public int PlannedExpansionId { get; set; }
        // 街景的AreaId
        public int StreetViewId { get; set; }
    }
}
