"""平台统一预处理层。

策略全部来自 plugin.json 的 preprocessing 声明，禁止基座对所有算法强制同一套处理。

约束（对应架构规范第六章）：
1. 不对所有算法强制执行相同预处理——策略由声明决定；
2. 不把字符串无条件转成数字——转换后整列为空时报错并给出字段名；
3. 不静默删除字段——字段不兼容时抛错并说明原因；
4. 不静默填充缺失值——每种填充都会写进 PreprocessingRecord；
5. 算法原生支持缺失值时可声明 native，此时不做任何填充；
6. 不兼容时给出字段名称及错误原因；
7. 保存实际使用的预处理策略；
8. 保存预处理模型（joblib），保证预测阶段复用训练时的转换规则；
9. 预处理只生成新对象，绝不修改原始输入文件。
"""

from __future__ import annotations

from dataclasses import dataclass, field
from pathlib import Path

import joblib
import numpy as np
import pandas as pd

NUMERIC_MISSING_STRATEGIES = {"drop", "mean", "median", "native"}
CATEGORICAL_MISSING_STRATEGIES = {"drop", "most_frequent", "constant", "native"}
CATEGORICAL_ENCODINGS = {"none", "one_hot", "ordinal"}

_STRATEGY_LABELS = {
    "drop": "删除缺失行",
    "mean": "均值填充",
    "median": "中位数填充",
    "most_frequent": "众数填充",
    "constant": "常量填充",
    "native": "交给算法自行处理",
    "none": "不编码",
    "one_hot": "独热编码",
    "ordinal": "序号编码",
}


class PreprocessingError(ValueError):
    """预处理声明不兼容或数据无法按声明处理。"""


@dataclass
class PreprocessingRecord:
    """实际使用的预处理策略，会写入 result.json 的 preprocessing 段。"""

    numeric_missing: str = "drop"
    categorical_missing: str = "native"
    encoding: str = "none"
    target: str | None = None
    features: list[str] = field(default_factory=list)
    dropped_rows: int = 0
    filled_fields: dict[str, str] = field(default_factory=dict)
    incompatible_fields: dict[str, str] = field(default_factory=dict)
    notes: list[str] = field(default_factory=list)

    def to_dict(self) -> dict:
        return {
            "numeric": {"missing": self.numeric_missing},
            "categorical": {
                "missing": self.categorical_missing,
                "encoding": self.encoding,
            },
            "target": self.target or "",
            "features": list(self.features),
            "droppedRows": int(self.dropped_rows),
            "filledFields": dict(self.filled_fields),
            "incompatibleFields": dict(self.incompatible_fields),
            "notes": list(self.notes),
            "numericMissingLabel": _STRATEGY_LABELS.get(
                self.numeric_missing, self.numeric_missing
            ),
            "categoricalMissingLabel": _STRATEGY_LABELS.get(
                self.categorical_missing, self.categorical_missing
            ),
            "encodingLabel": _STRATEGY_LABELS.get(self.encoding, self.encoding),
        }


@dataclass
class PreprocessingModel:
    """可在预测阶段复用的转换规则。"""

    record: PreprocessingRecord
    numeric_fill: dict[str, float] = field(default_factory=dict)
    categorical_fill: dict[str, object] = field(default_factory=dict)
    categories: dict[str, list] = field(default_factory=dict)
    constant_fill: object = "缺失"

    def to_dict(self) -> dict:
        return {
            "record": self.record.to_dict(),
            "numericFill": {k: float(v) for k, v in self.numeric_fill.items()},
            "categoricalFill": {k: str(v) for k, v in self.categorical_fill.items()},
            "categories": {
                k: [str(item) for item in v] for k, v in self.categories.items()
            },
            "constantFill": str(self.constant_fill),
        }

    def save(self, output_dir: Path, name: str = "preprocessing.joblib") -> Path:
        output_dir = Path(output_dir)
        output_dir.mkdir(parents=True, exist_ok=True)
        path = output_dir / name
        joblib.dump(self, path)
        return path


def declaration_from_request(request: dict) -> dict:
    """从 request.json 取出预处理声明，缺省时使用基座默认值。"""
    declaration = (request or {}).get("preprocessing") or {}
    return dict(declaration) if isinstance(declaration, dict) else {}


