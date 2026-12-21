using System.Text.Json;

namespace iLearn.Models
{
    public class AppConfig
    {
        public string? UserName { get; set; }

        public bool IsRememberMeEnabled { get; set; } = false;
        public bool IsAutoLoginEnabled { get; set; } = false;

        public int MaxConcurrentDownloads { get; set; } = 3;
        public int ChunkCount { get; set; } = 8;
        public long SpeedLimitBytesPerSecond { get; set; } = 0;

        public string DownloadPath { get; set; } = GetDefaultDownloadPath();

        private readonly string? _filePath;

        public AppConfig()
        {
        }

        public AppConfig(string filePath)
        {
            _filePath = filePath;
            // The configured volume may be disconnected. Only touch it on explicit use.
            try
            {
                if (!File.Exists(filePath))
                    return;

                var config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(filePath))
                    ?? throw new JsonException();
                UserName = config.UserName;
                IsRememberMeEnabled = config.IsRememberMeEnabled;
                IsAutoLoginEnabled = config.IsAutoLoginEnabled;
                MaxConcurrentDownloads = Math.Clamp(config.MaxConcurrentDownloads, 1, 10);
                ChunkCount = Math.Clamp(config.ChunkCount, 1, 32);
                SpeedLimitBytesPerSecond = Math.Max(0, config.SpeedLimitBytesPerSecond);
                if (!string.IsNullOrWhiteSpace(config.DownloadPath))
                    DownloadPath = config.DownloadPath;
            }
            catch (JsonException)
            {
                BackupCorruptFile(filePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A locked or temporarily inaccessible config is not corrupt.
            }
        }

        public void Save()
        {
            if (_filePath is null)
                return;

            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            var tempPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, _filePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
        }

        public void SaveDownloadPath(string fullPath, bool resetSettings = false)
        {
            var updated = (AppConfig)MemberwiseClone();
            updated.DownloadPath = fullPath;
            if (resetSettings)
            {
                var defaults = new AppConfig();
                updated.MaxConcurrentDownloads = defaults.MaxConcurrentDownloads;
                updated.ChunkCount = defaults.ChunkCount;
                updated.SpeedLimitBytesPerSecond = defaults.SpeedLimitBytesPerSecond;
            }

            // Publish the new settings only after a successful atomic replacement.
            updated.Save();
            DownloadPath = updated.DownloadPath;
            MaxConcurrentDownloads = updated.MaxConcurrentDownloads;
            ChunkCount = updated.ChunkCount;
            SpeedLimitBytesPerSecond = updated.SpeedLimitBytesPerSecond;
        }

        private static void BackupCorruptFile(string filePath)
        {
            try
            {
                var backupPath = filePath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".json";
                File.Move(filePath, backupPath);
            }
            catch (Exception)
            {
                // A broken config must not prevent the application from starting.
            }
        }

        public static string GetDefaultDownloadPath()
        {
            var parent = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (string.IsNullOrEmpty(parent))
                parent = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.GetFullPath(Path.Combine(parent, "iLearnVideo"));
        }
    }
}
