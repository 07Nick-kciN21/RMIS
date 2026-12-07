using System.IO.Compression;

namespace RMIS.Helpers
{
    /// <summary>
    /// 將主檔案（xlsx/docx）與其 ODF 對應格式（ods/odt）打包成單一 zip，供匯出功能一次下載兩種格式。
    /// </summary>
    public static class ExportZipHelper
    {
        public static byte[] PackWithOdf(string primaryFileName, byte[] primaryBytes, string odfExtension, byte[] odfBytes)
        {
            var odfFileName = Path.ChangeExtension(primaryFileName, odfExtension);

            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteEntry(zip, primaryFileName, primaryBytes);
                WriteEntry(zip, odfFileName, odfBytes);
            }
            return ms.ToArray();
        }

        private static void WriteEntry(ZipArchive zip, string entryName, byte[] content)
        {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using var stream = entry.Open();
            stream.Write(content, 0, content.Length);
        }
    }
}
