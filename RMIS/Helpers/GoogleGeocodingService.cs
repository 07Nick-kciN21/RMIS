using System.Globalization;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace RMIS.Helpers
{
    /// <summary>
    /// Google Maps 設定（appsettings.json 的 "GoogleMaps" 區段）
    /// </summary>
    public class GoogleMapsSettings
    {
        /// <summary>Geocoding API 金鑰（建議放 user-secrets 或環境變數 GoogleMaps__ApiKey，不要提交到版控）</summary>
        public string ApiKey { get; set; } = "";
    }

    /// <summary>
    /// 地址查詢結果：Address 為 Google 回傳的完整地址
    /// </summary>
    public record GeocodeResult(string Address, double Lat, double Lng);

    /// <summary>
    /// 透過 Google Maps Geocoding API 將「桃園市 + 行政區 + 路名」轉為座標
    /// （取代原本的國土測繪中心 TextQueryAddress）
    /// </summary>
    public class GoogleGeocodingService
    {
        private const string GeocodeUrl = "https://maps.googleapis.com/maps/api/geocode/json";

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly GoogleMapsSettings _settings;
        private readonly ILogger<GoogleGeocodingService> _logger;

        public GoogleGeocodingService(IHttpClientFactory httpClientFactory,
                                      IOptions<GoogleMapsSettings> settings,
                                      ILogger<GoogleGeocodingService> logger)
        {
            _httpClientFactory = httpClientFactory;
            _settings = settings.Value;
            _logger = logger;
        }

        /// <summary>
        /// 查詢桃園市內的地址 / 路名。district 有值時只保留地址含該行政區的結果。
        /// 失敗或查無結果時回傳空清單（錯誤寫入 log，不拋例外）。
        /// </summary>
        public async Task<List<GeocodeResult>> SearchAsync(string? district, string roadName)
        {
            var results = new List<GeocodeResult>();
            if (string.IsNullOrWhiteSpace(roadName)) return results;

            if (string.IsNullOrWhiteSpace(_settings.ApiKey))
            {
                _logger.LogWarning("未設定 GoogleMaps:ApiKey，無法查詢地址: {District} {RoadName}", district, roadName);
                return results;
            }

            // 路名已含行政區時不重複加上
            var name = roadName.Trim();
            var area = string.IsNullOrWhiteSpace(district) || name.StartsWith(district) ? name : $"{district}{name}";
            var address = area;

            // 格式：geocode/json?address={行政區+路名}&key={金鑰}&language=zh-TW
            var url = $"{GeocodeUrl}?address={Uri.EscapeDataString(address)}" +
                      $"&key={Uri.EscapeDataString(_settings.ApiKey)}" +
                      "&language=zh-TW";

            try
            {
                var client = _httpClientFactory.CreateClient();
                var response = await client.GetAsync(url);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Google Geocoding HTTP {Status}: {Address}", (int)response.StatusCode, address);
                    return results;
                }

                var json = JObject.Parse(await response.Content.ReadAsStringAsync());
                var status = (string?)json["status"];
                if (status == "ZERO_RESULTS") return results;
                if (status != "OK")
                {
                    // REQUEST_DENIED（金鑰錯誤 / 未啟用 API）、OVER_QUERY_LIMIT 等
                    _logger.LogWarning("Google Geocoding 狀態 {Status}: {Message}，查詢: {Address}",
                        status, (string?)json["error_message"], address);
                    return results;
                }

                foreach (var item in json["results"] ?? new JArray())
                {
                    var formatted = (string?)item["formatted_address"] ?? "";
                    var loc = item["geometry"]?["location"];
                    if (loc == null) continue;

                    // 限定桃園市，並依行政區過濾
                    if (!formatted.Contains("桃園市")) continue;
                    if (!string.IsNullOrWhiteSpace(district) && !formatted.Contains(district)) continue;

                    var lat = loc.Value<double>("lat");
                    var lng = loc.Value<double>("lng");
                    results.Add(new GeocodeResult(formatted, lat, lng));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Google 地址查詢失敗: {Address}", address);
            }

            return results;
        }

        /// <summary>
        /// 前端沿用的 location 字串格式：「經度,緯度」（與原 TextQueryAddress 相同）
        /// </summary>
        public static string ToLocationString(GeocodeResult r) =>
            string.Format(CultureInfo.InvariantCulture, "{0},{1}", r.Lng, r.Lat);
    }
}