def resolve_strategy(declaration: dict) -> tuple[str, str, str, bool]:
    """解析声明，返回（数值缺失策略、类别缺失策略、编码方式、是否只允许数值）。"""
    declaration = declaration or {}
    numeric = declaration.get("numeric") or {}
    categorical = declaration.get("categorical") or {}

    numeric_missing = str(
        numeric.get("missing") or declaration.get("missingPolicy") or "drop"
    ).strip()
    categorical_missing = str(categorical.get("missing") or "native").strip()
    encoding = str(categorical.get("encoding") or "none").strip()
    numeric_only = bool(declaration.get("numericOnly", True))

    if numeric_missing not in NUMERIC_MISSING_STRATEGIES:
        raise PreprocessingError(
            f"数值缺失值策略不受支持：{numeric_missing}，"
            f"可选：{'、'.join(sorted(NUMERIC_MISSING_STRATEGIES))}"
        )
    if categorical_missing not in CATEGORICAL_MISSING_STRATEGIES:
        raise PreprocessingError(
            f"类别缺失值策略不受支持：{categorical_missing}，"
            f"可选：{'、'.join(sorted(CATEGORICAL_MISSING_STRATEGIES))}"
        )
    if encoding not in CATEGORICAL_ENCODINGS:
        raise PreprocessingError(
            f"类别编码方式不受支持：{encoding}，"
            f"可选：{'、'.join(sorted(CATEGORICAL_ENCODINGS))}"
        )
    return numeric_missing, categorical_missing, encoding, numeric_only


def coerce_numeric(
    frame: pd.DataFrame, columns: list[str], record: PreprocessingRecord
) -> pd.DataFrame:
    """把指定列转换成浮点数，记录无法转换的字段名称与原因。

    不做静默转换：某列原本有值但全部转换失败时必须报错。
    """
    result = pd.DataFrame(index=frame.index)
    for column in columns:
        if column not in frame.columns:
            raise PreprocessingError(f"数据中不存在字段：{column}")
        original = frame[column]
        converted = pd.to_numeric(original, errors="coerce").astype(float)
        failed = int(converted.isna().sum() - original.isna().sum())
        if failed > 0:
            non_na = int(original.notna().sum())
            if converted.notna().sum() == 0 and non_na > 0:
                record.incompatible_fields[column] = (
                    f"{non_na} 个非空值都无法转换为数值"
                )
                raise PreprocessingError(
                    f"字段「{column}」无法转换为数值：{non_na} 个非空值全部转换失败，"
                    "请改用支持该类别的算法或先做类别编码"
                )
            record.notes.append(
                f"字段「{column}」有 {failed} 个值无法转换为数值，已视为缺失"
            )
        result[column] = converted
    return result


def _most_frequent(series: pd.Series):
    modes = series.mode(dropna=True)
    return modes.iloc[0] if len(modes) else None


def _apply_numeric_missing(
    frame: pd.DataFrame,
    columns: list[str],
    record: PreprocessingRecord,
    model: PreprocessingModel,
) -> pd.DataFrame:
    """按声明对数值字段做缺失值处理，原地改写模型里记录的实际策略。

    frame 已经是预处理工作副本，这里不会触及原始 DataFrame 与原始文件。
    """
    working = frame
    strategy = record.numeric_missing

    if strategy == "native":
        record.notes.append("数值缺失值交由算法原生处理，未做任何填充")
        return working

    if strategy == "drop":
        before = len(working)
        working = working.dropna(axis=0, subset=columns, how="any")
        record.dropped_rows = int(before - len(working))
        record.notes.append(f"按声明删除含缺失值的行：{record.dropped_rows} 行")
        return working

    if strategy == "mean":
        values = {column: float(working[column].mean()) for column in columns}
    elif strategy == "median":
        values = {column: float(working[column].median()) for column in columns}
    else:  # pragma: no cover - resolve_strategy 已拦截
        raise PreprocessingError(f"数值缺失值策略不受支持：{strategy}")

    bad = [name for name, value in values.items() if not np.isfinite(value)]
    if bad:
        for name in bad:
            record.incompatible_fields[name] = "整列缺失，无法计算填充值"
        raise PreprocessingError("以下字段整列缺失，无法计算填充值：" + "、".join(bad))

    for column, value in values.items():
        if int(working[column].isna().sum()):
            working[column] = working[column].fillna(value)
            model.numeric_fill[column] = value
            record.filled_fields[column] = _STRATEGY_LABELS[strategy]
    record.notes.append(
        f"数值缺失值按{_STRATEGY_LABELS[strategy]}处理"
        f"（涉及 {len(model.numeric_fill)} 个字段）"
    )
    return working


