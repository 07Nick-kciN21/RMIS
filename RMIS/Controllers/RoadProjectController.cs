using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NPOI.XSSF.UserModel;
using RMIS.Data;
using RMIS.Helpers;
using RMIS.Models;
using RMIS.Models.Admin;
using RMIS.Models.API;
using RMIS.Models.Auth;
using RMIS.Models.sql;
using RMIS.Repositories;
using static RMIS.Models.Map.RoadProject;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace RMIS.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class RoadProjectController : ControllerBase
    {
        private readonly RoadProjectInterface _roadProjectInterface;
        private readonly AdminInterface _adminInterface;
        private readonly AccountInterface _accountInterface;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly MapDBContext _mapDBContext;
        private readonly FilePathSettings _filePaths;
        private readonly ILogger<RoadProjectController> _logger;

        public RoadProjectController(
            RoadProjectInterface roadProjectInterface,
            AdminInterface adminInterface,
            AccountInterface accountInterface,
            UserManager<ApplicationUser> userManager,
            MapDBContext mapDBContext,
            IOptions<FilePathSettings> filePaths,
            ILogger<RoadProjectController> logger)
        {
            _roadProjectInterface = roadProjectInterface;
            _adminInterface = adminInterface;
            _accountInterface = accountInterface;
            _userManager = userManager;
            _mapDBContext = mapDBContext;
            _filePaths = filePaths.Value;
            _logger = logger;
        }

        private void LogOp(string operation, bool isSuccess, string reason = "", Exception exception = null)
        {
            _logger.LogOperation(operation, isSuccess, reason, User.Identity?.Name, HttpContext.GetClientIpAddress(), exception);
        }

        /// <summary>
        /// 透過 LibreOffice headless 將匯出檔案另外轉成 ODF 格式（ods/odt）。
        /// postProcess：轉檔後的後製（例如校正 ODT 浮水印尺寸）。後製也算轉檔的一部分——
        /// 轉檔或後製任一失敗（例如伺服器未安裝 LibreOffice）都只記錄一筆失敗日誌並回傳 null，
        /// 不會產出沒有浮水印的 ODF，也不影響原本格式的匯出。
        /// </summary>
        private byte[]? TryConvertToOdf(byte[] sourceBytes, string sourceExtension, string targetExtension, string logOperation,
            Func<byte[], byte[]>? postProcess = null)
        {
            try
            {
                var sofficePath = HttpContext.RequestServices.GetRequiredService<IConfiguration>()
                    .GetValue<string?>("LibreOffice:SofficePath");
                var odfBytes = OdfConversionHelper.Convert(sourceBytes, sourceExtension, targetExtension, sofficePath);
                return postProcess == null ? odfBytes : postProcess(odfBytes);
            }
            catch (Exception ex)
            {
                LogOp(logOperation, false, $"{targetExtension.ToUpper()} 轉檔或浮水印處理失敗，僅匯出 {sourceExtension}：{ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 匯出 Excel 轉成 ODS 後的後製：
        /// 1. 字型改為標楷體（LibreOffice 匯入 xlsx 時不會套用活頁簿預設字型）
        /// 2. 再交給 LibreOffice 開檔、存檔一次：列維持「最適列高」，但 xlsx 匯入時記錄的是 Excel 預設列高，
        ///    要讓 LibreOffice 依標楷體重新計算後寫回檔案，下一步模擬分頁用的列高才會跟實際開檔/列印時一致
        /// 3. 加上頁面背景浮水印，並把列印範圍擴大到填滿資料所在的最後一頁
        /// </summary>
        private byte[] PostProcessExportOds(byte[] odsBytes, string supplementCode)
        {
            var sofficePath = HttpContext.RequestServices.GetRequiredService<IConfiguration>()
                .GetValue<string?>("LibreOffice:SofficePath");
            var relaid = OdfConversionHelper.Convert(SetOdsFont(odsBytes, "標楷體"), "ods", "ods", sofficePath);
            return AddOdsPageBackgroundWatermark(relaid, BuildWatermarkImageBytes(supplementCode));
        }

        /// <summary>
        /// 檢查目前使用者是否為該道路專案的建立者，只有建立者本人可編輯/刪除。
        /// 回傳 null 表示可以繼續執行，否則回傳應直接回應的 IActionResult。
        /// </summary>
        private async Task<IActionResult?> CheckProjectOwnershipAsync(int roadProjectId)
        {
            var creatorId = await _adminInterface.GetRoadProjectCreatorIdAsync(roadProjectId);

            // 專案不存在，或為新增建立者欄位前的舊資料（沒有記錄建立者）：交由後續流程處理，不在此攔截
            if (creatorId == null)
                return null;

            var currentUser = await _userManager.GetUserAsync(User);
            if (currentUser == null || creatorId != currentUser.Id)
                return Ok(new { success = false, message = "僅建立者本人可編輯或刪除此專案" });

            return null;
        }

        /// <summary>
        /// 根據專案 ID 取得單一道路專案詳細資料
        /// </summary>
        /// <param name="projectId">專案 ID (ProjectId 或 Guid Id)</param>
        [HttpGet("GetProject/{projectId}")]
        public async Task<IActionResult> GetProject(string projectId)
        {
            // 嘗試以 ProjectId 查詢，再以 int Id 查詢
            var project = await _mapDBContext.RoadProjects
                .FirstOrDefaultAsync(p => p.ProjectId == projectId);

            if (project == null && int.TryParse(projectId, out int intId))
                project = await _mapDBContext.RoadProjects.FirstOrDefaultAsync(p => p.Id == intId);

            if (project == null)
            {
                return NotFound(new { success = false, message = $"找不到專案 ID: {projectId}" });
            }

            var currentUser = await _userManager.GetUserAsync(User);
            project.IsOwner = project.CreatedByUserId == null || project.CreatedByUserId == currentUser?.Id;

            return Ok(project);
        }


        /// <summary>
        /// 新增道路專案
        /// </summary>
        [HttpPost("AddProject")]
        public async Task<IActionResult> AddProject([FromBody] RoadProject project)
        {
            if (project == null)
            {
                return BadRequest(new { success = false, message = "接收不到資料" });
            }

            try
            {
                var currentUser = await _userManager.GetUserAsync(User);
                if (currentUser == null)
                {
                    LogOp("新增專案", false, "使用者未登入，拒絕新增");
                    return Unauthorized(new { success = false, message = "請重新登入後再試" });
                }

                project.CreateTime = DateTime.Now;
                project.CreatedByUserId = currentUser.Id;

                // 如果沒有提供 ProjectId，自動產生
                if (string.IsNullOrEmpty(project.ProjectId))
                {
                    project.ProjectId = $"RP{DateTime.Now:yyyyMMddHHmmss}";
                }

                // 自動組合起訖位置
                if (string.IsNullOrEmpty(project.StartEndLocation) && !string.IsNullOrEmpty(project.StartPoint))
                {
                    project.StartEndLocation = string.IsNullOrEmpty(project.EndPoint)
                        ? project.StartPoint
                        : $"{project.StartPoint}至{project.EndPoint}";
                }

                // 設定預設備註
                if (string.IsNullOrEmpty(project.Remarks))
                {
                    project.Remarks = "無";
                }

                await _mapDBContext.RoadProjects.AddAsync(project);
                await _mapDBContext.SaveChangesAsync();

                return Ok(new { success = true, projectId = project.ProjectId, id = project.Id });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = $"新增失敗：{ex.Message}" });
            }
        }

        /// <summary>
        /// 依篩選條件取得 RoadProjects 查詢
        /// </summary>
        private IQueryable<RoadProject> ApplyDashboardFilter(string district, string year, string budget)
        {
            var query = _mapDBContext.RoadProjects.AsQueryable();

            if (!string.IsNullOrEmpty(district))
                query = query.Where(p => p.AdministrativeDistrict == district);

            if (!string.IsNullOrEmpty(year))
                query = query.Where(p => p.ReviewYear == year);

            if (!string.IsNullOrEmpty(budget))
            {
                if (budget == "1000")
                    query = query.Where(p => p.TotalBudget < 1000);
                else if (budget == "1000-5000")
                    query = query.Where(p => p.TotalBudget >= 1000 && p.TotalBudget <= 5000);
                else if (budget == "5000")
                    query = query.Where(p => p.TotalBudget > 5000);
            }

            return query;
        }

        /// <summary>
        /// 取得資料庫中現有的審議年度清單（供儀表板篩選下拉選單使用）
        /// </summary>
        [HttpGet("GetAvailableYears")]
        public async Task<IActionResult> GetAvailableYears()
        {
            var years = await _mapDBContext.RoadProjects
                .Where(p => p.ReviewYear != null && p.ReviewYear != "")
                .Select(p => p.ReviewYear!)
                .Distinct()
                .ToListAsync();

            var sorted = years
                .OrderByDescending(y => int.TryParse(y, out var n) ? n : -1)
                .ThenByDescending(y => y)
                .ToList();

            return Ok(sorted);
        }

        [HttpGet("GetDashboardKPI")]
        public async Task<IActionResult> GetDashboardKPI(string district = "", string year = "", string budget = "")
        {
            var query = ApplyDashboardFilter(district, year, budget);
            var now = DateTime.Now;
            var firstDayOfMonth = new DateTime(now.Year, now.Month, 1);

            var totalCount = await query.CountAsync();
            var lastMonthCount = await query
                .Where(p => p.CreateTime < firstDayOfMonth)
                .CountAsync();
            var monthDiff = totalCount - lastMonthCount;

            var totalBudgetWan = await query.SumAsync(p => (long)p.TotalBudget);
            var totalBudgetYi = Math.Round(totalBudgetWan / 10000.0, 2);

            // 道路總長度（RoadLength 為字串、單位公尺，需載入後解析加總再轉 km）
            var roadLengths = await query.Select(p => p.RoadLength).ToListAsync();
            var totalLengthM = roadLengths
                .Where(l => !string.IsNullOrEmpty(l))
                .Sum(l => double.TryParse(l, out var v) ? v : 0);
            var totalLengthKm = Math.Round(totalLengthM / 1000.0, 2);

            // 工程發包費（ConstructionBudget，單位萬元 → 億元）
            var contractAmountWan = await query.SumAsync(p => (long)p.ConstructionBudget);
            var contractAmountYi = Math.Round(contractAmountWan / 10000.0, 2);
            var contractPercent = totalBudgetWan > 0
                ? Math.Round(contractAmountWan * 100.0 / totalBudgetWan, 1)
                : 0.0;

            return Ok(new
            {
                totalCount,
                monthDiff,
                totalBudget = totalBudgetYi,
                totalLength = totalLengthKm,
                contractAmount = contractAmountYi,
                contractPercent
            });
        }

        [HttpGet("GetStatusRatio")]
        public async Task<IActionResult> GetStatusRatio(string district = "", string year = "", string budget = "")
        {
            return Ok(new { labels = new string[0], data = new double[0], colors = new string[0] });
        }

        [HttpGet("GetDistrictCount")]
        public async Task<IActionResult> GetDistrictCount(string district = "", string year = "", string budget = "")
        {
            var query = ApplyDashboardFilter(district, year, budget);
            var data = await query
                .Where(p => p.AdministrativeDistrict != null && p.AdministrativeDistrict != "")
                .GroupBy(p => p.AdministrativeDistrict)
                .Select(g => new { label = g.Key, count = g.Count() })
                .OrderByDescending(x => x.count)
                .ToListAsync();

            return Ok(new
            {
                labels = data.Select(x => x.label).ToArray(),
                data = data.Select(x => x.count).ToArray()
            });
        }

        [HttpGet("GetBudgetAllocation")]
        public async Task<IActionResult> GetBudgetAllocation(string district = "", string year = "", string budget = "")
        {
            var query = ApplyDashboardFilter(district, year, budget);
            var construction = await query.SumAsync(p => (long)p.ConstructionBudget);
            var land = await query.SumAsync(p => (long)p.LandAcquisitionBudget);
            var compensation = await query.SumAsync(p => (long)p.CompensationBudget);
            var total = construction + land + compensation;

            return Ok(new
            {
                labels = new[] { "工程費", "用地費", "補償費" },
                data = total > 0
                    ? new[] {
                        Math.Round(construction * 100.0 / total, 1),
                        Math.Round(land * 100.0 / total, 1),
                        Math.Round(compensation * 100.0 / total, 1)
                    }
                    : new[] { 0.0, 0.0, 0.0 }
            });
        }

        /// <summary>
        /// 取得最新的道路專案列表
        /// </summary>
        /// <param name="count">取得筆數，預設 5 筆</param>
        [HttpGet("GetLatestProjects")]
        public async Task<IActionResult> GetLatestProjects(int count = 5, string district = "", string year = "", string budget = "")
        {
            var projects = await ApplyDashboardFilter(district, year, budget)
                .OrderByDescending(p => p.CreateTime)
                .Take(count)
                .Select(p => new
                {
                    p.ProjectId,
                    ProjectName = p.StartEndLocation ?? $"{p.StartPoint} - {p.EndPoint}",
                    p.CreateTime,
                    p.AdministrativeDistrict
                })
                .ToListAsync();

            return Ok(projects);
        }

        [HttpGet("GetAllProcessRecords/{projectId}")]
        public async Task<IActionResult> GetAllProcessRecords(string projectId)
        {
            var result = await _roadProjectInterface.GetAllProcessRecordsAsync(projectId);
            return Ok(result);
        }

        [HttpPost("GetLastProcessRecords")]
        public async Task<IActionResult> GetLastProcessRecords([FromBody] List<string> projectIds)
        {
            if (projectIds == null || projectIds.Count == 0)
                return BadRequest(new { success = false, message = "未提供專案 ID" });

            var result = await _roadProjectInterface.GetLastProcessRecordsByProjectIdsAsync(projectIds);
            return Ok(result);
        }

        [HttpPost("AddAllProcessRecord")]
        public async Task<IActionResult> AddAllProcessRecord([FromBody] RoadProjectProcess process)
        {
            if (process == null) return BadRequest(new { success = false, message = "接收不到資料" });

            var currentUser = await _userManager.GetUserAsync(User);
            if (currentUser == null)
            {
                LogOp("新增歷程", false, "使用者未登入，拒絕新增");
                return Unauthorized(new { success = false, message = "請重新登入後再試" });
            }

            process.Id = 0;
            var (result, processId) = await _roadProjectInterface.AddAllProcessRecordAsync(process);

            if (result == "success")
            {
                await AddProcessEditLog(processId, "建立");
                LogOp("新增歷程", true, $"專案:{process.ProjectName}");
                return Ok(new { success = true, processId });
            }

            LogOp("新增歷程", false, $"專案:{process.ProjectName}, {result}");
            return BadRequest(new { success = false, message = result });
        }

        [HttpPut("UpdateAllProcessRecord")]
        public async Task<IActionResult> UpdateAllProcessRecord([FromBody] RoadProjectProcess process)
        {
            if (process == null || process.Id <= 0) return BadRequest(new { success = false, message = "接收不到資料" });

            var currentUser = await _userManager.GetUserAsync(User);
            if (currentUser == null)
            {
                LogOp("更新歷程", false, "使用者未登入，拒絕更新");
                return Unauthorized(new { success = false, message = "請重新登入後再試" });
            }

            var result = await _roadProjectInterface.UpdateAllProcessRecordAsync(process);
            if (result == "success")
            {
                var existing = await _mapDBContext.RoadProjectProcesses.FindAsync(process.Id);
                if (existing != null) await AddProcessEditLog(existing.ProcessId, "修改");
                LogOp("更新歷程", true, $"專案:{existing?.ProjectName}, 記錄標題:{existing?.RecordTitle}");
                return Ok(new { success = true });
            }

            LogOp("更新歷程", false, $"專案:{process.ProjectName}, 記錄標題:{process.RecordTitle}, {result}");
            return BadRequest(new { success = false, message = result });
        }

        /// <summary>
        /// 新增或更新歷程記錄並一併存入佐證檔案（同一交易；任一步驟失敗即全部回滾，不會留下缺檔案的記錄）。
        /// record：歷程記錄 JSON（Id &gt; 0 為更新，否則新增）；files：要新增的佐證檔案
        /// </summary>
        [HttpPost("SaveProcessRecordWithFiles")]
        public async Task<IActionResult> SaveProcessRecordWithFiles([FromForm] string record, [FromForm] List<IFormFile>? files)
        {
            var currentUser = await _userManager.GetUserAsync(User);
            if (currentUser == null)
            {
                LogOp("新增歷程", false, "使用者未登入，拒絕儲存");
                return Unauthorized(new { success = false, message = "請重新登入後再試" });
            }

            var sizeError = CheckProcessFileExtensions(files ?? new List<IFormFile>())
                ?? CheckFileSizes(files ?? new List<IFormFile>());
            if (sizeError != null)
            {
                return BadRequest(new { success = false, message = sizeError });
            }

            RoadProjectProcess? process;
            try
            {
                var jsonOptions = HttpContext.RequestServices
                    .GetRequiredService<IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>>().Value.JsonSerializerOptions;
                process = System.Text.Json.JsonSerializer.Deserialize<RoadProjectProcess>(record, jsonOptions);
            }
            catch (System.Text.Json.JsonException)
            {
                process = null;
            }
            if (process == null) return BadRequest(new { success = false, message = "接收不到資料" });

            var isEdit = process.Id > 0;
            var operation = isEdit ? "更新歷程" : "新增歷程";

            var fileList = new List<(string FileName, byte[] Content)>();
            foreach (var file in files ?? new List<IFormFile>())
            {
                if (file.Length == 0) continue;
                using var fileMs = new MemoryStream();
                await file.CopyToAsync(fileMs);
                fileList.Add((file.FileName, fileMs.ToArray()));
            }

            var uploadUser = User.Identity?.Name ?? currentUser.UserName ?? "";
            var (result, processId) = isEdit
                ? await _roadProjectInterface.UpdateProcessRecordWithFilesAsync(process, fileList, uploadUser)
                : await _roadProjectInterface.AddProcessRecordWithFilesAsync(process, fileList, uploadUser);

            if (result == "success")
            {
                LogOp(operation, true, $"專案:{process.ProjectName}, 記錄標題:{process.RecordTitle}, 附件:{fileList.Count} 個");
                return Ok(new { success = true, processId });
            }

            LogOp(operation, false, $"專案:{process.ProjectName}, 記錄標題:{process.RecordTitle}, {result}");
            return BadRequest(new { success = false, message = result });
        }

        [HttpDelete("DeleteAllProcessRecord/{id}")]
        public async Task<IActionResult> DeleteAllProcessRecord(int id)
        {
            var currentUser = await _userManager.GetUserAsync(User);
            if (currentUser == null)
            {
                LogOp("刪除歷程", false, "使用者未登入，拒絕刪除");
                return Unauthorized(new { success = false, message = "請重新登入後再試" });
            }

            var (result, projectName, recordTitle) = await _roadProjectInterface.DeleteAllProcessRecordAsync(id);
            if (result == "success")
            {
                LogOp("刪除歷程", true, $"專案:{projectName}, 記錄標題:{recordTitle}");
                return Ok(new { success = true, message = "刪除成功" });
            }

            var failReason = recordTitle != null
                ? $"專案:{projectName}, 記錄標題:{recordTitle}, {result}"
                : $"Id:{id}, {result}";
            LogOp("刪除歷程", false, failReason);
            return BadRequest(new { success = false, message = result });
        }

        [HttpPost("UploadProcessFile")]
        public async Task<IActionResult> UploadProcessFile([FromForm] string processId, [FromForm] IFormFile file)
        {
            if (file == null || file.Length == 0)
            {
                return BadRequest("未收到檔案");
            }

            if (string.IsNullOrEmpty(User.Identity?.Name))
            {
                return Unauthorized(new { success = false, message = "請重新登入後再試" });
            }

            var sizeError = CheckProcessFileExtensions(new[] { file }) ?? CheckFileSizes(new[] { file });
            if (sizeError != null)
            {
                return BadRequest(new { success = false, message = sizeError });
            }

            try
            {
                // 讀取檔案內容轉為 Base64
                using var memoryStream = new MemoryStream();
                await file.CopyToAsync(memoryStream);
                var base64String = Convert.ToBase64String(memoryStream.ToArray());

                // 取得檔案類型
                var fileExtension = Path.GetExtension(file.FileName)?.TrimStart('.').ToLower() ?? "";

                // 格式化檔案大小
                var fileSize = FormatFileSize(file.Length);

                // 取得當前使用者
                var uploadUser = User.Identity.Name;

                var processFile = new RoadProjectProcessFile
                {
                    ProcessId = processId,
                    FileName = file.FileName,
                    FileType = fileExtension,
                    Base64String = base64String,
                    FileSize = fileSize,
                    UploadUser = uploadUser
                };

                var result = await _roadProjectInterface.AddProcessFileAsync(processFile);

                if (result == "success")
                {
                    return Ok(new { success = true, message = "檔案上傳成功" });
                }
                else
                {
                    return BadRequest(new { success = false, message = result });
                }
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = $"上傳失敗：{ex.Message}" });
            }
        }

        [HttpPost("UploadProcessFiles")]
        public async Task<IActionResult> UploadProcessFiles([FromForm] string processId, [FromForm] List<IFormFile> files)
        {
            if (files == null || files.Count == 0)
            {
                return BadRequest("未收到檔案");
            }

            if (string.IsNullOrEmpty(User.Identity?.Name))
            {
                return Unauthorized(new { success = false, message = "請重新登入後再試" });
            }

            var sizeError = CheckProcessFileExtensions(files) ?? CheckFileSizes(files);
            if (sizeError != null)
            {
                return BadRequest(new { success = false, message = sizeError });
            }

            var results = new List<object>();
            var uploadUser = User.Identity.Name;

            foreach (var file in files)
            {
                try
                {
                    using var memoryStream = new MemoryStream();
                    await file.CopyToAsync(memoryStream);
                    var base64String = Convert.ToBase64String(memoryStream.ToArray());

                    var fileExtension = Path.GetExtension(file.FileName)?.TrimStart('.').ToLower() ?? "";
                    var fileSize = FormatFileSize(file.Length);

                    var processFile = new RoadProjectProcessFile
                    {
                        ProcessId = processId,
                        FileName = file.FileName,
                        FileType = fileExtension,
                        Base64String = base64String,
                        FileSize = fileSize,
                        UploadUser = uploadUser
                    };

                    var result = await _roadProjectInterface.AddProcessFileAsync(processFile);
                    results.Add(new { fileName = file.FileName, success = result == "success", message = result });
                }
                catch (Exception ex)
                {
                    results.Add(new { fileName = file.FileName, success = false, message = ex.Message });
                }
            }

            return Ok(new { success = true, results });
        }

        [HttpGet("GetProcessFiles/{processId}")]
        public async Task<IActionResult> GetProcessFiles(string processId)
        {
            var files = await _roadProjectInterface.GetProcessFilesByProcessIdAsync(processId);

            // 回傳時不包含 Base64 內容，只回傳檔案資訊
            var fileInfoList = files.Select(f => new
            {
                f.Id,
                f.ProcessId,
                f.FileName,
                f.FileType,
                f.FileSize,
                f.UploadUser
            }).ToList();

            return Ok(fileInfoList);
        }

        [HttpGet("DownloadProcessFile/{fileId}")]
        public async Task<IActionResult> DownloadProcessFile(int fileId)
        {
            var file = await _roadProjectInterface.GetProcessFileByIdAsync(fileId);

            if (file == null)
            {
                return NotFound("找不到檔案");
            }

            try
            {
                // 從實體路徑讀取檔案: {ProcessFile}/{ProjectId}/{Step}/{OrderIndex}/{FileName}
                var filePath = await _roadProjectInterface.GetProcessFilePathAsync(file.ProcessId, file.FileName);

                if (!System.IO.File.Exists(filePath))
                {
                    return NotFound("檔案不存在於伺服器");
                }

                var bytes = await System.IO.File.ReadAllBytesAsync(filePath);
                var contentType = GetContentType(file.FileType);
                return File(bytes, contentType, file.FileName);
            }
            catch (Exception ex)
            {
                return StatusCode(500, $"下載失敗：{ex.Message}");
            }
        }

        [HttpDelete("DeleteProcessFile/{fileId}")]
        public async Task<IActionResult> DeleteProcessFile(int fileId)
        {
            if (string.IsNullOrEmpty(User.Identity?.Name))
            {
                return Unauthorized(new { success = false, message = "請重新登入後再試" });
            }

            var result = await _roadProjectInterface.DeleteProcessFileAsync(fileId);

            if (result == "success")
            {
                return Ok(new { success = true, message = "檔案刪除成功" });
            }

            return BadRequest(new { success = false, message = result });
        }

        [HttpPost("UploadRemarkFiles")]
        public async Task<IActionResult> UploadRemarkFiles([FromForm] int projectId, [FromForm] List<IFormFile> files)
        {
            if (files == null || files.Count == 0)
            {
                return BadRequest("未收到檔案");
            }

            if (string.IsNullOrEmpty(User.Identity?.Name))
            {
                return Unauthorized(new { success = false, message = "請重新登入後再試" });
            }

            // 僅專案建立者可上傳備註附件
            if (await CheckProjectOwnershipAsync(projectId) != null)
            {
                return StatusCode(403, new { success = false, message = "僅建立者本人可編輯此專案的備註附件" });
            }

            var sizeError = CheckFileSizes(files);
            if (sizeError != null)
            {
                return BadRequest(new { success = false, message = sizeError });
            }

            var results = new List<object>();
            var uploadUser = User.Identity.Name;

            foreach (var file in files)
            {
                try
                {
                    using var memoryStream = new MemoryStream();
                    await file.CopyToAsync(memoryStream);
                    var base64String = Convert.ToBase64String(memoryStream.ToArray());

                    var fileExtension = Path.GetExtension(file.FileName)?.TrimStart('.').ToLower() ?? "";
                    var fileSize = FormatFileSize(file.Length);

                    var remarkFile = new RoadProjectRemarkFile
                    {
                        ProjectId = projectId,
                        FileName = file.FileName,
                        FileType = fileExtension,
                        Base64String = base64String,
                        FileSize = fileSize,
                        UploadUser = uploadUser
                    };

                    var result = await _roadProjectInterface.AddRemarkFileAsync(remarkFile);
                    results.Add(new { fileName = file.FileName, success = result == "success", message = result });
                }
                catch (Exception ex)
                {
                    results.Add(new { fileName = file.FileName, success = false, message = ex.Message });
                }
            }

            return Ok(new { success = true, results });
        }

        [HttpGet("GetRemarkFiles/{projectId}")]
        public async Task<IActionResult> GetRemarkFiles(int projectId)
        {
            var files = await _roadProjectInterface.GetRemarkFilesByProjectIdAsync(projectId);

            // 回傳時不包含 Base64 內容，只回傳檔案資訊
            var fileInfoList = files.Select(f => new
            {
                f.Id,
                f.ProjectId,
                f.FileName,
                f.FileType,
                f.FileSize,
                f.UploadUser
            }).ToList();

            return Ok(fileInfoList);
        }

        [HttpGet("DownloadRemarkFile/{fileId}")]
        public async Task<IActionResult> DownloadRemarkFile(int fileId)
        {
            var file = await _roadProjectInterface.GetRemarkFileByIdAsync(fileId);

            if (file == null)
            {
                return NotFound("找不到檔案");
            }

            try
            {
                var filePath = await _roadProjectInterface.GetRemarkFilePathAsync(file.ProjectId, file.FileName);

                if (!System.IO.File.Exists(filePath))
                {
                    return NotFound("檔案不存在於伺服器");
                }

                var bytes = await System.IO.File.ReadAllBytesAsync(filePath);
                var contentType = GetContentType(file.FileType);
                return File(bytes, contentType, file.FileName);
            }
            catch (Exception ex)
            {
                return StatusCode(500, $"下載失敗：{ex.Message}");
            }
        }

        [HttpDelete("DeleteRemarkFile/{fileId}")]
        public async Task<IActionResult> DeleteRemarkFile(int fileId)
        {
            if (string.IsNullOrEmpty(User.Identity?.Name))
            {
                return Unauthorized(new { success = false, message = "請重新登入後再試" });
            }

            // 僅專案建立者可刪除備註附件
            var remarkFile = await _roadProjectInterface.GetRemarkFileByIdAsync(fileId);
            if (remarkFile != null && await CheckProjectOwnershipAsync(remarkFile.ProjectId) != null)
            {
                return StatusCode(403, new { success = false, message = "僅建立者本人可編輯此專案的備註附件" });
            }

            var result = await _roadProjectInterface.DeleteRemarkFileAsync(fileId);

            if (result == "success")
            {
                return Ok(new { success = true, message = "檔案刪除成功" });
            }

            return BadRequest(new { success = false, message = result });
        }

        [HttpGet("GetProcessEditLogs/{processId}")]
        public async Task<IActionResult> GetProcessEditLogs(string processId)
        {
            var logs = await _mapDBContext.ProcessEditLogs
                .Where(l => l.ProcessId == processId)
                .OrderBy(l => l.RecordTime)
                .Select(l => new { l.Id, l.ProcessId, l.RecordTime, l.OperationType })
                .ToListAsync();
            return Ok(logs);
        }

        private async Task AddProcessEditLog(string processId, string operationType)
        {
            _mapDBContext.ProcessEditLogs.Add(new ProcessEditLog
            {
                ProcessId = processId,
                RecordTime = DateTime.Now,
                OperationType = operationType
            });
            await _mapDBContext.SaveChangesAsync();
        }

        private string GetContentType(string fileType)
        {
            var contentTypes = new Dictionary<string, string>
            {
                { "pdf", "application/pdf" },
                { "doc", "application/msword" },
                { "docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document" },
                { "xls", "application/vnd.ms-excel" },
                { "xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" },
                { "ppt", "application/vnd.ms-powerpoint" },
                { "pptx", "application/vnd.openxmlformats-officedocument.presentationml.presentation" },
                { "jpg", "image/jpeg" },
                { "jpeg", "image/jpeg" },
                { "png", "image/png" },
                { "gif", "image/gif" },
                { "zip", "application/zip" },
                { "rar", "application/x-rar-compressed" },
                { "odt", "application/vnd.oasis.opendocument.text" },
                { "ods", "application/vnd.oasis.opendocument.spreadsheet" }
            };

            return contentTypes.TryGetValue(fileType?.ToLower() ?? "", out var type)
                ? type
                : "application/octet-stream";
        }

        /// <summary>
        /// 歷程佐證文件、備註附件的單一檔案大小檢查（UploadLimits:MaxFileMB）。
        /// 有檔案超過上限時回傳錯誤訊息（列出檔名），否則回傳 null
        /// </summary>
        private string? CheckFileSizes(IEnumerable<IFormFile?> files)
        {
            var maxMB = HttpContext.RequestServices.GetRequiredService<IConfiguration>()
                .GetValue<int?>("UploadLimits:MaxFileMB") ?? 20;
            var maxBytes = maxMB * 1024L * 1024L;

            var oversized = files
                .Where(f => f != null && f.Length > maxBytes)
                .Select(f => $"{f!.FileName}（{f.Length / 1024d / 1024d:0.#} MB）")
                .ToList();

            return oversized.Count == 0
                ? null
                : $"以下檔案超過單一檔案大小上限 {maxMB} MB：{string.Join("、", oversized)}";
        }

        /// <summary>
        /// 歷程佐證文件允許的副檔名（與新增歷程視窗的提示一致）
        /// </summary>
        private static readonly HashSet<string> AllowedProcessFileExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".jpg", ".jpeg", ".png", ".zip"
        };

        /// <summary>
        /// 歷程佐證文件的格式檢查。有不允許的檔案時回傳錯誤訊息（列出檔名），否則回傳 null
        /// </summary>
        private static string? CheckProcessFileExtensions(IEnumerable<IFormFile?> files)
        {
            var invalid = files
                .Where(f => f != null && !AllowedProcessFileExtensions.Contains(Path.GetExtension(f.FileName ?? "")))
                .Select(f => f!.FileName)
                .ToList();

            return invalid.Count == 0
                ? null
                : $"以下檔案格式不支援：{string.Join("、", invalid)}（僅支援 PDF、DOC、DOCX、XLS、XLSX、PPT、PPTX、JPG、PNG、ZIP）";
        }

        private string FormatFileSize(long bytes)
        {
            if (bytes == 0) return "0 Bytes";
            string[] sizes = { "Bytes", "KB", "MB", "GB" };
            int i = (int)Math.Floor(Math.Log(bytes) / Math.Log(1024));
            return Math.Round(bytes / Math.Pow(1024, i), 2) + " " + sizes[i];
        }

        // ===== 從 AdminAPI 轉移的道路專案相關 API =====

        [HttpPost("updateProjectData")]
        public async Task<IActionResult> UpdateProjectData([FromForm] UpdateProjectInput projectData)
        {
            try
            {
                var currentUser = await _userManager.GetUserAsync(User);
                if (currentUser == null)
                {
                    LogOp("更新專案", false, "使用者未登入，拒絕更新");
                    return Unauthorized(new { success = false, message = "請重新登入後再試" });
                }

                var currentUserPermission = await _accountInterface.GetUserPermission(currentUser.Id, "專案查詢");

                if (!currentUserPermission.Update)
                {
                    return Ok(new { success = false, message = "無權限更新資料" });
                }

                var ownershipError = await CheckProjectOwnershipAsync(projectData.Id);
                if (ownershipError != null) return ownershipError;

                var (updated, _) = await _adminInterface.UpdateProjectDataAsync(projectData);
                if (updated)
                {
                    return Ok(new { success = true, message = "資料已更新" });
                }
                else
                {
                    return BadRequest(new { success = false, message = "資料未更新" });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex);
                return StatusCode(500, new { success = false, message = ex.Message });
            }
        }

        [HttpGet("getPoints/{projectId}")]
        public async Task<IActionResult> GetPoints(int projectId)
        {
            var result = await _adminInterface.GetPointsByProjectIdAsync(projectId);
            return Ok(result);
        }

        [HttpPost("confirmCoordinate/{projectId}")]
        public async Task<IActionResult> ConfirmCoordinate(int projectId)
        {
            try
            {
                var currentUser = await _userManager.GetUserAsync(User);
                if (currentUser == null)
                {
                    LogOp("確認座標", false, "使用者未登入，拒絕確認");
                    return Unauthorized(new { success = false, message = "請重新登入後再試" });
                }

                var ownershipError = await CheckProjectOwnershipAsync(projectId);
                if (ownershipError != null) return ownershipError;

                var result = await _adminInterface.ConfirmCoordinateAsync(projectId);
                if (result)
                    return Ok(new { success = true, message = "座標已確認" });
                return BadRequest(new { success = false, message = "找不到指定的專案" });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = ex.Message });
            }
        }

        [HttpPost("updatePoints")]
        public async Task<IActionResult> UpdatePoints([FromForm] UpdatePointsInput input)
        {
            try
            {
                var currentUser = await _userManager.GetUserAsync(User);
                if (currentUser == null)
                {
                    LogOp("更新座標點", false, "使用者未登入，拒絕更新");
                    return Unauthorized(new { success = false, message = "請重新登入後再試" });
                }

                var ownershipError = await CheckProjectOwnershipAsync(input.ProjectId);
                if (ownershipError != null) return ownershipError;

                var photoError = StreetPhotoValidator.Validate(input.PhotoPoints, allowExisting: true);
                if (photoError != null)
                {
                    LogOp("更新座標點", false, photoError);
                    return BadRequest(new { success = false, message = photoError });
                }

                var result = await _adminInterface.UpdateProjectPointsAsync(input.ProjectId, input.RangePoints, input.PhotoPoints, input.StartPointIndex, input.EndPointIndex);
                if (result)
                {
                    return Ok(new { success = true, message = "座標點已更新" });
                }
                return BadRequest(new { success = false, message = "找不到指定的專案" });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = ex.Message });
            }
        }

        [HttpPost("updateProjectPhoto")]
        public async Task<IActionResult> UpdateProjectPhoto([FromForm] UpdateProjectPhotoInput projectPhoto)
        {
            try
            {
                var currentUser = await _userManager.GetUserAsync(User);
                if (currentUser == null)
                {
                    LogOp("更新專案照片", false, "使用者未登入，拒絕更新");
                    return Unauthorized(new { success = false, message = "請重新登入後再試" });
                }

                var currentUserPermission = await _accountInterface.GetUserPermission(currentUser.Id, "專案查詢");

                if (!currentUserPermission.Update)
                {
                    return Ok(new { success = false, message = "無權限更新照片" });
                }
                var updated = await _adminInterface.UpdateProjectPhotoAsync(projectPhoto);
                if (updated)
                {
                    return Ok(new { success = true, message = "照片已更新" });
                }
                else
                {
                    return BadRequest(new { success = false, message = "照片更新失敗" });
                }
            }
            catch
            {
                return StatusCode(500, new { success = false, message = "照片未更新" });
            }
        }

        /// <summary>
        /// 匯出局長補充格式：產生 Word → 在同一交易中建立「局長補充格式」歷程記錄並存入 Word（及開瓶計畫附圖）為佐證文件
        /// → 全部成功才回傳 Word 檔；任一步驟失敗則不留下任何記錄或檔案
        /// </summary>
        [HttpPost("ExportSupplementWord")]
        public async Task<IActionResult> ExportSupplementWord([FromBody] SupplementWordInput input)
        {
            try
            {
                if (string.IsNullOrEmpty(User.Identity?.Name))
                {
                    LogOp("匯出歷程補充資料", false, "使用者未登入，拒絕匯出");
                    return Unauthorized(new { success = false, message = "請重新登入後再試" });
                }

                if (input == null || string.IsNullOrEmpty(input.ProjectId))
                {
                    return BadRequest(new { success = false, message = "缺少專案編號" });
                }

                var project = await _mapDBContext.RoadProjects
                    .Where(p => p.ProjectId == input.ProjectId)
                    .Select(p => new { p.ProjectName, p.StartEndLocation })
                    .FirstOrDefaultAsync();
                input.ProjectName = project?.ProjectName ?? project?.StartEndLocation ?? input.ProjectName;

                // 開瓶計畫附圖：依檔頭判斷實際格式，不支援的格式在建立任何記錄前即擋下
                SupplementImage? image = null;
                if (!string.IsNullOrEmpty(input.ImageBase64))
                {
                    image = DecodeSupplementImage(input.ImageBase64);
                    if (image == null)
                    {
                        return BadRequest(new { success = false, message = "附圖格式不支援，請使用 PNG、JPEG 或 BMP 圖片" });
                    }

                    var maxImageMB = HttpContext.RequestServices.GetRequiredService<IConfiguration>()
                        .GetValue<int?>("UploadLimits:SupplementImageMB") ?? 5;
                    if (image.Bytes.LongLength > maxImageMB * 1024L * 1024L)
                    {
                        return BadRequest(new { success = false, message = $"附圖超過大小上限 {maxImageMB} MB（本次約 {image.Bytes.LongLength / 1024d / 1024d:0.#} MB），請縮小圖片後再試" });
                    }
                }

                // 1. 產生 Word
                var ms = new MemoryStream();
                BuildSupplementWord(ms, input, image, out var headerCode);
                var wordBytes = ms.ToArray();
                var today = DateTime.Now.ToString("yyyyMMdd");
                var exportTime = DateTime.Now;
                var fileName = ExportFileNameHelper.Build("局長補充資料", 1, "docx", exportTime);

                // 另外轉出 ODT（LibreOffice headless），轉檔失敗則記錄並僅保留 docx，不影響本次匯出
                // 轉檔後把 ODT 浮水印尺寸校正成與 Word 相同（LibreOffice 匯入時會依字型重算高度）
                var odtBytes = TryConvertToOdf(wordBytes, "docx", "odt", "匯出歷程補充資料", FixOdtWatermarkSize);

                var files = new List<(string FileName, byte[] Content)> { (fileName, wordBytes) };
                if (odtBytes != null)
                    files.Add((Path.ChangeExtension(fileName, "odt"), odtBytes));

                // 開瓶計畫附圖一併存為佐證文件
                if (image != null)
                {
                    files.Add(($"開瓶計畫附圖_{input.ProjectName}_{today}.{image.Extension}", image.Bytes));
                }

                // 2. 同一交易建立歷程記錄 + 存檔
                var process = new RoadProjectProcess
                {
                    ProjectId = input.ProjectId,
                    RecordType = "局長補充格式",
                    RecordTitle = Path.GetFileNameWithoutExtension(fileName),
                    ExecutionUnit = input.ExecutionUnit,
                    CurrentStatus = input.CurrentStatus,
                    Category = headerCode
                };
                var (result, processId) = await _roadProjectInterface.AddProcessRecordWithFilesAsync(
                    process, files, User.Identity.Name);

                if (result != "success")
                {
                    LogOp("匯出歷程補充資料", false, $"專案:{input.ProjectName}，{result}");
                    return StatusCode(500, new { success = false, message = result });
                }

                LogOp("匯出歷程補充資料", true, $"專案:{input.ProjectName}，歷程:{processId}, 補充碼:{headerCode}");

                if (odtBytes != null)
                {
                    var zipBytes = ExportZipHelper.PackWithOdf(fileName, wordBytes, "odt", odtBytes);
                    return File(zipBytes, "application/zip",
                        ExportFileNameHelper.Build("局長補充資料", 1, "zip", exportTime, includeSeconds: true));
                }
                return File(wordBytes,
                    "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                    fileName);
            }
            catch (Exception ex)
            {
                LogOp("匯出歷程補充資料", false, $"專案:{input?.ProjectName}，{ex.Message}", ex);
                return StatusCode(500, new { success = false, message = ex.Message });
            }
        }

        /// <summary>
        /// 匯出專案列表 Excel（NPOI 產生，第一行為跨欄合併、靠右對齊的匯出時間/匯出人資訊）
        /// </summary>
        [HttpPost("ExportProjectExcel")]
        public async Task<IActionResult> ExportProjectExcel([FromBody] ExportProjectExcelInput input)
        {
            var rows = input?.Rows;
            if (rows == null || rows.Count == 0)
                return BadRequest(new { success = false, message = "沒有可匯出的資料" });

            try
            {
                var currentUser = await _userManager.GetUserAsync(User);
                var exportUser = currentUser?.DisplayName ?? User.Identity?.Name ?? "";

                string[] headers = { "項次", "提案人", "行政區", "起訖位置", "道路長度", "目前路寬", "計畫路寬", "公有土地", "私有土地", "公私土地", "工程經費", "用地經費", "補償經費", "總經費", "備註" };

                var dataRows = rows.Select((p, idx) => new[]
                {
                    (idx + 1).ToString(),
                    p.Proposer ?? "",
                    p.AdministrativeDistrict ?? "",
                    p.StartEndLocation ?? "",
                    $"{p.RoadLength}公尺",
                    $"{p.CurrentRoadWidth}公尺",
                    $"{p.PlannedRoadWidth}公尺",
                    $"{p.PublicLand}筆",
                    $"{p.PrivateLand}筆",
                    $"{p.PublicPrivateLand}筆",
                    $"{p.ConstructionBudget ?? 0}",
                    $"{p.LandAcquisitionBudget ?? 0}",
                    $"{p.CompensationBudget ?? 0}",
                    $"{p.TotalBudget ?? 0}",
                    p.Remarks ?? ""
                }).ToList();

                var headerCode = $"RP{DateTime.Now:yyyyMMddHHmmss}";
                var bytes = BuildExportWorkbook(headers, dataRows, exportUser, out var exportTime, headerCode);

                LogOp("匯出專案列表(Excel)", true, $"已匯出 {rows.Count} 筆專案資料，補充碼:{headerCode}");
                var fileName = ExportFileNameHelper.Build("專案清冊", rows.Count, "xlsx", exportTime, input?.FilterSummary);

                // LibreOffice 轉檔會丟掉 Excel 的頁首圖片浮水印與字型，轉完由 PostProcessExportOds 補回
                var odsBytes = TryConvertToOdf(bytes, "xlsx", "ods", "匯出專案列表(Excel)",
                    ods => PostProcessExportOds(ods, headerCode));
                if (odsBytes != null)
                {
                    var zipBytes = ExportZipHelper.PackWithOdf(fileName, bytes, "ods", odsBytes);
                    return File(zipBytes, "application/zip",
                        ExportFileNameHelper.Build("專案清冊", rows.Count, "zip", exportTime, input?.FilterSummary, includeSeconds: true));
                }
                return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
            }
            catch (Exception ex)
            {
                LogOp("匯出專案列表(Excel)", false, ex.Message, ex);
                return StatusCode(500, new { success = false, message = ex.Message });
            }
        }

        /// <summary>
        /// 匯出任意表格資料 Excel（NPOI 產生，第一行為跨欄合併、靠右對齊的匯出時間/匯出人資訊）
        /// 供歷程匯出等欄位可自選的匯出功能共用
        /// </summary>
        [HttpPost("ExportGenericExcel")]
        public async Task<IActionResult> ExportGenericExcel([FromBody] ExportGenericExcelInput input)
        {
            if (input?.Headers == null || input.Headers.Count == 0 || input.Rows == null || input.Rows.Count == 0)
                return BadRequest(new { success = false, message = "沒有可匯出的資料" });

            try
            {
                var currentUser = await _userManager.GetUserAsync(User);
                var exportUser = currentUser?.DisplayName ?? User.Identity?.Name ?? "";

                var headers = input.Headers.ToArray();
                var dataRows = input.Rows.Select(r => r.ToArray()).ToList();
                var headerCode = $"RP{DateTime.Now:yyyyMMddHHmmss}";

                var bytes = BuildExportWorkbook(headers, dataRows, exportUser, out var exportTime, headerCode);

                var fileLabel = string.IsNullOrWhiteSpace(input.FileLabel) ? "匯出資料" : input.FileLabel;
                var fileName = ExportFileNameHelper.Build(fileLabel, dataRows.Count, "xlsx", exportTime, input.FilterSummary);

                // LibreOffice 轉檔會丟掉 Excel 的頁首圖片浮水印與字型，轉完由 PostProcessExportOds 補回
                var odsBytes = TryConvertToOdf(bytes, "xlsx", "ods", "匯出資料(Excel)",
                    ods => PostProcessExportOds(ods, headerCode));

                // 為本次匯出涵蓋的每個專案，於其歷程新增一筆「歷程匯出」記錄，並將匯出的 Excel（及 ODS）存為佐證文件供下載
                if (input.ProjectIds != null && input.ProjectIds.Count > 0)
                {
                    var uploadUser = User.Identity?.Name ?? exportUser;
                    var files = new List<(string FileName, byte[] Content)> { (fileName, bytes) };
                    if (odsBytes != null)
                        files.Add((Path.ChangeExtension(fileName, "ods"), odsBytes));
                    foreach (var projectId in input.ProjectIds.Distinct())
                    {
                        var process = new RoadProjectProcess
                        {
                            ProjectId = projectId,
                            RecordType = "歷程匯出",
                            RecordTitle = Path.GetFileNameWithoutExtension(fileName),
                            Category = headerCode
                        };
                        var (result, _) = await _roadProjectInterface.AddProcessRecordWithFilesAsync(process, files, uploadUser);
                        if (result != "success")
                            LogOp("匯出歷程", false, $"專案:{projectId}，新增歷程匯出記錄失敗:{result}");
                    }
                }

                LogOp("匯出資料(Excel)", true, $"已匯出 {dataRows.Count} 筆資料，補充碼:{headerCode}");

                if (odsBytes != null)
                {
                    var zipBytes = ExportZipHelper.PackWithOdf(fileName, bytes, "ods", odsBytes);
                    return File(zipBytes, "application/zip",
                        ExportFileNameHelper.Build(fileLabel, dataRows.Count, "zip", exportTime, input.FilterSummary, includeSeconds: true));
                }
                return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
            }
            catch (Exception ex)
            {
                LogOp("匯出資料(Excel)", false, ex.Message, ex);
                return StatusCode(500, new { success = false, message = ex.Message });
            }
        }

        /// <summary>
        /// 用 NPOI 建立 Excel：第一行跨欄合併並靠右對齊顯示「匯出時間/匯出人」，第二行為標題列，其後為資料列
        /// </summary>
        private static byte[] BuildExportWorkbook(string[] headers, List<string[]> dataRows, string exportUser, out DateTime exportTime, string? supplementCode = null)
        {
            exportTime = DateTime.Now;
            var metaText = $"匯出時間:{exportTime:yyyy-MM-dd HH:mm:ss} 匯出人:{exportUser}";
            if (!string.IsNullOrEmpty(supplementCode))
                metaText += $" 補充碼:{supplementCode}";

            // 欄寬改用字元顯示寬度估算（而非 AutoSizeColumn），避免依賴 NPOI 用於量測字型的 SkiaSharp
            // （SkiaSharp 的 Runtime 資產在 NPOI 的 nuspec 裡被標記 exclude，不會自動複製到輸出目錄，
            //  呼叫 AutoSizeColumn 會丟出 FileNotFoundException: 無法載入 SkiaSharp 組件）
            // 中文等全形字元約佔半形字元的 2 倍寬度，計算時加權，避免中文欄位被估得過窄
            const int maxWidthChars = 40;
            var columnWidthChars = new int[headers.Length];
            for (int i = 0; i < headers.Length; i++)
                columnWidthChars[i] = GetDisplayWidth(headers[i]);
            foreach (var values in dataRows)
            {
                for (int c = 0; c < values.Length && c < columnWidthChars.Length; c++)
                {
                    var len = GetDisplayWidth(values[c]);
                    if (len > columnWidthChars[c])
                        columnWidthChars[c] = len;
                }
            }

            using var workbook = new XSSFWorkbook();
            var sheet = workbook.CreateSheet("Sheet1");

            // 全部儲存格改用標楷體：所有樣式預設都參照第 0 號字型，直接改它即可（轉出的 ODS 也會沿用）
            // 必須拿掉 scheme="minor"，否則 Excel/LibreOffice 會改用佈景主題字型而忽略這裡的字型名稱
            var defaultFont = (XSSFFont)workbook.GetFontAt(0);
            defaultFont.FontName = "標楷體";
            defaultFont.SetScheme(NPOI.SS.UserModel.FontScheme.NONE);

            // LibreOffice 轉 ODS 時不會套用活頁簿的第 0 號（預設）字型，但會照實匯入「儲存格樣式上另外指定的字型」，
            // 所以再建立一個標楷體字型掛到每個樣式上：ODS 的列高才會在轉檔當下就依標楷體量測，
            // AddOdsPageBackgroundWatermark 依列高模擬分頁時才會跟實際開檔/列印時一致
            var cellFont = workbook.CreateFont();
            cellFont.FontName = "標楷體";
            cellFont.FontHeightInPoints = defaultFont.FontHeightInPoints;

            // 第一行：跨欄合併，靠右對齊的匯出時間/匯出人
            var metaStyle = workbook.CreateCellStyle();
            metaStyle.Alignment = NPOI.SS.UserModel.HorizontalAlignment.Right;
            metaStyle.SetFont(cellFont);
            var metaRow = sheet.CreateRow(0);
            for (int i = 0; i < headers.Length; i++)
                metaRow.CreateCell(i).CellStyle = metaStyle;
            metaRow.GetCell(0).SetCellValue(metaText);
            if (headers.Length > 1)
                sheet.AddMergedRegion(new NPOI.SS.Util.CellRangeAddress(0, 0, 0, headers.Length - 1));

            // 第二行起：標題與資料
            // 預設自動換行、垂直置中、水平靠左；列高不固定，由 Excel/LibreOffice 依換行後內容自動調整
            var dataStyle = workbook.CreateCellStyle();
            dataStyle.SetFont(cellFont);
            dataStyle.WrapText = true;
            dataStyle.Alignment = NPOI.SS.UserModel.HorizontalAlignment.Left;
            dataStyle.VerticalAlignment = NPOI.SS.UserModel.VerticalAlignment.Center;

            var headerRow = sheet.CreateRow(1);
            for (int i = 0; i < headers.Length; i++)
            {
                var cell = headerRow.CreateCell(i);
                cell.SetCellValue(headers[i]);
                cell.CellStyle = dataStyle;
            }

            for (int r = 0; r < dataRows.Count; r++)
            {
                var row = sheet.CreateRow(r + 2);
                var values = dataRows[r];
                for (int c = 0; c < values.Length; c++)
                {
                    var cell = row.CreateCell(c);
                    cell.SetCellValue(values[c] ?? "");
                    cell.CellStyle = dataStyle;
                }
            }

            for (int i = 0; i < headers.Length; i++)
                sheet.SetColumnWidth(i, (Math.Min(columnWidthChars[i], maxWidthChars) + 2) * 256);

            // 明確鎖定列印範圍為實際資料範圍：若不設定，Excel/LibreOffice 預設會把整張工作表（含右側、下方大量空白
            // 的預設欄列）都視為可列印範圍，印出一堆多餘的空白頁
            workbook.SetPrintArea(0, 0, headers.Length - 1, 0, dataRows.Count + 1);

            // 預設版面：A3 橫向（轉出的 ODS 也會沿用這組頁面設定）
            sheet.PrintSetup.PaperSize = 8; // ECMA-376 紙張代碼 8 = A3（NPOI 的 PaperSize.A3 列舉值對不上規格，直接寫數值）
            sheet.PrintSetup.Landscape = true;

            // 浮水印：放進頁首（&G 圖片代碼），讓 Excel 用 A3 列印時每一頁都會自動印出同一張浮水印
            // 注意：floating picture（workbook.AddPicture + CreatePicture）只會固定貼在某個儲存格範圍，
            // 列印成多頁時只有那一頁看得到；頁首/頁尾的圖片才是 Excel 唯一會「每頁自動重複」的機制
            byte[]? watermarkBytes = null;
            if (!string.IsNullOrEmpty(supplementCode))
            {
                watermarkBytes = BuildWatermarkImageBytes(supplementCode);
                // 注意：這裡不能用 sheet.Header.Center = "&G"——NPOI 會把它寫成 <oddHeader><![CDATA[&C&G]]></oddHeader>，
                // 這種 CDATA 寫法雖然通過 OOXML 格式驗證，Excel 卻不會真的畫出圖片（實測過，標準 Excel 另存的檔案一律是
                // &amp; 實體逸出，不是 CDATA）。headerFooter 元素改在 InjectHeaderWatermarkPicture 裡自己插入正確格式。
            }

            using var ms = new MemoryStream();
            workbook.Write(ms, leaveOpen: true);
            var bytes = ms.ToArray();

            if (watermarkBytes != null)
                bytes = InjectHeaderWatermarkPicture(bytes, watermarkBytes);

            return bytes;
        }

        /// <summary>
        /// 在產生好的 xlsx 裡，用「頁首圖片」(legacyDrawingHF + VML) 的方式嵌入浮水印。
        /// NPOI 沒有提供頁首/頁尾圖片的高階 API，所以在 Write() 完成後直接對 zip 內的 XML 做後製：
        /// 寫入圖片到 xl/media、建立 xl/drawings/vmlDrawing1.vml（含對圖片的關聯），
        /// 連同 headerFooter（&amp;G 圖片代碼）一起插入 xl/worksheets/sheet1.xml，
        /// 再讓它透過 legacyDrawingHF 參照這個 VML drawing。
        /// </summary>
        private static byte[] InjectHeaderWatermarkPicture(byte[] xlsxBytes, byte[] pngBytes, int sheetIndex = 1)
        {
            using var ms = new MemoryStream();
            ms.Write(xlsxBytes, 0, xlsxBytes.Length);
            ms.Position = 0;

            using (var archive = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Update, true))
            {
                string ReadEntryText(string path)
                {
                    var entry = archive.GetEntry(path);
                    using var s = entry!.Open();
                    using var reader = new StreamReader(s, System.Text.Encoding.UTF8);
                    return reader.ReadToEnd();
                }

                void WriteEntryText(string path, string content)
                {
                    archive.GetEntry(path)?.Delete();
                    var entry = archive.CreateEntry(path);
                    using var s = entry.Open();
                    using var writer = new StreamWriter(s, new System.Text.UTF8Encoding(false));
                    writer.Write(content);
                }

                void WriteEntryBytes(string path, byte[] content)
                {
                    archive.GetEntry(path)?.Delete();
                    var entry = archive.CreateEntry(path);
                    using var s = entry.Open();
                    s.Write(content, 0, content.Length);
                }

                const string mediaPath = "xl/media/watermarkHF1.png";
                WriteEntryBytes(mediaPath, pngBytes);

                const string contentTypesPath = "[Content_Types].xml";
                var contentTypes = ReadEntryText(contentTypesPath);
                if (!contentTypes.Contains("Extension=\"png\""))
                    contentTypes = contentTypes.Replace("</Types>", "<Default Extension=\"png\" ContentType=\"image/png\"/></Types>");
                if (!contentTypes.Contains("Extension=\"vml\""))
                    contentTypes = contentTypes.Replace("</Types>", "<Default Extension=\"vml\" ContentType=\"application/vnd.openxmlformats-officedocument.vmlDrawing\"/></Types>");
                WriteEntryText(contentTypesPath, contentTypes);

                // VML drawing 本體：_x0000_t75 是 Excel 自己插入頁首/頁尾圖片時固定使用的 shapetype
                const string vmlPath = "xl/drawings/vmlDrawing1.vml";
                var vml = @"<xml xmlns:v=""urn:schemas-microsoft-com:vml"" xmlns:o=""urn:schemas-microsoft-com:office:office"" xmlns:x=""urn:schemas-microsoft-com:office:excel"">
 <o:shapelayout v:ext=""edit""><o:idmap v:ext=""edit"" data=""1""/></o:shapelayout>
 <v:shapetype id=""_x0000_t75"" coordsize=""21600,21600"" o:spt=""75"" o:preferrelative=""t"" path=""m@4@5l@4@11@9@11@9@5xe"" filled=""f"" stroked=""f"">
  <v:stroke joinstyle=""miter""/>
  <v:formulas>
   <v:f eqn=""if lineDrawn pixelLineWidth 0""/>
   <v:f eqn=""sum @0 1 0""/>
   <v:f eqn=""sum 0 0 @1""/>
   <v:f eqn=""prod @2 1 2""/>
   <v:f eqn=""prod @3 21600 pixelWidth""/>
   <v:f eqn=""prod @3 21600 pixelHeight""/>
   <v:f eqn=""sum @0 0 1""/>
   <v:f eqn=""prod @6 1 2""/>
   <v:f eqn=""prod @7 21600 pixelWidth""/>
   <v:f eqn=""sum @8 21600 0""/>
   <v:f eqn=""prod @7 21600 pixelHeight""/>
   <v:f eqn=""sum @10 21600 0""/>
  </v:formulas>
  <v:path o:extrusionok=""f"" gradientshapeok=""t"" o:connecttype=""rect""/>
  <o:lock v:ext=""edit"" aspectratio=""t""/>
 </v:shapetype>
 <v:shape id=""CH"" o:spid=""_x0000_s1025"" type=""#_x0000_t75"" style=""position:absolute;margin-left:0;margin-top:0;width:675pt;height:675pt;z-index:1"">
  <v:imagedata o:relid=""rId1"" o:title=""watermark""/>
  <o:lock v:ext=""edit"" rotation=""t""/>
 </v:shape>
</xml>";
                WriteEntryText(vmlPath, vml);

                const string vmlRelsPath = "xl/drawings/_rels/vmlDrawing1.vml.rels";
                var vmlRels = @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<Relationships xmlns=""http://schemas.openxmlformats.org/package/2006/relationships""><Relationship Id=""rId1"" Type=""http://schemas.openxmlformats.org/officeDocument/2006/relationships/image"" Target=""../media/watermarkHF1.png""/></Relationships>";
                WriteEntryText(vmlRelsPath, vmlRels);

                // sheet1.xml.rels：加一條指向 vmlDrawing1.vml 的關係（檔案可能本來就不存在）
                var sheetRelsPath = $"xl/worksheets/_rels/sheet{sheetIndex}.xml.rels";
                var sheetRelsEntry = archive.GetEntry(sheetRelsPath);
                string newRid;
                string sheetRels;
                if (sheetRelsEntry == null)
                {
                    newRid = "rId1";
                    sheetRels = $@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<Relationships xmlns=""http://schemas.openxmlformats.org/package/2006/relationships""><Relationship Id=""{newRid}"" Type=""http://schemas.openxmlformats.org/officeDocument/2006/relationships/vmlDrawing"" Target=""../drawings/vmlDrawing1.vml""/></Relationships>";
                }
                else
                {
                    sheetRels = ReadEntryText(sheetRelsPath);
                    var existingIds = System.Text.RegularExpressions.Regex.Matches(sheetRels, "Id=\"rId(\\d+)\"")
                        .Select(m => int.Parse(m.Groups[1].Value)).ToList();
                    var nextId = existingIds.Count > 0 ? existingIds.Max() + 1 : 1;
                    newRid = "rId" + nextId;
                    sheetRels = sheetRels.Replace("</Relationships>",
                        $@"<Relationship Id=""{newRid}"" Type=""http://schemas.openxmlformats.org/officeDocument/2006/relationships/vmlDrawing"" Target=""../drawings/vmlDrawing1.vml""/></Relationships>");
                }
                WriteEntryText(sheetRelsPath, sheetRels);

                // sheetN.xml：自己插入 <headerFooter>（用 &amp; 實體逸出，不能是 CDATA，見上面的說明），
                // 緊接著在後面插入 <legacyDrawingHF r:id="..."/>（CT_Worksheet 規定兩者都要接在 pageSetup 之後）
                var sheetPath = $"xl/worksheets/sheet{sheetIndex}.xml";
                var sheetXml = ReadEntryText(sheetPath);
                const string headerFooterTag = "<headerFooter><oddHeader>&amp;C&amp;G</oddHeader></headerFooter>";
                if (!sheetXml.Contains("<headerFooter"))
                {
                    sheetXml = System.Text.RegularExpressions.Regex.Replace(
                        sheetXml, "(<pageSetup\\b[^>]*/>)", "$1" + headerFooterTag);
                }
                var legacyTag = $"<legacyDrawingHF r:id=\"{newRid}\"/>";
                sheetXml = sheetXml.Contains("</headerFooter>")
                    ? sheetXml.Replace("</headerFooter>", "</headerFooter>" + legacyTag)
                    : sheetXml.Replace("</worksheet>", legacyTag + "</worksheet>");
                WriteEntryText(sheetPath, sheetXml);
            }

            return ms.ToArray();
        }

        /// <summary>
        /// 產生浮水印圖片（PNG，含透明背景）：將補充碼以淺灰色、半透明文字繪製一次，呈右上到左下的斜向，供嵌入 Excel 工作表做追蹤辨識用
        /// </summary>
        private static byte[] BuildWatermarkImageBytes(string text)
        {
            const int width = 900, height = 900;

            using var bmp = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var g = System.Drawing.Graphics.FromImage(bmp);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            // 必須用 AntiAlias（而非預設的 ClearType 類提示），否則半透明筆刷畫出來的文字在透明背景上會被錯誤合成為接近不透明
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);

            using var font = new System.Drawing.Font("標楷體", 40, System.Drawing.FontStyle.Bold);
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(50, 128, 128, 128));

            g.TranslateTransform(width / 2f, height / 2f);
            g.RotateTransform(-30); // 負角度＝逆時針旋轉，文字呈右上到左下的斜線
            var size = g.MeasureString(text, font);
            g.DrawString(text, font, brush, -size.Width / 2f, -size.Height / 2f);

            using var imgMs = new MemoryStream();
            bmp.Save(imgMs, System.Drawing.Imaging.ImageFormat.Png);
            return imgMs.ToArray();
        }

        /// <summary>
        /// 計算文字的顯示寬度：中文、全形符號等 CJK 字元視為半形字元的 2 倍寬度
        /// </summary>
        private static int GetDisplayWidth(string? text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int width = 0;
            foreach (var ch in text)
                width += IsWideChar(ch) ? 2 : 1;
            return width;
        }

        private static bool IsWideChar(char c) =>
            (c >= 0x1100 && c <= 0x115F) ||  // Hangul Jamo
            (c >= 0x2E80 && c <= 0xA4CF) ||  // CJK 部首、符號、假名、CJK 統一表意文字等
            (c >= 0xAC00 && c <= 0xD7A3) ||  // Hangul 音節
            (c >= 0xF900 && c <= 0xFAFF) ||  // CJK 相容表意文字
            (c >= 0xFF00 && c <= 0xFF60) ||  // 全形字元
            (c >= 0xFFE0 && c <= 0xFFE6);    // 全形符號

        /// <summary>
        /// 已解碼的開瓶計畫附圖（格式依檔頭判斷）
        /// </summary>
        private sealed record SupplementImage(byte[] Bytes, PartTypeInfo PartType, string Extension);

        /// <summary>
        /// 解碼 data URL / Base64 圖片，並依檔頭（magic bytes）判斷實際格式。
        /// 支援 Word 可直接嵌入的 PNG、JPEG、BMP；無法解碼或其他格式回傳 null。
        /// （WebP、AVIF、SVG 等格式由前端先轉成 PNG 再送出）
        /// </summary>
        private static SupplementImage? DecodeSupplementImage(string dataUrl)
        {
            byte[] bytes;
            try
            {
                var base64Str = dataUrl;
                var comma = base64Str.IndexOf(',');
                if (comma >= 0) base64Str = base64Str[(comma + 1)..];
                bytes = Convert.FromBase64String(base64Str);
            }
            catch (FormatException)
            {
                return null;
            }

            bool StartsWith(params byte[] sig) => bytes.Length >= sig.Length && bytes.AsSpan(0, sig.Length).SequenceEqual(sig);

            if (StartsWith(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)) return new(bytes, ImagePartType.Png, "png");
            if (StartsWith(0xFF, 0xD8, 0xFF)) return new(bytes, ImagePartType.Jpeg, "jpg");
            if (StartsWith(0x42, 0x4D)) return new(bytes, ImagePartType.Bmp, "bmp"); // BM
            return null;
        }

        private static void BuildSupplementWord(MemoryStream ms, SupplementWordInput input, SupplementImage? image, out string headerCode)
        {
            using var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document);
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new Document();
            var body = mainPart.Document.AppendChild(new Body());

            // 頁首：隨機碼 RP + 產生時間 (yyyyMMddHHmmss) 文字列，另搭配同內容的斜向浮水印顯示於頁面底層，供文件追蹤辨識用
            var headerPart = mainPart.AddNewPart<HeaderPart>();
            headerCode = $"RP{DateTime.Now:yyyyMMddHHmmss}";
            var watermarkHeaderXml = $@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<w:hdr xmlns:o=""urn:schemas-microsoft-com:office:office"" xmlns:r=""http://schemas.openxmlformats.org/officeDocument/2006/relationships"" xmlns:v=""urn:schemas-microsoft-com:vml"" xmlns:w=""http://schemas.openxmlformats.org/wordprocessingml/2006/main"" xmlns:w10=""urn:schemas-microsoft-com:office:word"">
  <w:p>
    <w:pPr><w:jc w:val=""right""/></w:pPr>
    <w:r>
      <w:rPr><w:rFonts w:ascii=""標楷體"" w:eastAsia=""標楷體"" w:cs=""標楷體""/></w:rPr>
      <w:t>{headerCode}</w:t>
    </w:r>
  </w:p>
  <w:p>
    <w:pPr><w:pStyle w:val=""Header""/></w:pPr>
    <w:r>
      <w:rPr><w:noProof/></w:rPr>
        <w:pict>
        <v:shapetype id=""_x0000_t136"" coordsize=""21600,21600"" o:spt=""136"" adj=""10800"" path=""m@7,l@8,m@5,21600l@6,21600e"">
          <v:formulas>
            <v:f eqn=""sum #0 0 10800""/>
            <v:f eqn=""prod #0 2 1""/>
            <v:f eqn=""sum 21600 0 @1""/>
            <v:f eqn=""sum 0 0 @2""/>
            <v:f eqn=""sum 21600 0 @3""/>
            <v:f eqn=""if @0 @3 0""/>
            <v:f eqn=""if @0 21600 @1""/>
            <v:f eqn=""if @0 0 @2""/>
            <v:f eqn=""if @0 @4 21600""/>
            <v:f eqn=""mid @5 @6""/>
            <v:f eqn=""mid @8 @5""/>
            <v:f eqn=""mid @7 @8""/>
            <v:f eqn=""mid @6 @7""/>
            <v:f eqn=""sum @6 0 @5""/>
          </v:formulas>
          <v:path textpathok=""t"" o:connecttype=""custom"" o:connectlocs=""@9,0;@10,10800;@11,21600;@12,10800"" o:connectangles=""270,180,90,0""/>
          <v:textpath on=""t"" fitshape=""t""/>
          <v:handles>
            <v:h position=""#0,bottomRight"" xrange=""6629,14971""/>
          </v:handles>
          <o:lock v:ext=""edit"" text=""t"" shapetype=""t""/>
        </v:shapetype>
        <v:shape id=""WatermarkCode"" o:spid=""_x0000_s1026"" type=""#_x0000_t136""
          style=""position:absolute;margin-left:0;margin-top:0;width:{Pt(WordWatermarkWidthPt)}pt;height:{Pt(WordWatermarkHeightPt)}pt;rotation:315;z-index:-251658752;mso-position-horizontal:center;mso-position-horizontal-relative:margin;mso-position-vertical:center;mso-position-vertical-relative:margin""
          o:allowincell=""f"" fillcolor=""silver"" stroked=""f"">
          <v:fill opacity="".5""/>
          <v:textpath style=""font-family:'標楷體';font-size:1pt"" string=""{headerCode}""/>
          <w10:wrap anchorx=""margin"" anchory=""margin""/>
        </v:shape>
      </w:pict>
    </w:r>
  </w:p>
