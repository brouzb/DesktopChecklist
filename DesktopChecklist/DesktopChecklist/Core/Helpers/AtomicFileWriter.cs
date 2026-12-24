using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopChecklist.Core.Helpers
{
    public static class AtomicFileWriter
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private const int MaxRetries = 5;
        private const int RetryDelayMs = 80;

        public static void WriteText(string targetPath, string content, bool keepBackup = true)
        {
            if (string.IsNullOrWhiteSpace(targetPath))
                throw new ArgumentException("Target path is empty.", nameof(targetPath));

            string dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            byte[] payload = Utf8NoBom.GetBytes(content ?? string.Empty);
            string tempPath = targetPath + ".tmp";

            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 16384, FileOptions.SequentialScan))
                {
                    fs.Write(payload, 0, payload.Length);
                    fs.Flush(flushToDisk: true);
                }

                if (keepBackup && File.Exists(targetPath))
                {
                    try
                    {
                        var info = new FileInfo(targetPath);
                        if (info.Length > 2)
                            File.Copy(targetPath, targetPath + ".bak", overwrite: true);
                    }
                    catch { }
                }

                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        DesktopChecklist.Core.Helpers.Compat.MoveOverwrite(tempPath, targetPath);
                        return;
                    }
                    catch (Exception ex) when (attempt < MaxRetries && (ex is IOException || ex is UnauthorizedAccessException))
                    {
                        Thread.Sleep(RetryDelayMs);
                    }
                }
            }
            catch
            {
                TryDelete(tempPath);
                throw;
            }
        }

        public static Task WriteTextAsync(string targetPath, string content, bool keepBackup = true) =>
            Task.Run(() => WriteText(targetPath, content, keepBackup));

        public static string ReadTextWithBackupFallback(string targetPath, Func<string, bool> validator = null)
        {
            foreach (string candidate in new[] { targetPath, targetPath + ".bak" })
            {
                try
                {
                    if (!File.Exists(candidate)) continue;
                    string text = File.ReadAllText(candidate, Encoding.UTF8);
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    if (validator != null && !validator(text)) continue;
                    return text;
                }
                catch { }
            }
            return null;
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}