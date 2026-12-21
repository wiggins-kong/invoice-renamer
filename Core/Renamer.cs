using System.Text.RegularExpressions;

namespace Invoices;

public record RenameResult(string Source, string? Target, string Message);

public class Renamer(string directory)
{
    record Move(string Old, string New);
    record Batch(string Ts, List<Move> Items);
    readonly string log = Path.Combine(directory, "undo_log.json");

    public static string Sanitize(string name) => Regex.Replace(Regex.Replace(name, @"[\\/:*?""<>|\x00-\x1f]", "_"), @"\s+", " ").Trim(' ', '.');

    FileStream Lock()
    {
        Directory.CreateDirectory(directory);
        return File.Open(log + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    public List<RenameResult> Apply(IEnumerable<(string Source, string Name)> files, bool skip)
    {
        using var guard = Lock();
        var history = Storage.Read<List<Batch>>(log);
        var batch = new Batch(DateTime.Now.ToString("s"), []);
        history.Add(batch);
        List<RenameResult> results = [];
        foreach (var (source, name) in files)
        {
            var stem = Sanitize(name);
            var ext = Path.GetExtension(source);
            if (!Path.IsPathFullyQualified(source) || !ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) || !File.Exists(source) || stem == "" ||
                Regex.IsMatch(stem, @"^(CON|AUX|PRN|NUL|COM\d|LPT\d)(\.|$)", RegexOptions.IgnoreCase))
            {
                results.Add(new(source, null, "文件不存在或名称无效"));
                continue;
            }
            for (int n = 0; ; n++)
            {
                var target = Path.Combine(Path.GetDirectoryName(source)!, stem + (n == 0 ? "" : $"_{n}") + ext);
                if (source.Equals(target, StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(new(source, null, "名称已符合"));
                    break;
                }
                if (Path.Exists(target))
                {
                    if (!skip) continue;
                    results.Add(new(source, null, "名称冲突，已跳过"));
                    break;
                }
                batch.Items.Add(new(source, target));
                // Persist the reverse move before changing the file. File.Move itself forbids overwrites.
                Storage.Write(log, history);
                try
                {
                    File.Move(source, target);
                    results.Add(new(source, target, "已重命名"));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    batch.Items.RemoveAt(batch.Items.Count - 1);
                    Storage.Write(log, batch.Items.Count == 0 ? history[..^1] : history);
                    if (!skip && e is IOException && (e.HResult & 0xffff) is 80 or 183) continue;
                    results.Add(new(source, null, e.Message));
                }
                break;
            }
        }
        return results;
    }

    public List<RenameResult> Undo()
    {
        using var guard = Lock();
        var history = Storage.Read<List<Batch>>(log);
        if (history.Count == 0) return [];
        var items = history[^1].Items;
        List<RenameResult> results = [];
        for (int i = items.Count - 1; i >= 0; i--)
        {
            var (target, source) = items[i];
            try
            {
                if (!Path.IsPathFullyQualified(source) || !Path.IsPathFullyQualified(target) ||
                    !source.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) || !target.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(Path.GetDirectoryName(source), Path.GetDirectoryName(target), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("撤销路径不符合原地重命名规则");
                File.Move(source, target);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                results.Add(new(source, null, e.Message));
                continue;
            }
            items.RemoveAt(i);
            if (items.Count == 0) history.RemoveAt(history.Count - 1);
            Storage.Write(log, history);
            results.Add(new(source, target, "已撤销"));
        }
        return results;
    }
}
