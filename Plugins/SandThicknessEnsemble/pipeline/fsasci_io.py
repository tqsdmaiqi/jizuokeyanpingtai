# -*- coding: utf-8 -*-
"""
FSASCI 网格读写（Petrel 自由格式 ASCII 网格）
=============================================
功能：
    · read_fsasci()  解析 Petrel 导出的 FSASCI 网格 → 长表 (x, y, value) + 头部信息
    · write_fsasci() 把二维栅格写回 FSASCI，供 Petrel 直接导入
    · is_fsasci()     判首行是否为 FSASCI（用于与旧五列散点文本区分）

入参：
    path            网格文件路径
    Z               二维数组 (nrow, ncol)，首行对应 ymax（ROW0_AT_YMAX=True 时）
    xmin/xmax/...   网格几何，来自 read_fsasci 返回的 meta

出参：
    (DataFrame, meta)   长表列 x/y/value；meta 含 lim/inc/nrow/ncol/nodata 等

数据流：
    1) read_attributes.py 用 read_fsasci 把属性网格摊平成散点；
    2) 训练/预测在全流程中只用 (x, y, value)，不关心网格行列；
    3) export_fsasci.py 用 write_fsasci 把预测值还原成 327×240 的网格。
"""
from __future__ import annotations

import hashlib
from pathlib import Path
from typing import Tuple

import numpy as np
import pandas as pd

import config as CFG

NODATA_TOKEN = "0.1E+31"     # Petrel 无效值的写法，写文件时沿用
VALUES_PER_LINE = 5          # 与原始导出文件的排版保持一致


def file_sha256(path: str | Path, chunk_size: int = 1 << 20) -> str:
    """计算文件 SHA-256，用于识别内容完全相同的属性文件

    Args:
        path:       文件路径
        chunk_size: 分块读取大小（字节）
    Returns:
        十六进制摘要字符串
    """
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(chunk_size), b""):
            h.update(chunk)
    return h.hexdigest()


def is_fsasci(path: str | Path) -> bool:
    """判断文件是否为 FSASCI 网格（看第一个非空行的首词）

    Args:
        path: 待判定的文本文件路径
    Returns:
        True 表示 FSASCI 网格，False 表示其它格式（如五列散点）
    """
    with open(path, encoding="utf-8", errors="ignore") as f:
        for line in f:
            s = line.strip()
            if s:
                return s.startswith("FSASCI")
    return False


def read_fsasci(path: str | Path) -> Tuple[pd.DataFrame, dict]:
    """解析 FSASCI 网格为长表

    头部关心的行：
        FSASCI 0 1 COMPUTED 0 0.1E+31     ← 行尾是 nodata
        FSLIMI xmin xmax ymin ymax zmin zmax
        FSNROW nrow ncol
        FSXINC dx dy

    Args:
        path: FSASCI 文件路径
    Returns:
        df:   列 ["x", "y", "value"]，已剔除 nodata
        meta: 含 nodata / lim / inc / nrow / ncol / n_total / n_valid
              / v_range / z_range / is_surface_like 的字典
    Raises:
        ValueError: 点数无法按列数整除（网格参数与数据体不匹配）
    """
    meta: dict = {}
    values: list[float] = []

    with open(path, encoding="utf-8", errors="ignore") as f:
        for line in f:
            s = line.strip()
            if not s:
                continue
            key = s.split()[0]
            if key == "FSASCI":
                meta["nodata"] = float(s.split()[-1])
            elif key == "FSLIMI":
                meta["lim"] = [float(t) for t in s.split()[1:]]
            elif key == "FSNROW":
                meta["nrow_ncol"] = [int(float(t)) for t in s.split()[1:]]
            elif key == "FSXINC":
                meta["inc"] = [float(t) for t in s.split()[1:]]
            elif key == "FSATTR" or s.startswith("->"):
                continue                                     # 说明行
            else:
                try:
                    values += [float(t) for t in s.split()]  # 数据行
                except ValueError:
                    continue

    if "lim" not in meta or "inc" not in meta:
        raise ValueError(f"{Path(path).name}: 缺少 FSLIMI/FSXINC 头，无法解析")

    xmin, xmax, ymin, ymax, zmin, zmax = meta["lim"]
    dx, dy = meta["inc"]
    arr = np.asarray(values, dtype=float)

    # 列数由 FSLIMI/FSXINC 推算，行数由总点数反推，再与 FSNROW 交叉校验
    ncol = int(round((xmax - xmin) / dx)) + 1
    if arr.size % ncol != 0:
        raise ValueError(f"{Path(path).name}: 点数 {arr.size} 不能按 {ncol} 列整除")
    nrow = arr.size // ncol

    fnr = meta.get("nrow_ncol")
    if fnr and sorted(fnr) != sorted([nrow, ncol]):
        print(f"  ⚠️ {Path(path).name}: FSNROW={fnr} 与推算 行={nrow} 列={ncol} 不一致，按推算值处理")

    grid = arr.reshape(nrow, ncol)
    xs = xmin + np.arange(ncol) * dx
    # 首行对应 ymax（与 Petrel 导出顺序一致）；若发现镜像可改 config.ROW0_AT_YMAX
    ys = ymax - np.arange(nrow) * dy if CFG.ROW0_AT_YMAX else ymin + np.arange(nrow) * dy

    df = pd.DataFrame({
        "x": np.tile(xs, nrow),        # 行内 x 递增
        "y": np.repeat(ys, ncol),      # 一行一个 y
        "value": grid.ravel(),
    })

    nodata = abs(float(meta.get("nodata", 0.0))) or CFG.NODATA_THRESHOLD
    df = df[df["value"].abs() < min(CFG.NODATA_THRESHOLD, nodata)].reset_index(drop=True)

    v_min, v_max = ((float(df["value"].min()), float(df["value"].max()))
                    if len(df) else (np.nan, np.nan))
    meta.update({
        "nrow": nrow,
        "ncol": ncol,
        "n_total": int(arr.size),
        "n_valid": len(df),
        "z_range": (zmin, zmax),
        "v_range": (v_min, v_max),
        # 值域与 FSLIMI 的 zmin/zmax 完全一致 → 导出的是层面(深度)，不是振幅
        "is_surface_like": bool(
            len(df)
            and abs(v_min - zmin) <= max(CFG.SURFACE_TOL, 1e-6 * abs(zmin))
            and abs(v_max - zmax) <= max(CFG.SURFACE_TOL, 1e-6 * abs(zmax))
        ),
    })
    return df, meta


