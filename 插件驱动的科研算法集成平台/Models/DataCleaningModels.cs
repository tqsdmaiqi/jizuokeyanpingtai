using System.IO;

namespace 插件驱动的科研算法集成平台.Models;

/// <summary>
/// 一对高度相关的冗余数值特征。|r| 越大说明两列信息越重复，
/// 建模时保留其一通常就够，但最终取舍必须由使用者判断（科学上未必等价）。
/// </summary>
public sealed class RedundantFieldPair
{
    public string A { get; init; } = "";
    public string B { get; init; } = "";
    public double R { get; init; }
    public double Abs => Math.Abs(R);
    public string Strength { get; init; } = "";

    public string Display => $"{A} ↔ {B}（r = {R:0.####}，{Strength}）";
}

/// <summary>高缺失列及其缺失比例。</summary>
public sealed class MissingColumnInfo
{
    public string Name { get; init; } = "";
    public double MissingRatio { get; init; }

    public string Display => $"{Name}（缺失 {MissingRatio:P0}）";
}

/// <summary>
/// 冗余数据检测报告。所有判定都来自 Python/clean_data.py，与 pandas 完全一致；
/// 报告本身不改动任何数据，只有 Output 非空时才说明生成了清理副本。
/// </summary>
public sealed class DataCleaningReport
{
    public string Path { get; init; } = "";

    /// <summary>生成的清理副本路径；为空表示只做了检测，没有写出任何文件。</summary>
    public string? Output { get; init; }

    /// <summary>原文件是否保持未修改（脚本内部用 sha256 自证）。</summary>
    public bool OriginalUnmodified { get; init; }

    public int RowCount { get; init; }
    public int ColumnCount { get; init; }
    public int RowsAfter { get; init; }
    public int ColumnsAfter { get; init; }

    public int DuplicateRowCount { get; init; }
    public IReadOnlyList<int> DuplicateRowSample { get; init; } = Array.Empty<int>();

    public IReadOnlyList<string> EmptyColumns { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ConstantColumns { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> MixedColumns { get; init; } = Array.Empty<string>();
    public IReadOnlyList<MissingColumnInfo> HighMissingColumns { get; init; } = Array.Empty<MissingColumnInfo>();
    public IReadOnlyList<RedundantFieldPair> RedundantPairs { get; init; } = Array.Empty<RedundantFieldPair>();

    public int DroppedDuplicateRows { get; init; }
    public IReadOnlyList<string> DroppedColumns { get; init; } = Array.Empty<string>();

    public double MissingThreshold { get; init; } = 0.5;
    public double CorrelationThreshold { get; init; } = 0.8;

    public IReadOnlyList<string> Issues { get; init; } = Array.Empty<string>();

    /// <summary>是否发现了任何冗余/质量问题。</summary>
    public bool HasFindings =>
        DuplicateRowCount > 0
        || EmptyColumns.Count > 0
        || ConstantColumns.Count > 0
        || HighMissingColumns.Count > 0
        || MixedColumns.Count > 0
        || RedundantPairs.Count > 0;

    /// <summary>一行摘要，供日志与状态栏使用。</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (DuplicateRowCount > 0) parts.Add($"重复行 {DuplicateRowCount}");
            if (EmptyColumns.Count > 0) parts.Add($"全空列 {EmptyColumns.Count}");
            if (ConstantColumns.Count > 0) parts.Add($"常量列 {ConstantColumns.Count}");
            if (HighMissingColumns.Count > 0) parts.Add($"高缺失列 {HighMissingColumns.Count}");
            if (MixedColumns.Count > 0) parts.Add($"混合类型列 {MixedColumns.Count}");
            if (RedundantPairs.Count > 0) parts.Add($"冗余特征对 {RedundantPairs.Count}");
            return parts.Count == 0 ? "未发现冗余数据" : string.Join(" · ", parts);
        }
    }

    /// <summary>生成了副本时给出前后规模对比，否则说明没有写出任何文件。</summary>
    public string OutputSummary => string.IsNullOrWhiteSpace(Output)
        ? "仅检测，未写出任何文件（原始数据保持原样）"
        : $"{RowCount} 行 × {ColumnCount} 列 → {RowsAfter} 行 × {ColumnsAfter} 列";
}
