using System.Data;
using System.IO;
using System.Text;
using Microsoft.VisualBasic.FileIO;

namespace 插件驱动的科研算法集成平台.Services;

/// <summary>
/// 图件数据文件读取器。
///
/// 与 SpatialDataReader 用同一套解析口径（TextFieldParser + UTF8 + 引号包裹），
/// 但这里只负责「把表格读成 DataTable」，不做 X/Y 嗅探、不猜值列，
/// 因为图件要读哪一列已经由插件在 mapping 里写清楚了。
/// 单独放一个类是为了不改变 SpatialDataReader 的既有公共签名。
/// </summary>
public static class VisualizationDataReader
{
    /// <summary>读入 CSV / TSV。失败时抛 InvalidDataException，由注册表统一转成界面提示。</summary>
    public static DataTable Read(string path)
    {
        if (!File.Exists(path)) throw new InvalidDataException($"数据文件不存在：{Path.GetFileName(path)}");

        var delimiter = Path.GetExtension(path).Equals(".tsv", StringComparison.OrdinalIgnoreCase) ? "\t" : ",";
        var table = new DataTable();
        using var parser = new TextFieldParser(path, Encoding.UTF8)
        {
            TextFieldType = FieldType.Delimited,
            HasFieldsEnclosedInQuotes = true,
            TrimWhiteSpace = true
        };
        parser.SetDelimiters(delimiter);

        var headers = parser.ReadFields();
        if (headers is null || headers.Length == 0) throw new InvalidDataException("数据文件为空，缺少表头。");

        // 表头去重 + 空列兜底，DataTable 不允许同名同域的列。
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < headers.Length; i++)
        {
            var name = headers[i]?.Trim() ?? "";
            if (name.Length == 0) name = $"列{i + 1}";
            if (seen.TryGetValue(name, out var count)) { seen[name] = count + 1; name = $"{name}_{count + 1}"; }
            else seen[name] = 1;
            table.Columns.Add(name, typeof(string));
        }

        var rowNumber = 1;
        while (!parser.EndOfData)
        {
            var fields = parser.ReadFields();
            if (fields is null) continue;
            rowNumber++;
            if (fields.Length != table.Columns.Count)
                throw new InvalidDataException($"第 {rowNumber} 行有 {fields.Length} 列，与表头 {table.Columns.Count} 列不一致。");
            table.Rows.Add(fields);
        }

        return table;
    }
}
