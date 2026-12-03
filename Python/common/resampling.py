"""训练集过采样工具（类别不均衡处理）。

来源：旧平台「成岩相识别 / 岩相识别」里各写了一份 RWDLS 过采样器，
两份实现几乎一致，但都直接 print 到标准输出、都依赖 scipy 的 dirichlet，
并且都把随机种子写死在构造里。迁移到这里之后：

1. 只保留一份实现，两个插件共用，避免同一算法在不同插件里结果不一致；
2. 不再 print，改为返回统计信息，由插件用 context.log 输出到运行日志；
3. 随机种子由参数传入，便于复现；
4. 用 np.random.default_rng 而不是全局 np.random，避免污染其它插件的随机状态。

设计约束：
- 过采样只允许发生在**训练集**。验证集必须保持原始分布，
  否则验证指标会被自己造出来的样本抬高，失去意义。
- 合成的样本一律不改变原始样本的统计特征口径（在缩放后的空间里生成），
  因此调用方应先缩放再调用。
- 样本数少于 2 的类别不扩充：无法估计方差，强行造样本只会引入噪声。
"""

from __future__ import annotations

import numpy as np
from sklearn.neighbors import NearestNeighbors

# 界面中文选项 → 内部标识。
OVERSAMPLING_OPTIONS = {
    "不处理": "none",
    "RWDLS 相对密度过采样": "rwdls",
    "SMOTE 合成少数类": "smote",
}

DEFAULT_OVERSAMPLING = "不处理"


def resolve_oversampling(parameters: dict) -> str:
    """把界面上的中文过采样选项翻译成内部标识。"""
    name = str(parameters.get("oversampling", DEFAULT_OVERSAMPLING)).strip()
    if name not in OVERSAMPLING_OPTIONS:
        raise ValueError(
            f"过采样方式不受支持：{name}，可选：{'、'.join(OVERSAMPLING_OPTIONS)}"
        )
    return OVERSAMPLING_OPTIONS[name]


class RelativeDensityOversampler:
    """RWDLS：相对密度加权的少数类过采样。

    思路（沿用旧平台做法，这里补充说明以便审阅）：
    1. 极小类预扩充：样本数少于 small_threshold 时，先用高斯扰动补到该数量，
       否则后面算不出有意义的邻域密度；
    2. 相对密度筛选：只保留「逆 k 近邻距离之和」不低于中位数的样本，
       即优先从类别内部较密集的区域取种子，避免在类别边界制造样本；
    3. 影子样本：在筛选后的种子上叠加 10% 标准差的高斯噪声，
       模拟同一类别内的自然波动；
    4. 凸组合生成：从候选池随机取 b 个点，用 Dirichlet 权重做凸组合；
    5. 邻域一致性校验：合成点在全量训练集里的 k 近邻中，
       同类占比不低于 0.5 才采纳，防止把样本推进别的类别腹地。

    这些步骤都是启发式的，没有理论最优性保证；参数暴露给界面，
    是为了让使用者能在自己的数据上做敏感性试验。
    """

    def __init__(
        self,
        k_neighbors: int = 5,
        n_shadow: int = 2,
        b_points: int = 3,
        target_min_count: int = 100,
        small_threshold: int = 10,
        random_state: int = 42,
    ) -> None:
        self.k = max(1, int(k_neighbors))
        self.n_shadow = max(1, int(n_shadow))
        self.b_points = max(2, int(b_points))
        self.target_min_count = max(2, int(target_min_count))
        self.small_threshold = max(2, int(small_threshold))
        self.random_state = int(random_state)
        self._rng = np.random.default_rng(self.random_state)

    def _relative_density(self, matrix: np.ndarray) -> np.ndarray:
        count = len(matrix)
        neighbors = min(self.k + 1, count)
        if neighbors <= 1:
            return np.full(count, 1.0 / max(count, 1))
        index = NearestNeighbors(n_neighbors=neighbors).fit(matrix)
        distances, _ = index.kneighbors(matrix)
        distances = distances[:, 1:]
        inverse = 1.0 / (distances + 1e-8)
        density = np.sum(inverse, axis=1)
        total = float(np.sum(density))
        return density / total if total > 0 else np.full(count, 1.0 / count)

    def _shadow_samples(self, matrix: np.ndarray) -> np.ndarray:
        spread = np.std(matrix, axis=0, ddof=1)
        spread = np.where(np.isfinite(spread), spread, 0.0)
        shadows = []
        for row in matrix:
            noise = self._rng.normal(0.0, 0.1, size=matrix.shape[1]) * (spread + 1e-8)
            for _ in range(self.n_shadow):
                shadows.append(row + noise)
        return np.asarray(shadows) if shadows else np.empty((0, matrix.shape[1]))

    def _synthesize(
        self,
        pool: np.ndarray,
        count: int,
        x_all: np.ndarray,
        y_all: np.ndarray,
        label: int,
    ) -> np.ndarray:
        produced: list[np.ndarray] = []
        max_trials = max(count * 10, 10)
        trials = 0
        neighbors = min(self.k, len(x_all) - 1)
        index = None
        if neighbors >= 1:
            index = NearestNeighbors(n_neighbors=neighbors).fit(x_all)

        while len(produced) < count and trials < max_trials:
            trials += 1
            size = min(self.b_points, len(pool))
            picks = self._rng.choice(len(pool), size=size, replace=size < self.b_points)
            weights = self._rng.dirichlet(np.ones(size))
            candidate = weights @ pool[picks]
            if index is None:
                produced.append(candidate)
                continue
            _, positions = index.kneighbors([candidate])
            agreement = float(np.mean(y_all[positions[0]] == label))
            if agreement >= 0.5:
                produced.append(candidate)
        return np.asarray(produced) if produced else np.empty((0, pool.shape[1]))

    def fit_resample(
        self, features: np.ndarray, labels: np.ndarray
    ) -> tuple[np.ndarray, np.ndarray, dict]:
        """返回（重采样后的特征、标签、统计信息）。"""
        x_all = np.asarray(features, dtype=float)
        y_all = np.asarray(labels)
        classes, counts = np.unique(y_all, return_counts=True)
        x_parts = [x_all]
        y_parts = [y_all]
        details: dict[str, int] = {}

        for label, count in zip(classes, counts):
            if count < 2:
                details[str(label)] = 0
                continue
            if count >= self.target_min_count:
                details[str(label)] = 0
                continue
            needed = self.target_min_count - count
            members = x_all[y_all == label]

            if len(members) < self.small_threshold:
                extra_count = self.small_threshold - len(members)
                spread = np.std(members, axis=0, ddof=1)
                spread = np.where(np.isfinite(spread), spread, 0.0)
                noise = self._rng.normal(
                    0.0, 0.05, size=(extra_count, members.shape[1])
                ) * (spread + 1e-8)
                picks = self._rng.choice(len(members), extra_count, replace=True)
                members = np.vstack([members, members[picks] + noise])

            density = self._relative_density(members)
            kept = members[density >= np.median(density)]
            if len(kept) == 0:
                kept = members
            pool = np.vstack([kept, self._shadow_samples(kept)])
            synthetic = self._synthesize(pool, needed, x_all, y_all, int(label))
            details[str(label)] = int(len(synthetic))
            if len(synthetic):
                x_parts.append(synthetic)
                y_parts.append(np.full(len(synthetic), label, dtype=y_all.dtype))

        summary = {
            "method": "rwdls",
            "before": int(len(y_all)),
            "after": int(sum(len(part) for part in y_parts)),
            "added": {key: value for key, value in details.items() if value},
            "targetMinCount": self.target_min_count,
        }
        return np.vstack(x_parts), np.hstack(y_parts), summary


