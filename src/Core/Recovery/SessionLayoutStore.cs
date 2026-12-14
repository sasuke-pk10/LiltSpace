using System.Text.Json;
using LiltSpace.Core.Serialization;

namespace LiltSpace.Core.Recovery;

/// <summary>
/// アプリ終了・更新再起動時に直前のスペース構成（モニター別スペース数・アクティブ番号・所属ウィンドウ）を保存し、
/// 同一 Windows セッション内での再起動時に自動復元するためのストア。
/// </summary>
public sealed class SessionLayoutStore(string path)
{
    public string FilePath => path;

    public bool Save(SessionLayoutDto layout)
    {
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(fs, layout, CoreJsonContext.Default.SessionLayoutDto);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch { }
            return false;
        }
    }

    public SessionLayoutDto? Load(int expectedSessionId, string? expectedLogonLuid = null)
    {
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            var raw = File.ReadAllText(path);
            var dto = JsonSerializer.Deserialize(raw, CoreJsonContext.Default.SessionLayoutDto);
            if (dto is null || dto.SessionId != expectedSessionId || dto.Monitors.Count == 0)
            {
                return null;
            }
            if (!string.IsNullOrEmpty(expectedLogonLuid))
            {
                if (string.IsNullOrEmpty(dto.LogonLuid) || !string.Equals(dto.LogonLuid, expectedLogonLuid, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }
            return dto;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
