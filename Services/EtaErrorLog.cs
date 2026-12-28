using System;
using System.IO;

namespace SubmitServ.Services
{
    /// <summary>Full text of ETA's error answers; the window keeps only the last lines, shortened.</summary>
    public static class EtaErrorLog
    {
        private const long MaxBytes = 10_000_000;
        private static readonly object FileLock = new object();

        public static string FilePath { get; set; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SubmitServ", "eta_errors.log");

        /// <summary>Never throws: a log problem must not disturb a submission.</summary>
        public static void Write(string title, string body)
        {
            try
            {
                lock (FileLock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                    if (File.Exists(FilePath) && new FileInfo(FilePath).Length > MaxBytes)
                        File.Move(FilePath, FilePath + ".old", overwrite: true);
                    File.AppendAllText(FilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {title}{Environment.NewLine}{body}{Environment.NewLine}{Environment.NewLine}");
                }
            }
            catch (Exception ex) { Console.WriteLine($"Could not write {FilePath}: {ex.Message}"); }
        }
    }
}
