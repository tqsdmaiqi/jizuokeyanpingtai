using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using 插件驱动的科研算法集成平台.Infrastructure;
using 插件驱动的科研算法集成平台.Models;
namespace 插件驱动的科研算法集成平台.Services;

/// <summary>可导出格式。用位标记，因为同一个结果项可能同时支持多种格式。</summary>
[Flags]
public enum ExportFormat
{
    None = 0,
    Csv = 1,
    Xlsx = 2,
    Png = 4,
    Svg = 8,
    Json = 16
}

/// <summary>
/// 一次运行中可被单独导出的一个结果项。
/// 表格型结果带内存行列；文件型结果只带源文件路径。
/// </summary>
public sealed class ExportItem
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public string Kind { get; init; } = "";
    public ExportFormat Formats { get; init; } = ExportFormat.None;
    public List<string> Columns { get; init; } = new();
    public List<List<string>> Rows { get; init; } = new();
    public JsonNode? Payload { get; init; }

    public bool Supports(ExportFormat format) => (Formats & format) == format && format != ExportFormat.None;
}

public sealed record ExportRequest(ExportItem Item, ExportFormat Format);

public sealed class ExportOutcome
{
    public List<string> Files { get; } = new();
    public List<string> Errors { get; } = new();

    public bool IsSuccess => Errors.Count == 0;
}

/// <summary>
/// 多格式结果导出。只读原运行目录，所有产物写入用户指定的输出目录，
/// 同名文件自动追加序号，绝不覆盖已有文件、绝不改动正式运行结果。
/// </summary>
public sealed class ResultExportService
{
    public static string FormatLabel(ExportFormat format) => format switch
    {
        ExportFormat.Csv => "CSV",
        ExportFormat.Xlsx => "Excel（XLSX）",
        ExportFormat.Png => "PNG 图片",
        ExportFormat.Svg => "SVG 矢量图",
        ExportFormat.Json => "JSON 记录",
        _ => format.ToString()
    };

    public static string Extension(ExportFormat format) => format switch
    {
        ExportFormat.Csv => ".csv",
        ExportFormat.Xlsx => ".xlsx",
        ExportFormat.Png => ".png",
        ExportFormat.Svg => ".svg",
        ExportFormat.Json => ".json",
        _ => ".dat"
    };

    /// <summary>枚举本次运行所有可导出的结果项。</summary>
    public IReadOnlyList<ExportItem> Discover(PluginRunResult result, RunContext context)
    {
        var items = new List<ExportItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1) 统一结果清单里的结构化结果。
        foreach (var entry in result.Results)
        {
            switch (entry.Type)
            {
                case "table" when entry.Columns.Count > 0:
                    {
                        var formats = ExportFormat.Csv | ExportFormat.Xlsx;
                        if (TryPickNumericColumns(entry.Columns, entry.Rows, out _, out _, out _, out _))
                            formats |= ExportFormat.Svg;
                        var key = "table:" + entry.Title;
                        if (!seen.Add(key)) break;
                        items.Add(new ExportItem
                        {
                            Id = key,
                            Title = string.IsNullOrWhiteSpace(entry.Title) ? "结果表" : entry.Title,
                            Detail = $"{entry.Rows.Count:N0} 行 × {entry.Columns.Count:N0} 列",
                            Kind = "table",
                            Formats = formats,
                            Columns = entry.Columns,
                            Rows = entry.Rows
                        });
                        break;
                    }
                case "image":
                case "plot":
                    {
                        if (string.IsNullOrWhiteSpace(entry.Path) || !File.Exists(entry.Path)) break;
                        var key = "image:" + entry.Path;
                        if (!seen.Add(key)) break;
                        items.Add(new ExportItem
                        {
                            Id = key,
                            Title = string.IsNullOrWhiteSpace(entry.Title) ? Path.GetFileName(entry.Path) : entry.Title,
                            Detail = "图片文件",
                            Kind = "image",
                            SourcePath = entry.Path,
                            Formats = ExportFormat.Png
                        });
                        break;
                    }
            }
        }