</w:hdr>";
            using (var headerStream = headerPart.GetStream(FileMode.Create, FileAccess.Write))
            using (var headerWriter = new StreamWriter(headerStream, System.Text.Encoding.UTF8))
            {
                headerWriter.Write(watermarkHeaderXml);
            }
            var headerId = mainPart.GetIdOfPart(headerPart);

            // 粗體標楷體 16pt（標題欄位用）
            static RunProperties BoldKaitiRp() => new(
                new RunFonts { Ascii = "標楷體", EastAsia = "標楷體", ComplexScript = "標楷體" },
                new Bold(),
                new BoldComplexScript(),
                new FontSize { Val = "32" },
                new FontSizeComplexScript { Val = "32" });

            // 一般標楷體 16pt（內容用）
            static RunProperties KaitiRp() => new(
                new RunFonts { Ascii = "標楷體", EastAsia = "標楷體", ComplexScript = "標楷體" },
                new FontSize { Val = "32" },
                new FontSizeComplexScript { Val = "32" });

            // 垂直 KV 表格的 Key 欄（左欄，寬 2547）
            static TableCell DataKeyCell(string text) => new(
                new TableCellProperties(
                    new TableCellWidth { Width = "2547", Type = TableWidthUnitValues.Dxa }),
                new Paragraph(
                    new ParagraphProperties(
                        new SpacingBetweenLines { Line = "520", LineRule = LineSpacingRuleValues.Exact, After = "0" },
                        new Justification { Val = JustificationValues.Both }),
                    new Run(KaitiRp(), new Text(text) { Space = SpaceProcessingModeValues.Preserve })));

            // 垂直 KV 表格的 Value 欄（右欄，寬 6513）
            static TableCell DataValCell(string text) => new(
                new TableCellProperties(
                    new TableCellWidth { Width = "6513", Type = TableWidthUnitValues.Dxa }),
                new Paragraph(
                    new ParagraphProperties(
                        new SpacingBetweenLines { Line = "520", LineRule = LineSpacingRuleValues.Exact, After = "0" },
                        new Justification { Val = JustificationValues.Both }),
                    new Run(KaitiRp(), new Text(text) { Space = SpaceProcessingModeValues.Preserve })));

            // 合併路寬
            string roadWidth;
            if (!string.IsNullOrEmpty(input.CurrentRoadWidth) && !string.IsNullOrEmpty(input.PlannedRoadWidth))
                roadWidth = $"現況{input.CurrentRoadWidth}/計畫{input.PlannedRoadWidth}";
            else
                roadWidth = !string.IsNullOrEmpty(input.CurrentRoadWidth) ? input.CurrentRoadWidth
                          : input.PlannedRoadWidth ?? "";

            // 1. 題目段落（粗體紅色「題目」+ 一般文字內容）
            body.Append(new Paragraph(
                new ParagraphProperties(
                    new PageBreakBefore(),
                    new SpacingBetweenLines { Line = "480", LineRule = LineSpacingRuleValues.Exact, Before = "0", After = "0" }),
                new Run(
                    new RunProperties(
                        new RunFonts { Ascii = "標楷體", EastAsia = "標楷體", ComplexScript = "標楷體" },
                        new Bold(), new BoldComplexScript(),
                        new Color { Val = "FF0000" },
                        new FontSize { Val = "40" }, new FontSizeComplexScript { Val = "40" }),
                    new Text("題目")),
                new Run(BoldKaitiRp(), new Text("：")),
                new Run(KaitiRp(), new Text(input.ProjectName ?? ""))));

            // 2. 報告機關(科室) 段落
            body.Append(new Paragraph(
                new ParagraphProperties(
                    new SpacingBetweenLines { Line = "480", LineRule = LineSpacingRuleValues.Exact, Before = "0", After = "0" }),
                new Run(BoldKaitiRp(), new Text("報告機關(科室)：")),
                new Run(KaitiRp(), new Text(input.ExecutionUnit ?? ""))));

            // 3. 關心議員 段落
            body.Append(new Paragraph(
                new ParagraphProperties(
                    new SpacingBetweenLines { Line = "480", LineRule = LineSpacingRuleValues.Exact }),
                new Run(BoldKaitiRp(), new Text("關心議員：")),
                new Run(KaitiRp(), new Text(input.Proposer ?? ""))));

            // 4. 執行現況 標題段落（含浮動橫線，與原始文件一致）
            {
                // 浮動直線用 OpenXmlPartRootElement 外的通用解析方式：
                // DocumentFormat.OpenXml.OpenXmlElement 支援 new Run { InnerXml = "..." }
                // 但 Run.InnerXml 只能設定 run 內部元素，所以用 Paragraph.InnerXml 注入整段
                const string parasXml =
                    "<w:pPr xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">" +
                    "<w:spacing w:line=\"480\" w:lineRule=\"exact\"/><w:jc w:val=\"both\"/></w:pPr>" +
                    "<w:r xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">" +
                    "<w:rPr><w:rFonts w:ascii=\"標楷體\" w:eastAsia=\"標楷體\" w:hAnsi=\"標楷體\"/>" +
                    "<w:b/><w:bCs/><w:sz w:val=\"32\"/><w:szCs w:val=\"32\"/></w:rPr>" +
                    "<w:drawing xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" " +
                    "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" " +
                    "xmlns:wps=\"http://schemas.microsoft.com/office/word/2010/wordprocessingShape\">" +
                    "<wp:anchor distT=\"0\" distB=\"0\" distL=\"114300\" distR=\"114300\" simplePos=\"0\" " +
                    "relativeHeight=\"251659264\" behindDoc=\"0\" locked=\"0\" layoutInCell=\"1\" allowOverlap=\"1\">" +
                    "<wp:simplePos x=\"0\" y=\"0\"/>" +
                    "<wp:positionH relativeFrom=\"column\"><wp:posOffset>13970</wp:posOffset></wp:positionH>" +
                    "<wp:positionV relativeFrom=\"paragraph\"><wp:posOffset>33020</wp:posOffset></wp:positionV>" +
                    "<wp:extent cx=\"5819775\" cy=\"635\"/>" +
                    "<wp:effectExtent l=\"0\" t=\"0\" r=\"28575\" b=\"37465\"/>" +
                    "<wp:wrapNone/><wp:docPr id=\"1\" name=\"AutoShape 4\"/>" +
                    "<wp:cNvGraphicFramePr><a:graphicFrameLocks/></wp:cNvGraphicFramePr>" +
                    "<a:graphic><a:graphicData uri=\"http://schemas.microsoft.com/office/word/2010/wordprocessingShape\">" +
                    "<wps:wsp><wps:cNvCnPr><a:cxnSpLocks noChangeShapeType=\"1\"/></wps:cNvCnPr>" +
                    "<wps:spPr bwMode=\"auto\">" +
                    "<a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"5819775\" cy=\"635\"/></a:xfrm>" +
                    "<a:prstGeom prst=\"straightConnector1\"><a:avLst/></a:prstGeom><a:noFill/>" +
                    "<a:ln w=\"9525\"><a:solidFill><a:srgbClr val=\"000000\"/></a:solidFill>" +
                    "<a:round/><a:headEnd/><a:tailEnd/></a:ln>" +
                    "</wps:spPr><wps:bodyPr/></wps:wsp></a:graphicData></a:graphic></wp:anchor></w:drawing></w:r>" +
                    "<w:r xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">" +
                    "<w:rPr><w:rFonts w:ascii=\"標楷體\" w:eastAsia=\"標楷體\" w:hAnsi=\"標楷體\"/>" +
                    "<w:b/><w:bCs/><w:sz w:val=\"32\"/><w:szCs w:val=\"32\"/></w:rPr>" +
                    "<w:t>執行現況：</w:t></w:r>";

                var statusPara = new Paragraph();
                statusPara.InnerXml = parasXml;
                body.Append(statusPara);
            }

            // 5. 基本資料垂直 KV 表格：長度、路寬、工程費、用地費、總經費（兩欄垂直排列）
            var dataTable = new Table(new TableProperties(
                new TableStyle { Val = "a9" },
                new TableWidth { Width = "0", Type = TableWidthUnitValues.Auto },
                new TableLook { Val = "04A0", FirstRow = true },
                TableBorders()));

            dataTable.AppendChild(new TableGrid(
                new GridColumn { Width = "2547" },
                new GridColumn { Width = "6513" }));

            foreach (var (k, v) in new[]
            {
                ("長度", input.RoadLength ?? ""),
                ("路寬", roadWidth),
                ("工程費", input.ConstructionBudget ?? ""),
                ("用地費", input.LandAcquisitionBudget ?? ""),
                ("總經費", input.TotalBudget ?? "")
            })
            {
                var row = new TableRow();
                row.Append(DataKeyCell(k));
                row.Append(DataValCell(v));
                dataTable.Append(row);
            }
            body.Append(dataTable);

            // 兩表格之間空一行
            body.Append(new Paragraph(
                new ParagraphProperties(
                    new SpacingBetweenLines { Line = "480", LineRule = LineSpacingRuleValues.Exact })));

            // 6. 用地取得資訊表格（公聽會 → 徵收核定）
            var landTable = new Table(new TableProperties(
                new TableWidth { Width = "0", Type = TableWidthUnitValues.Auto },
                TableBorders()));

            landTable.AppendChild(new TableGrid(
                new GridColumn { Width = "2547" },
                new GridColumn { Width = "6513" }));

            foreach (var (k, v) in new[]
            {
                ("公聽會",           input.PublicHearing ?? ""),
                ("徵收市價地評會審查", input.MarketPriceReview ?? ""),
                ("協議價購會",        input.NegotiatedPurchaseMeeting ?? ""),
                ("徵收計畫書地政局預審", input.ExpropriationPlanPreReview ?? ""),
                ("徵收計劃書報部",    input.ExpropriationPlanSubmission ?? ""),
                ("徵收核定",         input.ExpropriationApproval ?? "")
            })
            {
                var row = new TableRow();
                row.Append(DataKeyCell(k));
                row.Append(DataValCell(v));
                landTable.Append(row);
            }
            body.Append(landTable);

            // 7. CurrentStatus 內容段落（表格之後，保留換行）
            {
                var statusPara = new Paragraph(
                    new ParagraphProperties(
                        new SpacingBetweenLines { Line = "520", LineRule = LineSpacingRuleValues.Exact }));
                var lines = (input.CurrentStatus ?? "").Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    var run = new Run(KaitiRp(), new Text(lines[i]) { Space = SpaceProcessingModeValues.Preserve });
                    statusPara.Append(run);
                    if (i < lines.Length - 1)
                        statusPara.Append(new Run(new Break()));
                }
                body.Append(statusPara);
            }

            // 3. 開瓶計畫附圖
            if (image != null)
            {
                try
                {
                    var imgPart = mainPart.AddImagePart(image.PartType);
                    using (var imgMs = new MemoryStream(image.Bytes))
                        imgPart.FeedData(imgMs);

                    var imgId = mainPart.GetIdOfPart(imgPart);
                    const long cx = 5040000L; // 14 cm
                    const long cy = 3360000L; // 9.33 cm (3:2)

                    var graphicData = new A.GraphicData(
                        new PIC.Picture(
                            new PIC.NonVisualPictureProperties(
                                new PIC.NonVisualDrawingProperties { Id = 0U, Name = "image1" },
                                new PIC.NonVisualPictureDrawingProperties()),
                            new PIC.BlipFill(
                                new A.Blip { Embed = imgId },
                                new A.Stretch(new A.FillRectangle())),
                            new PIC.ShapeProperties(
                                new A.Transform2D(
                                    new A.Offset { X = 0L, Y = 0L },
                                    new A.Extents { Cx = cx, Cy = cy }),
                                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
                    { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" };

                    var inline = new DW.Inline(
                        new DW.Extent { Cx = cx, Cy = cy },
                        new DW.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
                        new DW.DocProperties { Id = 1U, Name = "Picture 1" },
                        new DW.NonVisualGraphicFrameDrawingProperties(
                            new A.GraphicFrameLocks { NoChangeAspect = true }),
                        new A.Graphic(graphicData));
                    inline.DistanceFromTop = 0U;
                    inline.DistanceFromBottom = 0U;
                    inline.DistanceFromLeft = 0U;
                    inline.DistanceFromRight = 0U;

                    var drawing = new Drawing(inline);

                    body.Append(new Paragraph(
                        new ParagraphProperties(
                            new Justification { Val = JustificationValues.Center },
                            new SpacingBetweenLines { Before = "200" }),
                        new Run(drawing)));
                }
                catch
                {
                    body.Append(new Paragraph(new Run(new Text("（圖片無法嵌入，請手動插入）"))));
                }
            }

            // Page layout: A4, narrow margins
            body.Append(new SectionProperties(
                new HeaderReference { Type = HeaderFooterValues.Default, Id = headerId },
                new PageSize { Width = 11906U, Height = 16838U },
                new PageMargin { Top = 720, Bottom = 720, Left = 1080, Right = 1080 }));

            mainPart.Document.Save();
        }

        // ===== 浮水印尺寸與 ODF 後製 =====

        /// <summary>
        /// Word 浮水印（VML 文字藝術）的框大小。fitshape 會把文字拉伸填滿整個框，
        /// 所以高度必須接近 16 字元補充碼的自然比例，否則 Word 會把字拉得又高又瘦。
        /// 轉成 ODT 時 FixOdtWatermarkSize 會強制套用同一組數值，確保 Word 與 ODT 尺寸一致。
        /// </summary>
        private const double WordWatermarkWidthPt = 415.8;
        private const double WordWatermarkHeightPt = 65.3;

        private static string Pt(double value) => value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        private static string Num(double value) => value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// 解析 ODF 長度字串（例如 "2.35cm"、"0.9067in"、"65pt"），換算成英吋
        /// </summary>
        private static double ParseOdfLengthInch(string value)
        {
            var m = System.Text.RegularExpressions.Regex.Match(value.Trim(), @"^(-?[0-9.]+(?:[eE][-+]?\d+)?)\s*(in|cm|mm|pt|pc)?$");
            if (!m.Success) throw new FormatException($"無法解析長度：{value}");
            var n = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            return m.Groups[2].Value switch
            {
                "cm" => n / 2.54,
                "mm" => n / 25.4,
                "pt" => n / 72,
                "pc" => n / 6,
                _ => n // in 或未標單位
            };
        }

        /// <summary>
        /// 讀出 ODF 封包（zip）的所有檔案交給 modify 修改，再依 ODF 規定重新打包：
        /// mimetype 必須是第一個檔案且不壓縮，其餘檔案保持原順序，新增的檔案接在最後
        /// </summary>
        private static byte[] RewriteOdfPackage(byte[] odfBytes, Action<Dictionary<string, byte[]>> modify)
        {
            var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var order = new List<string>();
            using (var inMs = new MemoryStream(odfBytes))
            using (var zin = new System.IO.Compression.ZipArchive(inMs, System.IO.Compression.ZipArchiveMode.Read))
            {
                foreach (var entry in zin.Entries)
                {
                    if (entry.FullName.EndsWith("/")) continue; // 目錄項目不需保留
                    using var s = entry.Open();
                    using var buffer = new MemoryStream();
                    s.CopyTo(buffer);
                    entries[entry.FullName] = buffer.ToArray();
                    order.Add(entry.FullName);
                }
            }

            modify(entries);

            using var outMs = new MemoryStream();
            using (var zout = new System.IO.Compression.ZipArchive(outMs, System.IO.Compression.ZipArchiveMode.Create, true))
            {
                void Write(string name, System.IO.Compression.CompressionLevel level)
                {
                    var entry = zout.CreateEntry(name, level);
                    using var s = entry.Open();
                    var data = entries[name];
                    s.Write(data, 0, data.Length);
                }

                if (entries.ContainsKey("mimetype"))
                    Write("mimetype", System.IO.Compression.CompressionLevel.NoCompression);
                foreach (var name in order.Where(entries.ContainsKey).Concat(entries.Keys.Except(order)))
                {
                    if (name != "mimetype")
                        Write(name, System.IO.Compression.CompressionLevel.Optimal);
                }
            }
            return outMs.ToArray();
        }

        /// <summary>
        /// 把轉檔後 ODT 裡的浮水印（draw:custom-shape，名稱 WatermarkCode）尺寸強制設回與 Word 相同的
        /// WordWatermarkWidthPt × WordWatermarkHeightPt。
        /// LibreOffice 匯入 docx 時會忽略 VML 的高度、改依字型比例重算（且隨伺服器上的字型而變），
        /// 所以不能只靠 Word 端的設定。旋轉後的中心點維持 LibreOffice 原本算出的位置，只改大小。
        /// 找不到浮水印時丟出例外，讓 TryConvertToOdf 放棄輸出 ODT。
        /// </summary>
        private static byte[] FixOdtWatermarkSize(byte[] odtBytes) => RewriteOdfPackage(odtBytes, entries =>
        {
            const string shapeName = "draw:name=\"WatermarkCode\"";
            var path = new[] { "styles.xml", "content.xml" }
                .FirstOrDefault(p => entries.ContainsKey(p) && System.Text.Encoding.UTF8.GetString(entries[p]).Contains(shapeName))
                ?? throw new InvalidOperationException("ODT 內找不到浮水印圖形（WatermarkCode）");

            var xml = System.Text.Encoding.UTF8.GetString(entries[path]);
            var tagMatch = System.Text.RegularExpressions.Regex.Match(xml, "<draw:custom-shape\\b[^>]*" + shapeName + "[^>]*>");
            if (!tagMatch.Success)
                throw new InvalidOperationException("ODT 浮水印不是預期的文字藝術圖形");

            static string? Attr(string tag, string name)
            {
                var m = System.Text.RegularExpressions.Regex.Match(tag, "\\s" + name + "=\"([^\"]*)\"");
                return m.Success ? m.Groups[1].Value : null;
            }

            var tag = tagMatch.Value;
            var w0 = ParseOdfLengthInch(Attr(tag, "svg:width") ?? throw new InvalidOperationException("浮水印缺少 svg:width"));
            var h0 = ParseOdfLengthInch(Attr(tag, "svg:height") ?? throw new InvalidOperationException("浮水印缺少 svg:height"));
            var w = WordWatermarkWidthPt / 72;
            var h = WordWatermarkHeightPt / 72;

            var newTag = System.Text.RegularExpressions.Regex.Replace(tag, "\\ssvg:width=\"[^\"]*\"", $" svg:width=\"{Num(w)}in\"");
            newTag = System.Text.RegularExpressions.Regex.Replace(newTag, "\\ssvg:height=\"[^\"]*\"", $" svg:height=\"{Num(h)}in\"");

            // draw:transform="rotate (θ) translate (x y)"：圖形先繞原點逆時針轉 θ 再平移。
            // 由舊尺寸算出旋轉後的中心點，再反推新尺寸要用的平移量，讓中心點不變
            var tf = System.Text.RegularExpressions.Regex.Match(newTag,
                "draw:transform=\"rotate \\((-?[0-9.eE+-]+)\\) translate \\((-?[0-9.eE+-]+[a-z]*) (-?[0-9.eE+-]+[a-z]*)\\)\"");
            if (tf.Success)
            {
                var a = double.Parse(tf.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                var tx = ParseOdfLengthInch(tf.Groups[2].Value);
                var ty = ParseOdfLengthInch(tf.Groups[3].Value);
                double cos = Math.Cos(a), sin = Math.Sin(a);
                var cx = w0 / 2 * cos + h0 / 2 * sin + tx;
                var cy = -w0 / 2 * sin + h0 / 2 * cos + ty;
                var ntx = cx - (w / 2 * cos + h / 2 * sin);
                var nty = cy - (-w / 2 * sin + h / 2 * cos);
                newTag = newTag.Replace(tf.Value,
                    $"draw:transform=\"rotate ({tf.Groups[1].Value}) translate ({Num(ntx)}in {Num(nty)}in)\"");
            }
            xml = xml.Replace(tag, newTag);

            // 圖形樣式裡的最小寬高也要一起改，避免比新尺寸大而把框撐開
            var styleName = Attr(tag, "draw:style-name");
            if (styleName != null)
            {
                var styleMatch = System.Text.RegularExpressions.Regex.Match(xml,
                    "<style:style style:name=\"" + System.Text.RegularExpressions.Regex.Escape(styleName) + "\"[^>]*>.*?</style:style>",
                    System.Text.RegularExpressions.RegexOptions.Singleline);
                if (styleMatch.Success)
                {
                    var style = System.Text.RegularExpressions.Regex.Replace(styleMatch.Value, "fo:min-width=\"[^\"]*\"", $"fo:min-width=\"{Num(w)}in\"");
                    style = System.Text.RegularExpressions.Regex.Replace(style, "fo:min-height=\"[^\"]*\"", $"fo:min-height=\"{Num(h)}in\"");
                    xml = xml.Replace(styleMatch.Value, style);
                }
            }

            entries[path] = new System.Text.UTF8Encoding(false).GetBytes(xml);
        });

        /// <summary>
        /// 將轉檔後 ODS 的儲存格字型（西文、亞洲、複雜文字三種）統一改成指定字型。
        /// LibreOffice 匯入 NPOI 產生的 xlsx 時不會套用活頁簿的預設字型，一律改用自己的預設字型
        /// （Liberation Sans / Noto Sans TC），所以要在轉檔後直接改 ODS 的預設儲存格樣式。
        /// </summary>
        private static byte[] SetOdsFont(byte[] odsBytes, string fontName) => RewriteOdfPackage(odsBytes, entries =>
        {
            System.Xml.Linq.XNamespace office = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
            System.Xml.Linq.XNamespace style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";
            System.Xml.Linq.XNamespace svg = "urn:oasis:names:tc:opendocument:xmlns:svg-compatible:1.0";
            var fontAttrs = new[] { style + "font-name", style + "font-name-asian", style + "font-name-complex" };

            foreach (var part in new[] { "styles.xml", "content.xml" })
            {
                if (!entries.TryGetValue(part, out var bytes)) continue;
                System.Xml.Linq.XDocument doc;
                using (var s = new MemoryStream(bytes))
                    doc = System.Xml.Linq.XDocument.Load(s, System.Xml.Linq.LoadOptions.PreserveWhitespace);
                var root = doc.Root ?? throw new InvalidOperationException($"ODS {part} 格式錯誤");

                // 字型宣告：style:font-name 參照的名稱必須在同一個檔案的 font-face-decls 裡宣告
                var decls = root.Element(office + "font-face-decls");
                if (decls == null)
                {
                    decls = new System.Xml.Linq.XElement(office + "font-face-decls");
                    var after = root.Element(office + "scripts");
                    if (after != null) after.AddAfterSelf(decls); else root.AddFirst(decls);
                }
                if (!decls.Elements(style + "font-face").Any(e => (string?)e.Attribute(style + "name") == fontName))
                    decls.Add(new System.Xml.Linq.XElement(style + "font-face",
                        new System.Xml.Linq.XAttribute(style + "name", fontName),
                        new System.Xml.Linq.XAttribute(svg + "font-family", fontName)));

                // 已指定字型的文字屬性全部改掉
                foreach (var props in root.Descendants(style + "text-properties"))
                    foreach (var attr in fontAttrs)
                        if (props.Attribute(attr) != null) props.SetAttributeValue(attr, fontName);

                // 預設儲存格樣式：三種文字一律指定
                if (part == "styles.xml")
                {
                    var defaultCell = root.Descendants(style + "default-style")
                        .FirstOrDefault(e => (string?)e.Attribute(style + "family") == "table-cell")
                        ?? throw new InvalidOperationException("ODS 內找不到預設儲存格樣式");
                    var props = defaultCell.Element(style + "text-properties");
                    if (props == null)
                    {
                        props = new System.Xml.Linq.XElement(style + "text-properties");
                        defaultCell.Add(props);
                    }
                    foreach (var attr in fontAttrs)
                        props.SetAttributeValue(attr, fontName);
                }

                using var ms = new MemoryStream();
                var settings = new System.Xml.XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), Indent = false };
                using (var writer = System.Xml.XmlWriter.Create(ms, settings))
                    doc.Save(writer);
                entries[part] = ms.ToArray();
            }
        });

        /// <summary>
        /// 在轉檔後的 ODS 補上浮水印（LibreOffice 轉檔會丟掉 Excel 的頁首圖片）。
        /// 做法與手動「格式 > 頁面樣式 > 背景 > 圖片」相同：把浮水印設為工作表所用頁面樣式的背景圖（置中、不重複），
        /// 每一張列印頁都會自動帶出同一張圖，不必猜每頁的位置。
        /// 但 Calc 只會在列印範圍實際涵蓋到的區域畫出頁面背景，最後一欄/列所在的頁面若沒被填滿，浮水印會被裁掉，
        /// 所以另外依頁面可列印寬高模擬 Calc 的分頁，把列印範圍往右、往下擴大到「資料所在最後一頁」的頁緣為止
        /// （等同手動在分頁預覽把空白填滿整頁）。
        /// 另外 Calc 的背景圖是對齊「該頁印出的儲存格範圍」置中而非紙張，所以同時把表格設為在頁面上水平、垂直置中，
        /// 浮水印才會在每一頁都落在頁面正中央。
        /// 找不到工作表或頁面樣式時丟出例外，讓 TryConvertToOdf 放棄輸出 ODS。
        /// </summary>
        private static byte[] AddOdsPageBackgroundWatermark(byte[] odsBytes, byte[] pngBytes) => RewriteOdfPackage(odsBytes, entries =>
        {
            System.Xml.Linq.XNamespace office = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
            System.Xml.Linq.XNamespace style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";
            System.Xml.Linq.XNamespace table = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
            System.Xml.Linq.XNamespace text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
            System.Xml.Linq.XNamespace fo = "urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0";
            System.Xml.Linq.XNamespace xlink = "http://www.w3.org/1999/xlink";
            const string picturePath = "Pictures/watermark.png";
            const double defaultRowHeightCm = 0.452, defaultColumnWidthCm = 2.258;

            static System.Xml.Linq.XDocument LoadXml(Dictionary<string, byte[]> e, string name)
            {
                if (!e.TryGetValue(name, out var bytes))
                    throw new InvalidOperationException($"ODS 內找不到 {name}");
                using var s = new MemoryStream(bytes);
                return System.Xml.Linq.XDocument.Load(s, System.Xml.Linq.LoadOptions.PreserveWhitespace);
            }

            static byte[] SaveXml(System.Xml.Linq.XDocument doc)
            {
                using var ms = new MemoryStream();
                var settings = new System.Xml.XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), Indent = false };
                using (var writer = System.Xml.XmlWriter.Create(ms, settings))
                    doc.Save(writer);
                return ms.ToArray();
            }

            static double Cm(string? value, double fallback) =>
                string.IsNullOrEmpty(value) ? fallback : ParseOdfLengthInch(value) * 2.54;

            static int Repeat(System.Xml.Linq.XElement e, System.Xml.Linq.XName name) =>
                int.TryParse((string?)e.Attribute(name), out var n) && n > 0 ? n : 1;

            static string ColumnName(int n) // 1 → A, 27 → AA
            {
                var s = "";
                for (; n > 0; n = (n - 1) / 26) s = (char)('A' + (n - 1) % 26) + s;
                return s;
            }

            var content = LoadXml(entries, "content.xml");
            var styles = LoadXml(entries, "styles.xml");

            System.Xml.Linq.XElement? FindStyle(System.Xml.Linq.XDocument doc, string? name, string family) => name == null ? null :
                doc.Descendants(style + "style").FirstOrDefault(e =>
                    (string?)e.Attribute(style + "name") == name && (string?)e.Attribute(style + "family") == family);

            var sheet = content.Descendants(table + "table").FirstOrDefault()
                ?? throw new InvalidOperationException("ODS 內找不到工作表");
            var sheetName = (string?)sheet.Attribute(table + "name") ?? "Sheet1";

            // ---- 工作表 → 頁面樣式（master-page）→ 頁面版面（page-layout） ----
            var masterPageName = (string?)FindStyle(content, (string?)sheet.Attribute(table + "style-name"), "table")
                ?.Attribute(style + "master-page-name") ?? "Default";
            var masterPage = styles.Descendants(style + "master-page")
                .FirstOrDefault(e => (string?)e.Attribute(style + "name") == masterPageName)
                ?? throw new InvalidOperationException($"ODS 內找不到頁面樣式 {masterPageName}");
            var pageLayoutName = (string?)masterPage.Attribute(style + "page-layout-name");
            var pageLayout = styles.Descendants(style + "page-layout")
                .FirstOrDefault(e => (string?)e.Attribute(style + "name") == pageLayoutName)
                ?? throw new InvalidOperationException($"ODS 內找不到頁面版面 {pageLayoutName}");
            var pageProps = pageLayout.Element(style + "page-layout-properties");
            if (pageProps == null)
            {
                pageProps = new System.Xml.Linq.XElement(style + "page-layout-properties");
                pageLayout.AddFirst(pageProps);
            }

            // ---- 設定頁面背景圖：置中、不重複 ----
            System.Xml.Linq.Extensions.Remove(pageProps.Elements(style + "background-image"));
            pageProps.Add(new System.Xml.Linq.XElement(style + "background-image",
                new System.Xml.Linq.XAttribute(xlink + "href", picturePath),
                new System.Xml.Linq.XAttribute(xlink + "type", "simple"),
                new System.Xml.Linq.XAttribute(xlink + "actuate", "onLoad"),
                new System.Xml.Linq.XAttribute(style + "position", "center center"),
                new System.Xml.Linq.XAttribute(style + "repeat", "no-repeat")));

            // ---- 每頁的儲存格範圍在頁面上水平、垂直置中 ----
            // Calc 的「置中」背景圖並不是對齊紙張中央，而是對齊「該頁實際印出的儲存格範圍」的中央。
            // 每頁欄寬加總通常填不滿可列印寬度（例如 A3 橫向可印 38.4cm，第 1 頁 A~N 欄只有 34.5cm），
            // 且儲存格預設從左上角開始排，浮水印就會往左/上偏，而且每頁偏移量都不同。
            // 讓儲存格範圍在頁面上置中（等同「格式 > 頁面樣式 > 頁面 > 表格對齊：水平、垂直」），
            // 背景圖的中心就會與可列印區域的中心重合，每頁的浮水印都落在同一個位置。
            pageProps.SetAttributeValue(style + "table-centering", "both");

            // ---- 算出資料實際範圍與每欄寬、每列高 ----
            var rowHeights = new List<double>();
            var lastRow = 0;
            var lastCol = 0;
            var trailingRowHeight = defaultRowHeightCm;
            foreach (var row in sheet.Descendants(table + "table-row"))
            {
                var height = Cm((string?)FindStyle(content, (string?)row.Attribute(table + "style-name"), "table-row")
                    ?.Element(style + "table-row-properties")?.Attribute(style + "row-height"), defaultRowHeightCm);
                var hasContent = false;
                var col = 0;
                foreach (var cell in row.Elements().Where(e => e.Name == table + "table-cell" || e.Name == table + "covered-table-cell"))
                {
                    col += Repeat(cell, table + "number-columns-repeated");
                    if (cell.Descendants(text + "p").Any(p => !string.IsNullOrEmpty(p.Value)))
                    {
                        hasContent = true;
                        lastCol = Math.Max(lastCol, col);
                    }
                }
                var repeat = Repeat(row, table + "number-rows-repeated");
                if (!hasContent)
                {
                    repeat = Math.Min(repeat, 2000); // 尾端大量重複的空白列只需取到足夠填滿一頁
                    trailingRowHeight = height;
                }
                for (int i = 0; i < repeat; i++) rowHeights.Add(height);
                if (hasContent) lastRow = rowHeights.Count;
            }
            if (lastRow == 0 || lastCol == 0)
                throw new InvalidOperationException("ODS 工作表沒有資料，無法設定浮水印列印範圍");

            var colWidths = new List<double>();
            var trailingColWidth = defaultColumnWidthCm;
            foreach (var column in sheet.Descendants(table + "table-column"))
            {
                var width = Cm((string?)FindStyle(content, (string?)column.Attribute(table + "style-name"), "table-column")
                    ?.Element(style + "table-column-properties")?.Attribute(style + "column-width"), defaultColumnWidthCm);
                var repeat = Math.Min(Repeat(column, table + "number-columns-repeated"), 2000);
                for (int i = 0; i < repeat; i++) colWidths.Add(width);
                trailingColWidth = width;
            }

            // ---- 頁面可列印寬高（扣掉邊界與顯示中的頁首/頁尾；LibreOffice 的頁首 min-height 已含與內文的間距） ----
            double HeaderFooterCm(string kind)
            {
                var el = masterPage.Element(style + kind);
                if (el == null || (string?)el.Attribute(style + "display") == "false") return 0;
                var props = pageLayout.Element(style + kind + "-style")?.Element(style + "header-footer-properties");
                return Cm((string?)props?.Attribute(fo + "min-height"), 0);
            }
            var scaleText = (string?)pageProps.Attribute(style + "scale-to");
            var scale = scaleText != null && scaleText.EndsWith("%") &&
                double.TryParse(scaleText.TrimEnd('%'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pct) && pct > 0
                ? pct / 100 : 1;
            var printWidth = (Cm((string?)pageProps.Attribute(fo + "page-width"), 21)
                - Cm((string?)pageProps.Attribute(fo + "margin-left"), 2) - Cm((string?)pageProps.Attribute(fo + "margin-right"), 2)) / scale;
            var printHeight = (Cm((string?)pageProps.Attribute(fo + "page-height"), 29.7)
                - Cm((string?)pageProps.Attribute(fo + "margin-top"), 2) - Cm((string?)pageProps.Attribute(fo + "margin-bottom"), 2)
                - HeaderFooterCm("header") - HeaderFooterCm("footer")) / scale;

            // ---- 模擬 Calc 分頁：找出資料最後一欄/列所在頁面的最後一欄/列 ----
            static int FillToPageEnd(List<double> sizes, int lastUsed, double pageSize, double trailingSize)
            {
                double SizeAt(int i) => i < sizes.Count ? sizes[i] : trailingSize;
                var used = 0.0;
                var i = 0;
                for (; ; i++)
                {
                    var size = SizeAt(i);
                    if (used > 0 && used + size > pageSize + 1e-6)
                    {
                        if (i >= lastUsed) return i; // 第 i 項（0 起算）會換頁，所以最後一項是第 i 項（1 起算）
                        used = 0;
                    }
                    used += size;
                    if (i > lastUsed + 20000) return lastUsed; // 防呆：尺寸異常時不無限延伸
                }
            }
            var endCol = FillToPageEnd(colWidths, lastCol, printWidth, trailingColWidth);
            var endRow = FillToPageEnd(rowHeights, lastRow, printHeight, trailingRowHeight);

            var quotedName = System.Text.RegularExpressions.Regex.IsMatch(sheetName, "^[A-Za-z_][A-Za-z0-9_]*$")
                ? sheetName : "'" + sheetName.Replace("'", "''") + "'";
            sheet.SetAttributeValue(table + "print-ranges", $"{quotedName}.A1:{quotedName}.{ColumnName(endCol)}{endRow}");

            entries["content.xml"] = SaveXml(content);
            entries["styles.xml"] = SaveXml(styles);
            entries[picturePath] = pngBytes;

            var manifest = System.Text.Encoding.UTF8.GetString(entries["META-INF/manifest.xml"]);
            if (!manifest.Contains($"manifest:full-path=\"{picturePath}\""))
            {
                manifest = manifest.Replace("</manifest:manifest>",
                    $" <manifest:file-entry manifest:full-path=\"{picturePath}\" manifest:media-type=\"image/png\"/>\n</manifest:manifest>");
                entries["META-INF/manifest.xml"] = new System.Text.UTF8Encoding(false).GetBytes(manifest);
            }
        });

        private static TableBorders TableBorders() => new(
            new TopBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "auto" },
            new BottomBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "auto" },
            new LeftBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "auto" },
            new RightBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "auto" },
            new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "auto" },
            new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Space = 0, Color = "auto" });
    }
}