def apply_oversampling(
    features: np.ndarray,
    labels: np.ndarray,
    parameters: dict,
    random_state: int = 42,
) -> tuple[np.ndarray, np.ndarray, dict | None]:
    """按参数执行过采样，返回（特征、标签、统计信息）。

    统计信息为 None 表示未做任何处理，调用方据此决定是否记录日志。
    """
    method = resolve_oversampling(parameters)
    if method == "none":
        return features, labels, None

    if method == "rwdls":
        sampler = RelativeDensityOversampler(
            k_neighbors=int(float(parameters.get("rwdls_k_neighbors", 5))),
            n_shadow=int(float(parameters.get("rwdls_n_shadow", 2))),
            b_points=int(float(parameters.get("rwdls_b_points", 3))),
            target_min_count=int(float(parameters.get("rwdls_target_min_count", 100))),
            small_threshold=int(float(parameters.get("rwdls_small_threshold", 10))),
            random_state=random_state,
        )
        return sampler.fit_resample(features, labels)

    # SMOTE 依赖 imbalanced-learn；未安装时明确报错，不静默跳过，
    # 否则用户会以为做了均衡处理而实际上没有。
    try:
        from imblearn.over_sampling import SMOTE
    except ImportError as exc:  # pragma: no cover - 环境相关
        raise ValueError(
            "当前 Python 环境未安装 imbalanced-learn，无法使用 SMOTE 过采样。"
            "请改装该依赖，或把过采样方式改为「不处理」/「RWDLS 相对密度过采样」。"
        ) from exc

    k_neighbors = int(float(parameters.get("smote_k_neighbors", 5)))
    smallest = int(np.min(np.unique(labels, return_counts=True)[1]))
    k_neighbors = max(1, min(k_neighbors, smallest - 1))
    sampler = SMOTE(random_state=random_state, k_neighbors=k_neighbors)
    resampled_x, resampled_y = sampler.fit_resample(features, labels)
    summary = {
        "method": "smote",
        "before": int(len(labels)),
        "after": int(len(resampled_y)),
        "kNeighbors": k_neighbors,
    }
    return resampled_x, resampled_y, summary