        // 2) 运行目录里的实际产物文件（CSV / 图片 / JSON）。
        foreach (var artifact in result.Artifacts)
        {
            var path = artifact.Path;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (!seen.Add("file:" + path)) continue;

            if (ext is ".csv" or ".tsv")
            {
                var formats = ExportFormat.Csv | ExportFormat.Xlsx;
                if (TryProbeCsvNumeric(path, out _, out _)) formats |= ExportFormat.Svg;
                items.Add(new ExportItem
                {
                    Id = "file:" + path,
                    Title = artifact.Name,
                    Detail = "CSV 结果表",
                    Kind = "csv",
                    SourcePath = path,
                    Formats = formats
                });
            }
            else if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tif" or ".tiff")
            {
                items.Add(new ExportItem
                {
                    Id = "file:" + path,
                    Title = artifact.Name,
                    Detail = "图片文件",
                    Kind = "image",
                    SourcePath = path,
                    Formats = ExportFormat.Png
                });
            }
            else if (ext == ".json")
            {
                items.Add(new ExportItem
                {
                    Id = "file:" + path,
                    Title = artifact.Name,
                    Detail = "JSON 记录",
                    Kind = "json",
                    SourcePath = path,
                    Formats = ExportFormat.Json
                });
            }
        }

        // 3) 完整运行记录。
        if (File.Exists(context.ResultPath))
        {
            items.Add(new ExportItem
            {
                Id = "record:" + context.ResultPath,
                Title = $"{context.RunId} 运行记录",
                Detail = "含状态、指标、参数快照与输入指纹",
                Kind = "json",
                SourcePath = context.ResultPath,
                Formats = ExportFormat.Json
            });
        }

