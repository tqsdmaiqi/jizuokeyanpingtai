using System.Collections.Generic;

namespace 插件驱动的科研算法集成平台.Models;

/// <summary>字段体检结论的类型。判定口径与 Python 侧 analyze_data.py 完全一致。</summary>
public enum DataFieldKind
{
    Numeric,
    Categorical,
    Mixed,
    Missing,
    Constant
}

/// <summary>单个字段的体检结果。</summary>
public sealed class DataFieldInfo
{
    public required string Name { get; init; }
    public DataFieldKind Kind { get; init; }
    public string Dtype { get; init; } = "";
    public int Total { get; init; }
    public int Missing { get; init; }
    public double MissingRatio { get; init; }
    public int Distinct { get; init; }
    public int NumericCount { get; init; }
    public int TextCount { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }
    public double? Mean { get; init; }
    public double? Median { get; init; }
    public double? Std { get; init; }
    public IReadOnlyList<KeyValuePair<string, int>> TopValues { get; init; } = [];

    public bool IsNumeric => Kind == DataFieldKind.Numeric;
    public bool IsUsable => Kind == DataFieldKind.Numeric;

    public string KindLabel => Kind switch
    {
        DataFieldKind.Numeric => "数值",
        DataFieldKind.Categorical => "文本",
        DataFieldKind.Mixed => "混合",
        DataFieldKind.Missing => "全空",
        DataFieldKind.Constant => "常量",
        _ => "未知"
    };

    /// <summary>一行摘要，用于界面上的字段列表。</summary>
    public string Summary => Kind switch
    {
        DataFieldKind.Numeric => Min is null
            ? $"{KindLabel} · 缺失 {Missing}"
            : $"{KindLabel} · {Min:0.####} ~ {Max:0.####} · 缺失 {Missing}",
        DataFieldKind.Categorical => $"{KindLabel} · {Distinct} 种取值 · 缺失 {Missing}",
        DataFieldKind.Constant => $"{KindLabel} · 取值恒为 {TopValues.FirstOrDefault().Key}",
        DataFieldKind.Missing => "全空 · 无法参与建模",
        _ => $"{KindLabel} · 数值 {NumericCount} / 文本 {TextCount}"
    };
}

/// <summary>目标列与某个字段的相关性。</summary>
public sealed class TargetCorrelation
{
    public required string Column { get; init; }
    public double Value { get; init; }
    public double Abs => Math.Abs(Value);
    public string Strength { get; init; } = "";

    public string Display => $"{Column}  {Value:0.0000}（{Strength}）";
}

/// <summary>某一种相关系数方法的结果块。</summary>
public sealed class CorrelationBlock
{
    public required string Method { get; init; }
    public IReadOnlyList<string> Columns { get; init; } = [];
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>> Matrix { get; init; }
        = new Dictionary<string, IReadOnlyDictionary<string, double>>();
    public IReadOnlyList<TargetCorrelation> TargetCorrelations { get; init; } = [];

    public string MethodLabel => Method switch
    {
        "pearson" => "Pearson",
        "spearman" => "Spearman",
        "kendall" => "Kendall",
        _ => Method
    };

    public double? At(string row, string column)
    {
        if (!Matrix.TryGetValue(row, out var inner)) return null;
        return inner.TryGetValue(column, out var value) ? value : null;
    }
}

/// <summary>平台级数据体检报告：任何算法插件在建模前都能先看到这份结论。</summary>
public sealed class DataAnalysisReport
{
    public required string Path { get; init; }
    public int RowCount { get; init; }
    public int ColumnCount { get; init; }
    public IReadOnlyList<DataFieldInfo> Fields { get; init; } = [];
    public IReadOnlyList<string> NumericFields { get; init; } = [];
    public IReadOnlyList<string> CategoricalFields { get; init; } = [];
    public IReadOnlyList<string> MixedFields { get; init; } = [];
    public IReadOnlyList<string> ConstantFields { get; init; } = [];
    public IReadOnlyList<string> MissingFields { get; init; } = [];
    public IReadOnlyList<string> Issues { get; init; } = [];
    public IReadOnlyList<string> PreviewColumns { get; init; } = [];
    public IReadOnlyList<IReadOnlyDictionary<string, string>> Preview { get; init; } = [];
    public IReadOnlyDictionary<string, CorrelationBlock> Correlations { get; init; }
        = new Dictionary<string, CorrelationBlock>();
    public IReadOnlyList<string> CorrelationWarnings { get; init; } = [];
    public int? CorrelationSampleCount { get; init; }

    public DataFieldInfo? Field(string name) =>
        Fields.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.Ordinal));

    public CorrelationBlock? Correlation(string? method = null)
    {
        if (Correlations.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(method) && Correlations.TryGetValue(method!, out var exact)) return exact;
        return Correlations.TryGetValue("pearson", out var pearson)
            ? pearson
            : Correlations.Values.First();
    }

    /// <summary>整体结论是否可以直接建模。</summary>
    public bool ReadyForModeling => RowCount > 0 && NumericFields.Count > 0 && MixedFields.Count == 0;
}