def write_fsasci(path: str | Path, Z: np.ndarray,
                 xmin: float, xmax: float, ymin: float, ymax: float,
                 dx: float, dy: float, zmin: float, zmax: float) -> Path:
    """把二维栅格写成 Petrel FSASCI 网格

    Args:
        path:            输出文件路径（无扩展名，与 Petrel 导出习惯一致）
        Z:               形状 (nrow, ncol) 的数组，首行对应 ymax；NaN 写成 nodata
        xmin/xmax/ymin/ymax: 网格范围（米）
        dx/dy:           网格间距（米）
        zmin/zmax:       值的范围，写入 FSLIMI 供 Petrel 显示
    Returns:
        输出路径
    """
    path = Path(path)
    nrow, ncol = Z.shape
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(f"FSASCI 0 1 COMPUTED 0 {NODATA_TOKEN}\n")
        f.write("FSATTR 0 0\n")
        f.write(f"FSLIMI {xmin:.6f} {xmax:.6f} {ymin:.6f} {ymax:.6f} {zmin:.6f} {zmax:.6f}\n")
        f.write(f"FSNROW {nrow} {ncol}\n")
        f.write(f"FSXINC {dx:.6f} {dy:.6f}\n")
        f.write("->MSMODL: Surface of z1\n")
        flat = Z.ravel()
        for i in range(0, flat.size, VALUES_PER_LINE):
            chunk = flat[i:i + VALUES_PER_LINE]
            f.write(" ".join(NODATA_TOKEN if not np.isfinite(v) else f"{v:.6f}"
                             for v in chunk) + "\n")
    return path


def grid_header(layer: str) -> dict:
    """读取某层位的网格几何，并校验该层所有 FSASCI 文件参数一致

    Args:
        layer: 层位名，如 "IA"
    Returns:
        meta: read_fsasci 返回的头部信息，供 write_fsasci 使用
    Raises:
        FileNotFoundError: 层位目录下没有 FSASCI 文件
        ValueError:        同层 FSASCI 文件网格参数不一致
    """
    layer_dir = Path(CFG.DATA_ROOT) / layer
    metas: list[tuple[str, dict]] = []
    for fp in sorted(layer_dir.iterdir()):
        if fp.is_file() and fp.suffix.lower() not in CFG.SKIP_EXT and is_fsasci(fp):
            _, meta = read_fsasci(fp)
            metas.append((fp.name, meta))
    if not metas:
        raise FileNotFoundError(f"{layer_dir} 下找不到 FSASCI 属性文件")

    ref_name, ref = metas[0]
    for name, mt in metas[1:]:
        same = (mt["nrow"] == ref["nrow"] and mt["ncol"] == ref["ncol"]
                and np.allclose(mt["lim"][:4], ref["lim"][:4])
                and np.allclose(mt["inc"], ref["inc"]))
        if not same:
            raise ValueError(f"{layer} 内网格参数不一致：{name} "
                             f"{mt['nrow']}x{mt['ncol']} vs {ref_name} {ref['nrow']}x{ref['ncol']}")
    print(f"  网格参数来源：{ref_name}（{len(metas)} 个 FSASCI 文件已校验一致）")
    return ref