def _apply_categorical(
    frame: pd.DataFrame,
    columns: list[str],
    record: PreprocessingRecord,
    model: PreprocessingModel,
) -> pd.DataFrame:
    """对类别字段做缺失值处理与编码。"""
    working = frame.copy()
    strategy = record.categorical_missing

    if strategy != "native":
        for column in columns:
            series = working[column]
            missing = int(series.isna().sum())
            if not missing:
                continue
            if strategy == "drop":
                working = working.dropna(axis=0, subset=[column])
                record.notes.append(f"字段「{column}」删除 {missing} 行缺失值")
            elif strategy == "most_frequent":
                fill = _most_frequent(series)
                if fill is None:
                    record.incompatible_fields[column] = "整列缺失，无法确定众数"
                    raise PreprocessingError(
                        f"字段「{column}」整列缺失，无法按众数填充"
                    )
                working[column] = series.fillna(fill)
                model.categorical_fill[column] = fill
                record.filled_fields[column] = _STRATEGY_LABELS["most_frequent"]
            elif strategy == "constant":
                working[column] = series.fillna(model.constant_fill)
                model.categorical_fill[column] = model.constant_fill
                record.filled_fields[column] = _STRATEGY_LABELS["constant"]

    encoding = record.encoding
    if encoding == "one_hot":
        # 先记录每列的类别取值，再展开，保证预处理模型能复用到预测阶段。
        for column in columns:
            model.categories[column] = sorted(
                {str(item) for item in working[column].dropna().unique()}
            )
        dummies = pd.get_dummies(working[columns], prefix=columns, dtype=float)
        working = pd.concat([working.drop(columns=columns), dummies], axis=1)
        record.notes.append(f"类别字段按独热编码展开：{'、'.join(columns)}")
    elif encoding == "ordinal":
        for column in columns:
            categories = sorted(
                {str(item) for item in working[column].dropna().unique()}
            )
            mapping = {name: index for index, name in enumerate(categories)}
            working[column] = working[column].map(lambda v: mapping.get(str(v)))
            model.categories[column] = categories
        record.notes.append(f"类别字段按序号编码：{'、'.join(columns)}")
    return working


def fit_transform(
    frame: pd.DataFrame,
    features: list[str],
    target: str | None,
    declaration: dict,
    categorical_features: list[str] | None = None,
) -> tuple[pd.DataFrame, PreprocessingModel]:
    """按 plugin.json 声明完成一次完整的预处理。

    返回的新表与原始 DataFrame 无共享可变状态，原始文件不会被修改。
    """
    numeric_missing, categorical_missing, encoding, numeric_only = resolve_strategy(
        declaration
    )
    record = PreprocessingRecord(
        numeric_missing=numeric_missing,
        categorical_missing=categorical_missing,
        encoding=encoding,
        target=target,
        features=list(features),
    )
    model = PreprocessingModel(record=record)

    working = frame.copy()
    categorical_features = list(categorical_features or [])
    if categorical_features:
        if numeric_only:
            raise PreprocessingError(
                "插件声明 numericOnly=true，不能处理类别字段："
                + "、".join(categorical_features)
            )
        working = _apply_categorical(working, categorical_features, record, model)

    # 数值字段统一解析为 float，不静默把字符串变成数字。
    numeric_columns = list(features) + ([target] if target else [])
    numeric_columns = [
        column for column in numeric_columns if column in working.columns
    ]
    missing = [column for column in features if column not in working.columns]
    if missing:
        raise PreprocessingError("数据中不存在字段：" + "、".join(missing))

    numeric_view = coerce_numeric(working, numeric_columns, record)
    keep_columns = [
        column for column in working.columns if column not in numeric_columns
    ]
    working = pd.concat([working[keep_columns], numeric_view], axis=1)
    working = _apply_numeric_missing(working, numeric_columns, record, model)
    return working, model
