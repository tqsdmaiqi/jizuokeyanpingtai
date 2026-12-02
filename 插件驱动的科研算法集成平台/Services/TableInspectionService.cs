using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;
using 插件驱动的科研算法集成平台.Infrastructure;

namespace 插件驱动的科研算法集成平台.Services;

public sealed record TableInfo(string Format, IReadOnlyList<string> Columns, int RowCount);

public sealed class TableInspectionService
{
    public async Task<TableInfo> InspectAsync(string path, string pythonPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("数据文件不存在。", path);
        cancellationToken.ThrowIfCancellationRequested();

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".csv" => InspectCsv(path),
            ".xlsx" or ".xls" => await InspectWithPythonAsync(path, pythonPath, cancellationToken),
            _ => throw new NotSupportedException($"暂不支持的文件格式：{Path.GetExtension(path)}")
        };
    }

    private static TableInfo InspectCsv(string path)
    {
        var delimiter = DetectDelimiter(path);
        using var parser = new TextFieldParser(path, Encoding.UTF8, true)
        {
            TextFieldType = FieldType.Delimited,
            HasFieldsEnclosedInQuotes = true,
            TrimWhiteSpace = true
        };
        parser.SetDelimiters(delimiter.ToString());

        if (parser.EndOfData) throw new InvalidDataException("CSV 文件为空。");
        string[]? rawHeaders;
        try
        {
            rawHeaders = parser.ReadFields();
        }
        catch (MalformedLineException ex)
        {
            throw new InvalidDataException($"CSV 表头无法解析：{ex.Message}");
        }
        if (rawHeaders is null || rawHeaders.Length == 0) throw new InvalidDataException("CSV 缺少表头。");

        var columns = NormalizeHeaders(rawHeaders);
        var rowCount = 0;
        while (!parser.EndOfData)
        {
            try
            {
                var fields = parser.ReadFields();
                if (fields is null) continue;
                if (fields.Length == 1 && string.IsNullOrWhiteSpace(fields[0])) continue;
                rowCount++;
            }
            catch (MalformedLineException ex)
            {
                throw new InvalidDataException($"CSV 第 {ex.LineNumber} 行无法解析：{ex.Message}");
            }
        }

        if (rowCount == 0) throw new InvalidDataException("CSV 没有数据行。");
        return new TableInfo("CSV", columns, rowCount);
    }

    private static char DetectDelimiter(string path)
    {
        using var reader = new StreamReader(path, Encoding.UTF8, true);
        var line = reader.ReadLine();
        if (line is null) return ',';
        var candidates = new[] { ',', '\t', ';' };
        return candidates.OrderByDescending(c => line.Count(ch => ch == c)).First();
    }

    private static IReadOnlyList<string> NormalizeHeaders(IEnumerable<string> rawHeaders)
    {
        var columns = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in rawHeaders)
        {
            var name = (raw ?? "").Trim().TrimStart('\uFEFF');
            if (name.Length == 0) name = $"字段{columns.Count + 1}";
            if (!seen.Add(name))
                throw new InvalidDataException($"存在重复列名：{name}。请先修正数据表头。");
            columns.Add(name);
        }
        return columns;
    }

    private static async Task<TableInfo> InspectWithPythonAsync(string path, string pythonPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(pythonPath)) throw new FileNotFoundException("Python 解释器不存在。", pythonPath);
        if (!File.Exists(AppPaths.TableInspectorScript))
            throw new FileNotFoundException($"缺少检查脚本：{AppPaths.TableInspectorScript}");

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = pythonPath,
                WorkingDirectory = AppPaths.Root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };
        process.StartInfo.ArgumentList.Add("-u");
        process.StartInfo.ArgumentList.Add(AppPaths.TableInspectorScript);
        process.StartInfo.ArgumentList.Add(path);
        process.StartInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        process.StartInfo.Environment["PYTHONUTF8"] = "1";

        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // 终止整棵进程树并等待真正退出，避免 using 释放句柄时子进程还在跑。
            PythonProcessCleanup.CloseInput(process);
            await PythonProcessCleanup.KillTreeAndWaitAsync(process, 5000);
            throw new TimeoutException("读取 Excel 超时。");
        }

        var stdout = (await outputTask).Trim();
        var stderr = (await errorTask).Trim();
        if (process.ExitCode != 0)
            throw new InvalidDataException($"Excel 检查失败：{stderr}");

        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var jsonLine = lines.LastOrDefault();
        if (jsonLine is null) throw new InvalidDataException("Excel 检查没有返回数据。");

        using var document = JsonDocument.Parse(jsonLine);
        var root = document.RootElement;
        var columns = root.GetProperty("columns").EnumerateArray().Select(x => x.GetString() ?? "").ToList();
        var rowCount = root.GetProperty("rowCount").GetInt32();
        if (columns.Count == 0 || rowCount <= 0) throw new InvalidDataException("Excel 文件没有有效数据。");
        return new TableInfo(Path.GetExtension(path).TrimStart('.').ToUpperInvariant(), columns, rowCount);
    }
}
