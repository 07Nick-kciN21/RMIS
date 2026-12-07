using System.Diagnostics;

namespace RMIS.Helpers
{
    /// <summary>
    /// 透過伺服器端安裝的 LibreOffice（headless 模式）將 xlsx/docx 轉成對應的 ODF 格式（ods/odt）。
    /// 每次呼叫使用獨立的暫存使用者設定檔（-env:UserInstallation），避免多個請求同時轉檔時互相鎖定。
    /// </summary>
    public static class OdfConversionHelper
    {
        private static readonly string[] DefaultSofficePaths =
        {
            @"C:\Program Files\LibreOffice\program\soffice.exe",
            @"C:\Program Files (x86)\LibreOffice\program\soffice.exe"
        };

        public static byte[] Convert(byte[] sourceBytes, string sourceExtension, string targetExtension, string? sofficePathOverride = null)
        {
            var sofficePath = ResolveSofficePath(sofficePathOverride);

            var workDir = Path.Combine(Path.GetTempPath(), "rmis_odf_" + Guid.NewGuid().ToString("N"));
            var profileDir = Path.Combine(workDir, "profile");
            // 輸出放在獨立資料夾：來源與目標副檔名相同時（例如 ods → ods 重新計算版面），才不會覆蓋來源檔
            var outDir = Path.Combine(workDir, "out");
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(outDir);

            try
            {
                var srcExt = sourceExtension.TrimStart('.');
                var dstExt = targetExtension.TrimStart('.');
                var sourcePath = Path.Combine(workDir, "source." + srcExt);
                File.WriteAllBytes(sourcePath, sourceBytes);

                var psi = new ProcessStartInfo
                {
                    FileName = sofficePath,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("--headless");
                psi.ArgumentList.Add("--norestore");
                psi.ArgumentList.Add($"-env:UserInstallation=file:///{profileDir.Replace('\\', '/')}");
                psi.ArgumentList.Add("--convert-to");
                psi.ArgumentList.Add(dstExt);
                psi.ArgumentList.Add("--outdir");
                psi.ArgumentList.Add(outDir);
                psi.ArgumentList.Add(sourcePath);

                using var process = Process.Start(psi)
                    ?? throw new InvalidOperationException("無法啟動 LibreOffice (soffice.exe)");

                var stderrTask = process.StandardError.ReadToEndAsync();
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(120_000))
                {
                    try { process.Kill(true); } catch { /* 進程可能已自行結束 */ }
                    throw new TimeoutException("LibreOffice 轉檔逾時");
                }

                var outputPath = Path.Combine(outDir, "source." + dstExt);
                if (!File.Exists(outputPath))
                {
                    var stderr = stderrTask.GetAwaiter().GetResult();
                    throw new InvalidOperationException($"LibreOffice 轉檔失敗（{srcExt} → {dstExt}）：{stderr}");
                }

                return File.ReadAllBytes(outputPath);
            }
            finally
            {
                try { Directory.Delete(workDir, true); } catch { /* 暫存目錄清理失敗不影響轉檔結果 */ }
            }
        }

        private static string ResolveSofficePath(string? overridePath)
        {
            if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
                return overridePath;

            var found = DefaultSofficePaths.FirstOrDefault(File.Exists);
            if (found != null)
                return found;

            throw new InvalidOperationException("找不到 LibreOffice（soffice.exe），請確認伺服器已安裝 LibreOffice，或設定 appsettings 的 LibreOffice:SofficePath");
        }
    }
}
