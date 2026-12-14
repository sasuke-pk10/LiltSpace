using System.Text;

namespace LiltSpace.App;

/// <summary>スレッドセーフな UTF-8 タイムスタンプ付きファイルログ（1MB 自動ローテーション）。</summary>
public sealed class FileLog
{
    private const long MaxBytes = 1024 * 1024;
    private readonly string _path;
    private readonly object _lock = new();

    public FileLog(string path)
    {
        _path = path;
    }

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");

    private void Write(string level, string message)
    {
        lock (_lock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                if (File.Exists(_path) && new FileInfo(_path).Length >= MaxBytes)
                {
                    var bak = _path + ".bak";
                    File.Move(_path, bak, overwrite: true);
                }

                var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}{Environment.NewLine}";
                File.AppendAllText(_path, line, Encoding.UTF8);
            }
            catch
            {
                // ログ書込失敗でアプリを止めない
            }
        }
    }
}
