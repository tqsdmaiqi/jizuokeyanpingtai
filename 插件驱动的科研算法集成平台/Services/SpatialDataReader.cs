using System.Data;
using System.Globalization;
using System.IO;
using Microsoft.VisualBasic.FileIO;
using 插件驱动的科研算法集成平台.Models;

namespace 插件驱动的科研算法集成平台.Services;

public sealed record SpatialPoint(double X, double Y, double? Value, string Category);
public sealed record SpatialDataset(string Path, DataTable Table, SpatialVisualizationConfig? Config,
    List<SpatialPoint> Points, int ValidCount, int InvalidCount, string Message);

public static class SpatialDataReader
{
    public static SpatialDataset Read(string path, SpatialVisualizationConfig? declared)
    {
        using var parser = new TextFieldParser(path, System.Text.Encoding.UTF8);
        parser.SetDelimiters(Path.GetExtension(path).Equals(".tsv", StringComparison.OrdinalIgnoreCase) ? "\t" : ",");
        parser.HasFieldsEnclosedInQuotes = true;
        var table = new DataTable();
        var headers = parser.ReadFields() ?? [];
        foreach (var header in headers) table.Columns.Add(header);
        while (!parser.EndOfData)
        {
            var fields = parser.ReadFields() ?? [];
            if (fields.Length != headers.Length) throw new InvalidDataException("CSV 列数与表头不一致；原始文件保持不变。");
            table.Rows.Add(fields.Cast<object>().ToArray());
        }
        string? Match(string name) => headers.FirstOrDefault(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
        var config = declared;
        if (config is null && Match("x") is string x && Match("y") is string y)
            config = new SpatialVisualizationConfig { XField = x, YField = y,
                ValueField = headers.FirstOrDefault(h => h.Equals("prediction", StringComparison.OrdinalIgnoreCase) || h.Equals("predicted", StringComparison.OrdinalIgnoreCase) || h.Equals("预测值", StringComparison.OrdinalIgnoreCase)) };
        if (config is not null && string.IsNullOrWhiteSpace(config.CoordinateReferenceSystem)) config.CoordinateReferenceSystem = "未声明（原始 XY 坐标，不推断经纬度）";
        if (declared is null && config is not null && config.ValueField is null && Path.GetFileName(path).Equals("prediction.csv", StringComparison.OrdinalIgnoreCase))
            config.ValueField = headers.LastOrDefault(h => !h.Equals(config.XField, StringComparison.OrdinalIgnoreCase) && !h.Equals(config.YField, StringComparison.OrdinalIgnoreCase));
        var points = new List<SpatialPoint>();
        if (config is null) return new(path, table, null, points, 0, 0, "无 XY 字段");
        var xi = table.Columns.IndexOf(config.XField); var yi = table.Columns.IndexOf(config.YField);
        var vi = string.IsNullOrWhiteSpace(config.ValueField) ? -1 : table.Columns.IndexOf(config.ValueField);
        var ci = string.IsNullOrWhiteSpace(config.CategoryField) ? -1 : table.Columns.IndexOf(config.CategoryField);
        if (xi < 0 || yi < 0) return new(path, table, config, points, 0, table.Rows.Count, "声明的 X/Y 字段不存在");
        bool Number(object cell, out double value) => double.TryParse(cell.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
        var valid = 0; var invalid = 0; var random = new Random(42);
        foreach (DataRow row in table.Rows)
        {
            if (!Number(row[xi], out var px) || !Number(row[yi], out var py)) { invalid++; continue; }
            double? value = vi >= 0 && Number(row[vi], out var v) ? v : null;
            var point = new SpatialPoint(px, py, value, ci < 0 ? "" : row[ci].ToString() ?? "");
            valid++;
            if (points.Count < 30000) points.Add(point);
            else { var index = random.Next(valid); if (index < points.Count) points[index] = point; }
        }
        var message = $"有效坐标 {valid:N0}，无效坐标 {invalid:N0}；绘图 {points.Count:N0} 点，数据表保留全部 {table.Rows.Count:N0} 行。";
        if (config.ValueField is not null && vi < 0) message += " 指定 valueField 不存在。";
        if (config.CategoryField is not null && ci < 0) message += " 指定 categoryField 不存在。";
        return new(path, table, config, points, valid, invalid, message);
    }
}
