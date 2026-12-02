"""相关性分析算法。

用途：计算输入数据字段之间的 Kendall 相关系数矩阵。
类型：数据分析 / 特征关系分析。
输入：pandas DataFrame。
输出：相关性矩阵 DataFrame。
"""

import pandas as pd

SUPPORTED_METHODS = {"kendall", "pearson", "spearman"}


def cal(data, method="kendall", numeric_only=True, drop_empty=True):
    """计算字段相关性矩阵。

    Parameters
    ----------
    data:
        输入数据，通常为 pandas DataFrame。
    method:
        相关系数方法，支持 kendall、pearson、spearman。
    numeric_only:
        为 True 时只保留数值字段，适合桌面端默认流程。
    drop_empty:
        为 True 时删除全空字段。
    """
    if not isinstance(data, pd.DataFrame):
        data = pd.DataFrame(data)

    if method not in SUPPORTED_METHODS:
        raise ValueError(f"不支持的相关性方法: {method}")

    frame = data.copy()
    if drop_empty:
        frame = frame.dropna(axis=1, how="all")

    if numeric_only:
        frame = frame.select_dtypes(include="number")

    return frame.corr(method=method)
