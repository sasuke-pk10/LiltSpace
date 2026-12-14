using System.Text.Json;
using LiltSpace.Core.Serialization;
using LiltSpace.Core.Spaces;

namespace LiltSpace.Core.Recovery;

public enum JournalStatus
{
    Ok,
    Corrupted,
    Unreadable,
}

public sealed record JournalReadResult(
    JournalStatus Status,
    IReadOnlyList<WindowRef> Windows,
    string? PreservedPath = null,
    int InvalidEntries = 0);

/// <summary>
/// 隠しているウィンドウの先書き復元ジャーナル。
/// 一時ファイルへ fsync 付きで書いてから File.Move で原子置換するため途中で落ちても壊れない。
/// Python v1.4.1（{"Version": 1, "Windows": [...]}）および C# v1.2.0（{"windows": [...]}）と相互運用可能。
/// </summary>
public sealed class RecoveryJournal(string path)
{
    public const int CurrentVersion = 1;

    public string FilePath => path;

    public void Write(IEnumerable<WindowRef> windows)
    {
        var list = windows.Distinct().ToList();
        if (list.Count == 0)
        {
            Clear();
            return;
        }

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var payload = new JournalPayloadDto
        {
            Version = CurrentVersion,
            Windows = list.Select(WindowRefDto.FromRef).ToList(),
        };

        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(fs, payload, CoreJsonContext.Default.JournalPayloadDto);
                fs.Flush(flushToDisk: true);
            }
            Exception? moveErr = null;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    File.Move(tmp, path, overwrite: true);
                    moveErr = null;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    moveErr = ex;
                    Thread.Sleep(25 * (attempt + 1));
                }
            }
            if (moveErr is not null)
            {
                throw moveErr;
            }
        }
        catch
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch { }
            throw;
        }
    }

    public void Clear()
    {
        // 残存一時ファイルも掃除する
        foreach (var stale in new[] { $"{path}.{Environment.ProcessId}.tmp", $"{path}.tmp" })
        {
            try
            {
                if (File.Exists(stale))
                {
                    File.Delete(stale);
                }
            }
            catch { }
        }

        if (!File.Exists(path))
        {
            return;
        }
        IOException? lastEx = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (IOException ex)
            {
                lastEx = ex;
                Thread.Sleep(40);
            }
        }
        throw lastEx!;
    }

    public JournalReadResult Read()
    {
        if (!File.Exists(path))
        {
            return new JournalReadResult(JournalStatus.Ok, []);
        }

        string raw = "";
        Exception? ioErr = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                raw = File.ReadAllText(path);
                ioErr = null;
                break;
            }
            catch (FileNotFoundException)
            {
                return new JournalReadResult(JournalStatus.Ok, []);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ioErr = ex;
                Thread.Sleep(40);
            }
        }
        if (ioErr is not null)
        {
            return new JournalReadResult(JournalStatus.Unreadable, []);
        }

        try
        {
            var payload = JsonSerializer.Deserialize(raw, CoreJsonContext.Default.JournalPayloadDto);
            if (payload is null || payload.Windows is null)
            {
                return PreserveCorrupted();
            }
            // Version が明示されている場合は 1 のみ受理（省略された v1.2.0 形式も後方互換として受理）
            if (payload.Version.HasValue && payload.Version.Value != CurrentVersion)
            {
                return PreserveCorrupted();
            }
            var refs = new List<WindowRef>(payload.Windows.Count);
            var seen = new HashSet<WindowRef>();
            var invalid = 0;
            foreach (var w in payload.Windows)
            {
                if (w is null || w.Handle == 0 || w.ProcessId <= 0)
                {
                    invalid++;
                    continue;
                }
                var r = w.ToRef();
                if (seen.Add(r))
                {
                    refs.Add(r);
                }
            }
            return new JournalReadResult(JournalStatus.Ok, refs, null, invalid);
        }
        catch (JsonException)
        {
            return PreserveCorrupted();
        }
    }

    private JournalReadResult PreserveCorrupted()
    {
        var dir = Path.GetDirectoryName(path) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(path);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var candidate = Path.Combine(dir, $"{stem}.corrupt-{stamp}.json");
        var suffix = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(dir, $"{stem}.corrupt-{stamp}-{suffix}.json");
            suffix++;
        }
        try
        {
            File.Move(path, candidate);
            return new JournalReadResult(JournalStatus.Corrupted, [], candidate);
        }
        catch (IOException)
        {
            return new JournalReadResult(JournalStatus.Corrupted, [], path);
        }
        catch (UnauthorizedAccessException)
        {
            return new JournalReadResult(JournalStatus.Corrupted, [], path);
        }
    }
}
