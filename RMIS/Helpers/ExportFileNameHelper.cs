namespace RMIS.Helpers
{
    /// <summary>
    /// 統一所有匯出功能的檔名格式：【系統簡稱】_【報表類型】_【篩選條件摘要】_共【N】筆_【匯出日期時間】_v【版次】.副檔名
    /// 例：道路專案系統_專案清冊_桃園區_共25筆_202611201430_v1.0.xlsx
    /// 無篩選條件（或來源不提供）時省略該段。
    /// </summary>
    public static class ExportFileNameHelper
    {
        private const string SystemAbbreviation = "道路專案系統";
        private const string Version = "v1.0";

        /// <param name="includeSeconds">匯出日期時間精確到秒（yyyyMMddHHmmss），供下載的 zip 壓縮檔使用</param>
        public static string Build(string reportType, int totalCount, string extension, DateTime? exportTime = null, string? filterSummary = null, bool includeSeconds = false)
        {
            var time = (exportTime ?? DateTime.Now).ToString(includeSeconds ? "yyyyMMddHHmmss" : "yyyyMMddHHmm");
            var ext = extension.TrimStart('.');
            var filterSegment = string.IsNullOrWhiteSpace(filterSummary) ? "" : $"_{Sanitize(filterSummary)}";
            return $"{SystemAbbreviation}_{Sanitize(reportType)}{filterSegment}_共{totalCount}筆_{time}_{Version}.{ext}";
        }

        private static string Sanitize(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "匯出資料";

            var invalid = Path.GetInvalidFileNameChars();
            var result = new string(value.Where(c => !invalid.Contains(c)).ToArray()).Trim();
            return string.IsNullOrEmpty(result) ? "匯出資料" : result;
        }
    }
}
