namespace RMIS.Models.API
{
    public class ExportProjectExcelInput
    {
        public List<ExportRoadProjectExcelRow> Rows { get; set; } = new();

        /// <summary>
        /// 前端查詢表單目前套用的篩選條件摘要（例如行政區、專案名稱關鍵字等），用於匯出檔名
        /// </summary>
        public string? FilterSummary { get; set; }
    }

    public class ExportRoadProjectExcelRow
    {
        public string? Proposer { get; set; }
        public string? AdministrativeDistrict { get; set; }
        public string? StartEndLocation { get; set; }
        public string? RoadLength { get; set; }
        public string? CurrentRoadWidth { get; set; }
        public string? PlannedRoadWidth { get; set; }
        public string? PublicLand { get; set; }
        public string? PrivateLand { get; set; }
        public string? PublicPrivateLand { get; set; }
        public long? ConstructionBudget { get; set; }
        public long? LandAcquisitionBudget { get; set; }
        public long? CompensationBudget { get; set; }
        public long? TotalBudget { get; set; }
        public string? Remarks { get; set; }
    }
}