        return items;
    }

    /// <summary>
    /// 执行批量导出。每个请求单独处理，单个失败不影响其他项，全部结果汇总返回。
    /// </summary>
    public async Task<ExportOutcome> ExportAsync(
        IReadOnlyList<ExportRequest> requests,
        string outputDirectory,
        string? pythonPath,
        CancellationToken cancellationToken = default)
    {
        var outcome = new ExportOutcome();
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            outcome.Errors.Add("未指定导出目录。");
            return outcome;
        }

        Directory.CreateDirectory(outputDirectory);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var baseName = SuggestedName(request.Item);
                var target = UniquePath(outputDirectory, baseName, Extension(request.Format), used);
                await WriteAsync(request.Item, request.Format, target, pythonPath, cancellationToken);
                outcome.Files.Add(target);
            }
            catch (Exception ex)
            {
                outcome.Errors.Add($"{request.Item.Title} → {FormatLabel(request.Format)}：{ex.Message}");
            }
        }
        return outcome;
    }

    /// <summary>把单个结果导出到用户指定的完整路径（用户在保存对话框里已确认覆盖）。</summary>
    public async Task ExportSingleAsync(
        ExportItem item,
        ExportFormat format,
        string targetPath,
        string? pythonPath,
        CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        await WriteAsync(item, format, targetPath, pythonPath, cancellationToken);
    }

    /// <summary>默认文件名（不含扩展名）：标题优先，其次源文件名。</summary>
    public static string SuggestedName(ExportItem item)
    {
        var name = SafeName(string.IsNullOrWhiteSpace(item.Title)
            ? Path.GetFileNameWithoutExtension(item.SourcePath)
            : item.Title);
        return string.IsNullOrWhiteSpace(name) ? "result" : name;
    }

    private static async Task WriteAsync(
        ExportItem item,
        ExportFormat format,
        string target,
        string? pythonPath,
        CancellationToken cancellationToken)
    {
        switch (format)
        {
            case ExportFormat.Csv:
                await ExportCsvAsync(item, target, cancellationToken);
                break;
            case ExportFormat.Xlsx:
                await ExportXlsxAsync(item, target, pythonPath, cancellationToken);
                break;
            case ExportFormat.Png:
                CopyFile(item.SourcePath, target);
                break;
            case ExportFormat.Svg:
                ExportSvg(item, target);
                break;
            case ExportFormat.Json:
                if (!string.IsNullOrWhiteSpace(item.SourcePath) && File.Exists(item.SourcePath))
                    CopyFile(item.SourcePath, target);
                else if (item.Payload is not null)
                    File.WriteAllText(target, item.Payload.ToJsonString(
                        new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), Utf8NoBom);
                else
                    throw new InvalidOperationException("该结果没有可导出的 JSON 内容。");
                break;
            default:
                throw new NotSupportedException($"不支持的导出格式：{format}");
        }
    }

    // ---------- 各格式实现 ----------

    private static async Task ExportCsvAsync(ExportItem item, string target, CancellationToken cancellationToken)
    {
        if (item.Rows.Count > 0 && item.Columns.Count > 0)
        {
            await File.WriteAllTextAsync(target, BuildCsv(item.Columns, item.Rows), Utf8NoBom, cancellationToken);
            return;
        }
        if (!string.IsNullOrWhiteSpace(item.SourcePath) && File.Exists(item.SourcePath))
        {
            var ext = Path.GetExtension(item.SourcePath).ToLowerInvariant();
            if (ext is ".csv" or ".tsv")
            {
                CopyFile(item.SourcePath, target);
                return;
            }
        }
        throw new InvalidOperationException("没有可写入 CSV 的表格数据。");
    }

    /// <summary>
    /// XLSX 通过一次性 Python 脚本生成（复用现有环境里的 pandas + openpyxl），
    /// 不在 C# 侧引入额外的大型表格依赖。
    /// </summary>
    private static async Task ExportXlsxAsync(ExportItem item, string target, string? pythonPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pythonPath) || !File.Exists(pythonPath))
            throw new InvalidOperationException("未配置可用的 Python 解释器，无法生成 XLSX。");
        if (!File.Exists(AppPaths.ExportXlsxScript))
            throw new FileNotFoundException($"缺少导出脚本：{AppPaths.ExportXlsxScript}");

        string? temp = null;
        string source;
        if (item.Rows.Count > 0 && item.Columns.Count > 0)
        {
            temp = Path.Combine(AppPaths.Temp, $"export-{Guid.NewGuid():N}.csv");
            Directory.CreateDirectory(AppPaths.Temp);
            await File.WriteAllTextAsync(temp, BuildCsv(item.Columns, item.Rows), Utf8NoBom, cancellationToken);
            source = temp;
        }
        else if (!string.IsNullOrWhiteSpace(item.SourcePath) && File.Exists(item.SourcePath))
        {
            source = item.SourcePath;
        }
        else
        {
            throw new InvalidOperationException("没有可写入 XLSX 的表格数据。");
        }

        try
        {
            var stdout = await RunPythonAsync(pythonPath, new[]
            {
                AppPaths.ExportXlsxScript,
                "--input", source,
                "--output", target
            }, cancellationToken);

            if (!File.Exists(target))
                throw new InvalidOperationException($"XLSX 生成失败：{stdout}");
        }
        finally
        {
            if (temp is not null)
            {
                try { File.Delete(temp); } catch { }
            }
        }
    }

    /// <summary>
    /// SVG 由数值列直接生成散点矢量图：取前两个数值列作坐标，第三个数值列作着色值。
    /// 这是真实重建的矢量内容，不是把位图塞进 SVG 容器。
    /// </summary>
    private static void ExportSvg(ExportItem item, string target)
    {
        List<(double X, double Y, double? Value)> points;
        string xName, yName, valueName;
        if (item.Rows.Count > 0 && item.Columns.Count > 0)
        {
            if (!TryPickNumericColumns(item.Columns, item.Rows, out xName, out yName, out valueName, out points))
                throw new InvalidOperationException("该结果表没有至少两列数值，无法生成 SVG。");
        }
        else if (!string.IsNullOrWhiteSpace(item.SourcePath) && File.Exists(item.SourcePath))
        {
            var table = ReadDelimited(item.SourcePath);
            if (!TryPickNumericColumns(table.Columns, table.Rows, out xName, out yName, out valueName, out points))
                throw new InvalidOperationException("该 CSV 没有至少两列数值，无法生成 SVG。");
        }
        else
        {
            throw new InvalidOperationException("没有可生成 SVG 的数据。");
        }

        if (points.Count == 0) throw new InvalidOperationException("没有有效数值点，无法生成 SVG。");

        var minX = points.Min(p => p.X); var maxX = points.Max(p => p.X);
        var minY = points.Min(p => p.Y); var maxY = points.Max(p => p.Y);
        if (Math.Abs(maxX - minX) < 1e-12) { maxX = minX + 1; }
        if (Math.Abs(maxY - minY) < 1e-12) { maxY = minY + 1; }
        var hasValue = valueName.Length > 0 && points.Any(p => p.Value.HasValue);
        var minV = hasValue ? points.Where(p => p.Value.HasValue).Min(p => p.Value!.Value) : 0;
        var maxV = hasValue ? points.Where(p => p.Value.HasValue).Max(p => p.Value!.Value) : 1;
        if (Math.Abs(maxV - minV) < 1e-12) maxV = minV + 1;

        const int width = 900, height = 640, pad = 64;
        var builder = new StringBuilder();
        builder.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        builder.AppendLine($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"{height}\" viewBox=\"0 0 {width} {height}\">");
        builder.AppendLine("  <rect width=\"100%\" height=\"100%\" fill=\"#FFFFFF\"/>");
        builder.AppendLine($"  <text x=\"{pad}\" y=\"26\" font-family=\"Segoe UI, Microsoft YaHei, sans-serif\" font-size=\"15\" fill=\"#0F172A\">{Escape(item.Title)}</text>");
        builder.AppendLine($"  <rect x=\"{pad}\" y=\"{pad}\" width=\"{width - pad * 2}\" height=\"{height - pad * 2}\" fill=\"none\" stroke=\"#CBD5E1\" stroke-width=\"1\"/>");
        builder.AppendLine($"  <text x=\"{width / 2}\" y=\"{height - 18}\" text-anchor=\"middle\" font-family=\"Segoe UI, Microsoft YaHei, sans-serif\" font-size=\"12\" fill=\"#475569\">{Escape(xName)}</text>");
        builder.AppendLine($"  <text x=\"18\" y=\"{height / 2}\" text-anchor=\"middle\" transform=\"rotate(-90 18 {height / 2})\" font-family=\"Segoe UI, Microsoft YaHei, sans-serif\" font-size=\"12\" fill=\"#475569\">{Escape(yName)}</text>");

        foreach (var point in points)
        {
            var px = pad + (point.X - minX) / (maxX - minX) * (width - pad * 2);
            var py = height - pad - (point.Y - minY) / (maxY - minY) * (height - pad * 2);
            var color = hasValue && point.Value.HasValue
                ? ColorScale((point.Value.Value - minV) / (maxV - minV))
                : "#0866EA";
            builder.AppendLine($"  <circle cx=\"{px.ToString("0.##", CultureInfo.InvariantCulture)}\" cy=\"{py.ToString("0.##", CultureInfo.InvariantCulture)}\" r=\"2.6\" fill=\"{color}\" fill-opacity=\"0.85\"/>");
        }

        builder.AppendLine($"  <text x=\"{pad}\" y=\"{pad - 10}\" font-family=\"Segoe UI, Microsoft YaHei, sans-serif\" font-size=\"11\" fill=\"#475569\">X 范围 {minX:G4} ~ {maxX:G4}　Y 范围 {minY:G4} ~ {maxY:G4}　点数 {points.Count:N0}</text>");
        if (hasValue)
        {
            builder.AppendLine($"  <text x=\"{width - pad}\" y=\"{pad - 10}\" text-anchor=\"end\" font-family=\"Segoe UI, Microsoft YaHei, sans-serif\" font-size=\"11\" fill=\"#475569\">着色：{Escape(valueName)} {minV:G4} ~ {maxV:G4}</text>");
        }
        builder.AppendLine("</svg>");
        File.WriteAllText(target, builder.ToString(), Utf8NoBom);
    }

    private static string ColorScale(double t)
    {
        t = Math.Clamp(t, 0, 1);
        var r = (int)Math.Round(33 + t * (220 - 33));
        var g = (int)Math.Round(102 - t * (102 - 38));
        var b = (int)Math.Round(234 - t * (234 - 38));
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    // ---------- 解析辅助 ----------

    private sealed record DelimitedTable(List<string> Columns, List<List<string>> Rows);

    private static DelimitedTable ReadDelimited(string path)
    {
        var text = File.ReadAllText(path, DetectEncoding(path));
        var lines = text.Split('\n').Select(x => x.TrimEnd('\r')).Where(x => x.Length > 0).ToList();
        if (lines.Count == 0) return new DelimitedTable(new List<string>(), new List<List<string>>());
        var delimiter = Path.GetExtension(path).Equals(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : DetectDelimiter(lines[0]);
        var columns = SplitLine(lines[0], delimiter).Select(x => x.Trim().TrimStart('\uFEFF')).ToList();
        var rows = new List<List<string>>();
        for (var i = 1; i < lines.Count; i++) rows.Add(SplitLine(lines[i], delimiter));
        return new DelimitedTable(columns, rows);
    }

    private static char DetectDelimiter(string header)
    {
        var candidates = new[] { ',', '\t', ';' };
        return candidates.OrderByDescending(c => header.Count(ch => ch == c)).First();
    }

    private static List<string> SplitLine(string line, char delimiter)
    {
        var cells = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quoted)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                    else quoted = false;
                }
                else current.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == delimiter) { cells.Add(current.ToString()); current.Clear(); }
            else current.Append(ch);
        }
        cells.Add(current.ToString());
        return cells;
    }

    private static bool TryProbeCsvNumeric(string path, out string xName, out string yName)
    {
        xName = ""; yName = "";
        try
        {
            var table = ReadDelimited(path);
            return TryPickNumericColumns(table.Columns, table.Rows, out xName, out yName, out _, out _);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryPickNumericColumns(
        IReadOnlyList<string> columns,
        IReadOnlyList<List<string>> rows,
        out string xName,
        out string yName,
        out string valueName,
        out List<(double X, double Y, double? Value)> points)
    {
        xName = yName = valueName = "";
        points = new List<(double, double, double?)>();
        if (columns.Count < 2 || rows.Count == 0) return false;

        // 判定某列是否“绝大多数为数值”。
        var numeric = new List<int>();
        for (var c = 0; c < columns.Count; c++)
        {
            var ok = 0; var total = 0;
            foreach (var row in rows)
            {
                if (c >= row.Count) continue;
                total++;
                if (double.TryParse(row[c], NumberStyles.Float, CultureInfo.InvariantCulture, out _)) ok++;
            }
            if (total > 0 && ok >= total * 0.8) numeric.Add(c);
        }
        if (numeric.Count < 2) return false;

        var xIndex = numeric[0];
        var yIndex = numeric[1];
        var valueIndex = numeric.Count >= 3 ? numeric[2] : -1;
        xName = columns[xIndex];
        yName = columns[yIndex];
        valueName = valueIndex >= 0 ? columns[valueIndex] : "";

        foreach (var row in rows)
        {
            if (!TryNumber(row, xIndex, out var x) || !TryNumber(row, yIndex, out var y)) continue;
            double? value = TryNumber(row, valueIndex, out var v) ? v : null;
            points.Add((x, y, value));
        }
        return points.Count > 0;
    }

    private static bool TryNumber(IReadOnlyList<string> row, int index, out double value)
    {
        value = 0;
        if (index < 0 || index >= row.Count) return false;
        return double.TryParse(row[index], NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value);
    }

    private static string BuildCsv(IReadOnlyList<string> columns, IReadOnlyList<List<string>> rows)
    {
        var builder = new StringBuilder();
        builder.AppendLine(string.Join(",", columns.Select(EscapeCsv)));
        foreach (var row in rows)
        {
            builder.AppendLine(string.Join(",", Enumerable.Range(0, columns.Count)
                .Select(i => EscapeCsv(i < row.Count ? row[i] : ""))));
        }
        return builder.ToString();
    }

    private static string EscapeCsv(string value)
    {
        var text = value ?? "";
        if (text.Contains(',') || text.Contains('"') || text.Contains('\n') || text.Contains('\r'))
            return "\"" + text.Replace("\"", "\"\"") + "\"";
        return text;
    }

    private static string Escape(string value) =>
        (value ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    // ---------- 通用工具 ----------

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static Encoding DetectEncoding(string path)
    {
        using var stream = File.OpenRead(path);
        var head = new byte[3];
        var read = stream.Read(head, 0, 3);
        if (read == 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) return Encoding.UTF8;
        return Encoding.UTF8;
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder();
        foreach (var ch in name ?? "")
            builder.Append(invalid.Contains(ch) ? '_' : ch);
        var text = builder.ToString().Trim().TrimEnd('.');
        return text.Length > 120 ? text[..120] : text;
    }

    /// <summary>同名文件自动追加 (2)、(3)…，绝不覆盖已存在的文件。</summary>
    private static string UniquePath(string directory, string baseName, string extension, ISet<string> used)
    {
        var candidate = Path.Combine(directory, baseName + extension);
        var index = 2;
        while (File.Exists(candidate) || used.Contains(candidate))
        {
            candidate = Path.Combine(directory, $"{baseName} ({index}){extension}");
            index++;
        }
        used.Add(candidate);
        return candidate;
    }

    private static void CopyFile(string source, string target)
    {
        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
            throw new FileNotFoundException("源文件不存在。", source);
        File.Copy(source, target, overwrite: false);
    }

    private static async Task<string> RunPythonAsync(string pythonPath, IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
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
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.StartInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        process.StartInfo.Environment["PYTHONUTF8"] = "1";

        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(180));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // 终止整棵进程树并等到真正退出，再让 using 释放 Process 句柄。
            PythonProcessCleanup.CloseInput(process);
            await PythonProcessCleanup.KillTreeAndWaitAsync(process, 5000);
            throw new TimeoutException("导出超时。");
        }

        var stdout = (await outputTask).Trim();
        var stderr = (await errorTask).Trim();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
        return stdout;
    }
}
