# 插件开发规范

## 1. 目录结构

```
Plugins/
  _template/                # 可直接复制的空骨架，以 _ 开头不会被加载
    plugin.json
    algorithm.py
    requirements.txt
    README.md
  ReservoirSandThickness/
    plugin.json
    algorithm.py
    requirements.txt        # 可选
    assets/                 # 可选
    models/                 # 可选，大文件不要放进仓库
```

`Plugins` 下每个一级子目录即一个插件。`plugin.json` 必须存在；其余文件由插件自己组织。
C# 只读取 `plugin.json` 和入口函数，不读取/执行插件的其他逻辑。

以 `_` 或 `.` 开头的目录**不会被加载**，也不参与校验。`Plugins/_template` 就是利用这条规则
放的可复制骨架：写新算法时整个目录复制一份、改名、只改 `algorithm.py` 里标 `TODO` 的部分即可，
不需要动任何 C# 代码。半成品放在以 `_` 开头的目录里也不会污染插件列表。

## 1.1 三级管理模型：功能 → 算法 → 插件

平台把“用户想做的事”拆成三层，新增算法**不需要改 C# 源码**：

| 层级         | 实体                          | 存在位置                                     | 含义                                                   |
| ------------ | ----------------------------- | -------------------------------------------- | ------------------------------------------------------ |
| 分组         | `CapabilityGroup`             | `Config/capabilities.json` 的 `groups`       | 用户视角的科研方向，例如「测井曲线」「储层表征」       |
| 任务（能力） | `CapabilityDefinition`        | `Config/capabilities.json` 的 `capabilities` | 该方向下的具体任务，例如「砂体厚度预测」「岩相识别」   |
| 算法         | 共享同一 `algorithmId` 的插件 | 各插件 `plugin.json` 的 `algorithmId` 字段   | 同一任务下的不同数学方法，例如随机森林 / XGBoost / SVR |
| 插件         | `Plugins/<目录>`              | 磁盘目录                                     | 算法的可执行实现，一个目录一份实现                     |

界面左侧导航是两级结构：**分组（`groups`）→ 任务（`capabilities`）→ 算法列表**。
同一个任务下的多个算法以算法列表展示，在任务内切换算法时，数据集与特征保留、
参数按 `algorithmId` 独立记忆、日志与结果清空。

已注册的分组与任务（`Config/capabilities.json`）：

| 分组 ID                      | 分组名       | 任务 ID                        | 任务名         |
| ---------------------------- | ------------ | ------------------------------ | -------------- |
| `welllog`                    | 测井曲线     | `welllog.curve_reconstruction` | 曲线重构       |
| `reservoir-characterization` | 储层表征     | `reservoir.lithofacies`        | 岩相识别       |
| `reservoir-characterization` | 储层表征     | `reservoir.diagenetic_facies`  | 成岩相识别     |
| `reservoir-characterization` | 储层表征     | `reservoir.classification`     | 储层分类       |
| `reservoir-property`         | 储层参数预测 | `reservoir.sand_thickness`     | 砂体厚度预测   |
| `reservoir-property`         | 储层参数预测 | `reservoir.properties`         | 储层物性预测   |
| `general-modeling`           | 通用建模     | `general.regression`           | 通用回归       |
| `demo`                       | 示例与模板   | `demo.custom_ui`               | 自定义界面示例 |
| `raster`                     | 遥感影像分析 | `raster.segmentation`          | 遥感语义分割   |
| `raster`                     | 遥感影像分析 | `raster.detection`             | 目标检测       |
| `spatial`                    | 空间分析     | `spatial.interpolation`        | 空间插值       |
| `geoscience`                 | 地学建模     | `geoscience.modeling`          | 地学建模       |

分组只是导航容器：**分组下没有任何插件时，左侧 chip 会自动置灰不可点**，避免点出空列表。
新增方向时先在 `groups` 里登记分组，再把任务挂到该分组。

`capabilities` 中写未注册的 ID 不会导致插件丢失：插件照常加载，左侧导航归入「待映射功能」分组，
并在插件卡片上以黄字列出未知 ID。任务 ID 写错时请先改 `capabilities.json`，不要删插件。

## 2. plugin.json

**当前 schemaVersion = 2**（schemaVersion 1 仍兼容，缺失字段会取默认值）。

完整示例（以 `Plugins/XGBoostRegression/plugin.json` 为准）：

```json
{
  "schemaVersion": 2,
  "id": "xgboost_regression",
  "algorithmId": "xgboost_regressor",
  "name": "XGBoost 回归",
  "method": "XGBoost",
  "category": "回归",
  "capabilities": ["general.regression"],
  "description": "用属性预测连续型目标值，采用 XGBoost 梯度提升树。",
  "version": "1.0.0",
  "author": "科研小宝藏",
  "entryPoint": "algorithm.py:run",
  "runtime": { "environmentId": "scientific-base" },
  "preprocessing": {
    "needsTarget": true,
    "needsFeatures": true,
    "targetKind": "numeric",
    "missingPolicy": "drop",
    "numericOnly": true
  },
  "ui": {
    "hint": "先用相关性分析挑出响应明显的属性。",
    "resultHint": "关注验证集 MAE、RMSE 与 R²。"
  },
  "inputs": [
    {
      "name": "data",
      "label": "输入数据表",
      "type": "table",
      "required": true,
      "description": "CSV 或 Excel 表格，需包含目标列与特征列。",
      "formats": [".csv", ".xlsx", ".xls"]
    }
  ],
  "parameters": [
    {
      "name": "train_ratio",
      "label": "训练集比例",
      "type": "number",
      "default": 0.75,
      "min": 0.5,
      "max": 0.95,
      "step": 0.05,
      "group": "数据切分"
    },
    {
      "name": "missing_value_handling",
      "label": "缺失值处理",
      "type": "enum",
      "default": "删除缺失行",
      "options": ["删除缺失行", "均值填充", "中位数填充"],
      "group": "数据预处理"
    }
  ]
}
```

字段说明：

- `schemaVersion`：当前为 2
- `id`：`[A-Za-z0-9][A-Za-z0-9_-]{0,63}`，全平台唯一。重复 `pluginId` 会被基座识别并标记冲突，后加载的不覆盖先加载的
- `algorithmId`：`[A-Za-z0-9][A-Za-z0-9_-]{0,63}`，**同一功能下的不同算法必须不同**。省略时默认取 `id`。多个插件可以共享同一个 `algorithmId`（同一算法的不同实现/版本），此时参数与状态按 `algorithmId` 共享
- `capabilities`：功能 ID 数组，可为多个；已有 `capabilities` 时 `category` 可省略
- `preprocessing`：声明本算法对数据的前置要求，界面据此做运行前校验
  - `needsTarget`：是否必须选目标列（默认 `true`）
  - `needsFeatures`：是否必须选特征列（默认 `true`）
  - `targetKind`：`numeric` / `categorical` / `none` / `any`（默认 `numeric`）；为 `numeric` 时目标列必须能转成数值
  - `missingPolicy`：`drop` / `fill` / `keep`（默认 `drop`），仅用于界面提示，实际策略以参数 `missing_value_handling` 为准
  - `numericOnly`：是否要求目标列与特征列全为数值（默认 `true`）
- `ui.hint` / `ui.resultHint`：保留字段，但基座已不再展示（界面只显示标签与一行短说明）。可以留空
- `description`：**必填且非空**，会显示在「算法简介与输入输出」折叠面板里；请写一句短说明
- `parameters[].description` / `inputs[].description`：不再作为悬停提示展示，可省略
- `runtime.environmentId`：必须存在于 `Config\python-environments.json`
- `inputs[].type`：`table` 或 `file`
- `parameters[].type`：`integer` / `number` / `boolean` / `string` / `enum` / `file` / `directory` / `column` / `multicolumn`
  - `directory`：弹原生选目录对话框，提交目录绝对路径
  - `column`：下拉框，候选项由当前数据表的列自动填充，提交单个列名字符串。**不要写 `options`**
  - `multicolumn`：复选框列表（带「全选/全不选」），候选项同上，提交列名字符串数组。**不要写 `options`**
  - `column` / `multicolumn` 的数据表切换后会自动刷新候选，并尽量保留用户上次选中的列
- `parameters[].control`：`slider` / `path` / `folder`，用于换渲染控件；未知值会降级为默认控件并给出警告
- `enum` 必须提供 `options`（字符串数组）
- `group` 用于参数区分组，可省略
- `min`/`max`/`step` 对数值类型生效

参数默认值会与 `Config\parameter-state.json` 中的用户上次输入按 `algorithmId` 合并；用户修改后自动保存。
切换算法时只应用该算法自己的参数组，不会把上一个算法的参数带过来。

### 参数优化声明（`optimization`）

插件声明了 `optimization` 才会出现「参数优化」入口（自动界面在「5 执行与结果」区，
自定义界面由插件页面自己决定放在哪）。搜索空间只在 `plugin.json` 里定义一次，
基座负责采样，Python Runner 负责逐次执行试验。

```json
"optimization": {
  "enabled": true,
  "methods": ["random"],
  "defaultTrials": 12,
  "supportedMetrics": ["r2", "rmse", "mae"],
  "defaultMetric": "r2",
  "supportedValidation": ["holdout"],
  "defaultValidation": "holdout",
  "parameters": [
    { "name": "hidden_dim", "values": [8, 16, 32] },
    { "name": "dropout", "values": [0.2, 0.35, 0.5] }
  ]
}
```

- `parameters[].name` 必须出现在顶层 `parameters` 里，否则被列入「已跳过」
- 取值域两种写法：`values`（离散候选，优先）或 `min`/`max`/`step`
  （缺省时回落到该参数自身的 `min`/`max`/`step`；`enum`/`boolean` 回落 `options`）
- 指标 id 限 `r2`/`rmse`/`mae`/`accuracy`/`macro_f1`/`weighted_f1`；插件返回的
  metrics 键名可以是 `DF_IA_R2` 这类带前缀的形式，Runner 会按后缀匹配
- 试验执行协议：基座把 `runMode = "optimization"` 和 `optimization.trials` 写进
  `request.json`，Runner 对每次试验把该试验参数合并到 `parameters` 上再调用 `run()`，
  产物落在 `trials/trial_NNN/`，最后把最优一次复制到 `best_trial/`，
  并写 `optimization_history.csv` / `optimization.json`，结果回传在 `result.json` 的 `optimization` 字段
- **算法侧必须真正让这些参数生效**：如果参数只是读进 `parameters` 而没有写进配置，
  所有试验结果会完全一样。以 `SandThicknessEnsemble` 为例，`algorithm.py` 的
  `_apply_model_params()` 每次试验都先回到 `config.MODEL_PARAMS` 的初始快照
  再覆盖，避免上一次试验的取值污染下一次

## 3. algorithm.py 契约

```python
def run(context, inputs, parameters):
    ...
    return {
        "summary": "一句话结果",
        "metrics": {"指标名": 数值或字符串},
        "artifacts": [
            {"name": "预测结果", "path": "prediction.csv", "kind": "csv"}
        ]
    }
```

- 入口函数名由 `entryPoint` 指定（格式 `algorithm.py:run`）
- `inputs` 中 table 输入包含：
  - `path`：选中的文件绝对路径
  - `format`：扩展名，如 `.xlsx`
  - `fields`：`{ "target": "目标列", "features": ["特征1", ...] }`
- `parameters` 是已经过类型校验的参数对象

### context API

| 方法/属性                                   | 用途                                  |
| ------------------------------------------- | ------------------------------------- |
| `context.run_id`                            | 当前运行 id                           |
| `context.output_dir`                        | 产物目录 `artifacts\` 的路径          |
| `context.log(message)`                      | 写一条日志，走 stderr 和 run.log      |
| `context.report_progress(percent, message)` | 发 0–100 进度事件                     |
| `context.check_cancelled()`                 | 取消检查点，被取消时抛 `RuntimeError` |
| `context.correlation(...)`                  | 平台级相关性分析，见下节              |

插件可以 `print`，但 runner 会把 stdout 重定向到 stderr，不会污染协议。

### context.correlation —— 平台级相关性分析（全局 API）

相关性分析不写在插件里，而是由基座统一提供。所有算法都调用同一个实现，
口径、产物格式、指标命名完全一致，不要在插件内自己写 `df.corr()`。

```python
context.correlation(
    data,                  # DataFrame、DataFrame 可构造的二维数据，或 csv/xlsx 文件路径
    target=None,           # 目标列名，给了就额外输出“各字段 vs 目标列”表
    features=None,         # 参与计算的字段列表，不给则用全部数值列
    method="pearson",      # pearson（默认）/ spearman / kendall
    prefix="correlation",  # 产物文件名前缀
    write=True,            # 是否写入产物文件
    register=True,         # 是否自动并入 result.json 的 metrics / artifacts
)
```

典型用法（在数据清洗完成、建模之前调用一次即可）：

```python
def run(context, inputs, parameters):
    table = inputs["data"]
    target = table["fields"]["target"]
    features = table["fields"]["features"]
    frame = pd.read_excel(table["path"])

    context.report_progress(15, "相关性分析")
    context.correlation(frame, target=target, features=features, method="pearson")
    context.check_cancelled()

    # ... 后续建模
```

自动产生的产物（`write=True` 时，无需在 `artifacts` 里重复声明）：

| 产物名         | 文件                    | 内容                                            |
| -------------- | ----------------------- | ----------------------------------------------- |
| 相关系数矩阵   | `{prefix}_matrix.csv`   | 字段两两相关系数矩阵                            |
| 相关性分析报告 | `{prefix}_report.md`    | 目标列相关性 / 最强字段对 / 矩阵，中文 Markdown |
| 相关性分析摘要 | `{prefix}_summary.json` | 方法、样本数、字段、目标列相关性等结构化摘要    |

除了文件，结果还会写进 `result.json` 的 `correlation` 字段（方法、样本数、字段列表、
目标列相关性、最强字段对、完整矩阵、告警），**运行结束后直接显示在界面
「5 执行与结果」区域的相关性面板里**：目标列相关性条、最强字段对条、相关系数矩阵表都来自这里。
若插件不调用 `context.correlation(...)`，该面板自动隐藏。

### 界面上的前置相关性分析步骤

界面的「2 相关性分析」步骤（勾选参与属性 → 选方法 → 点「分析相关性」）**不经过插件**，
但走的是同一份实现：基座通过 `Python/analyze_correlation.py` 调用
`correlation_analysis.correlation_report(...)`，参数与上面完全一致。
因此界面里算出的相关系数、最强字段对、共线性告警，与插件运行时 `context.correlation(...)`
得到的结果逐位相同，用户可以先在界面上筛掉响应弱的属性，再用剩下的特征跑模型。

自动并入 `result.json` 的指标（`register=True` 时）：

- `相关性方法`：`Pearson` / `Spearman` / `Kendall`
- `相关系数 · <字段>`：目标列存在时，各特征与目标列的相关系数
- `相关系数 · <A>~<B>`：目标列不存在时，最强特征对
- `最强字段对`：整张表相关性最强的**特征之间**组合（目标列相关的配对不会重复出现在这里）
  下列三类配对会被**主动剔除**，不计入「最强字段对」：
  - 字段与自身（矩阵对角线，r 恒为 1，不构成相关关系）
  - 数据逐行完全相同的两列（重复列，本质是同一份数据被复制）
  - `|r| = 1` 的完全线性相关对（等价重复信息）
    被剔除的配对不会静默丢失：重复列与等价字段对都会写进 `warnings`，
    提示用户核实数据表（矩阵对角线在界面上显示为 `—`）。

约定与注意事项：

- 只参与数值列；非数值列会被自动排除并在日志里给出提示，不会报错
- 空列（全 NaN）默认丢弃；取值恒定的列会被剔除并写告警（否则矩阵会出现整行空值）
- 样本数不足 3 时会写告警，结果仍会返回
- `|r| ≥ 0.95` 的字段对会自动写入告警，提示共线性风险，界面会以黄字显示
- 表头重名会直接报错（提示先修正表头），不会返回含糊的 pandas 异常
- 返回值是 dict，含 `matrix`（DataFrame）、`target_correlations`、`top_pairs`、`metrics`、`warnings`，可用于二次分析
- 如果插件自己返回同名 metric，**插件的值优先**，平台值不会覆盖；产物则插件在前、平台在后
- 关闭自动登记可显式传 `write=False` 或 `register=False`，但一般不需要

## 4. 输出与协议

runner 负责：

- 解析 `request.json`
- 动态导入插件
- 把 `context.log/progress` 写成 stdout JSONL
- 把插件返回值规范化为 `result.json`
- 把异常、取消写成 `error` / `cancelled` 事件

### 4.1 统一结果协议（protocolVersion 2.0）

插件返回的 `results` 是一个**结果项数组**，基座按顺序渲染，不需要插件关心控件样式。
每个结果项必须带 `type`，支持下列 7 种（未知 `type` 会被 runner 直接报错）：

| `type`   | 必需字段                          | 界面表现                           |
| -------- | --------------------------------- | ---------------------------------- |
| `metric` | `title`、`value`                  | 指标卡片                           |
| `table`  | `title`、`columns`、`rows`        | 结果表格（最多渲染前 200 行）      |
| `log`    | `title`、`value`（正文）          | 等宽字体说明块                     |
| `image`  | `title`、`path`（产物内相对路径） | 图片预览                           |
| `plot`   | `title`、`path`                   | 图（按图片渲染）                   |
| `file`   | `title`、`path`（可选 `kind`）    | 可点击打开的文件条目               |
| `model`  | `title`、`path`（可选 `kind`）    | 模型产物条目，可导出后 joblib 加载 |

所有类型都可选 `description` 作为补充说明。插件里更推荐用 `context.add_result(type, title, ...)`，
字段名与 runner 参数一致，不用记 JSON 键名。

示例（`Python/common/regression.py` 的实际输出，已裁剪）：

```python
results = [
    {"type": "metric", "title": "验证集 MAE", "value": 18.509407, "description": "平均绝对误差，与预测值同单位"},
    {"type": "metric", "title": "验证集 R²", "value": "NA", "description": "验证集标签无方差，决定系数无定义"},
    {"type": "table", "title": "预测结果预览（前 20 行）", "columns": [...], "rows": [...]},
    {"type": "model", "title": "训练好的模型", "path": "model.joblib", "kind": "joblib"},
    {"type": "file", "title": "完整预测结果", "path": "prediction.csv", "kind": "csv"},
]
```

`result.json` 的关键字段：

```json
{
  "runId": "run_001",
  "status": "success",
  "summary": "...",
  "metrics": { "...": 0.17 },
  "results": [{ "type": "metric", "label": "...", "value": 1.0 }],
  "preprocessing": { "numeric": { "missing": "drop" }, "droppedRows": 0 },
  "correlation": {
    "method": "Pearson",
    "targetCorrelations": [],
    "topPairs": []
  },
  "artifacts": [{ "name": "...", "path": "prediction.csv", "kind": "csv" }]
}
```

- artifact 与 `results` 中的 `image` / `file` / `model` 的 `path` 必须是 `output_dir` 内的相对路径，且文件必须真实存在
- 不要写 `result.json` 本身；由 runner 统一写
- 不要依赖 stdout 输出业务数据，业务结果只通过返回值、`results` 和 artifact 文件传递
- `metrics` 保留给「少量关键数值」；`results` 面向展示。两者都要给，因为历史 run 与导出功能读的是 `metrics`

### 4.2 预处理声明（`preprocessing` 回执）

插件应把实际生效的预处理写回 `preprocessing` 字段，基座会在结果区显示，
并写入 `artifacts/preprocessing.json`，便于复现：

```json
{
  "numeric": { "missing": "mean", "fill": { "Arc_length": 1234.5 } },
  "categorical": { "missing": "native", "encoding": "none" },
  "droppedRows": 2,
  "filledFields": ["Arc_length"],
  "numericOnly": true
}
```

`Python/common/preprocessing.py` 的 `fit_transform(frame, features, target, declaration)`
已经统一实现，返回 `(清洗后的数据, PreprocessingModel)`，`PreprocessingModel.record.to_dict()`
即为上面这段结构。**新插件请直接复用，不要自己写缺失值处理**，否则不同算法的清洗口径会不一致。

### 4.3 运行隔离（`runId`）

- 每次运行由基座分配独立 `runId` 与独立目录 `Projects/<项目>/Runs/<runId>/`
- `artifacts/` 与 `result.json` 都在该目录内，并发/连续运行互不覆盖
- 插件不要假设输出目录为空，也不要写 `Projects` 之外的路径
- `runId` 会由 runner 自动盖到每条 stdout 事件上，插件侧无需关心

## 5. 依赖与环境

- 不自动安装依赖；先在 `Config\python-environments.json` 中登记解释器
- 插件应提供 `requirements.txt` 作为文档，但安装由用户确认后执行
- 依赖版本下限写在 requirements；不要写死绝对路径
- 大数据/模型权重不要放进 `Plugins`（复制迁移时会跳过 `bin/obj/.vs/.git/__pycache__`，但不会跳过权重）
- 当前基础环境 `scientific-base` 已具备 pandas / numpy / scikit-learn / xgboost / joblib / openpyxl / scipy / torch / optuna
- **`.xls` 需要 `xlrd`**：环境内未安装时，`read_table()` 会直接抛出「请另存为 .xlsx 或 .csv」的提示，而不是 pandas 的原始 ImportError

## 6. 本地调试

可直接运行：

```powershell
& "D:\Users\yiwenWang\miniconda3\envs\DP-learn\python.exe" -u `
  "D:\C#\插件驱动的科研算法集成平台\Python\runner.py" `
  --request "Temp\smoke_run\request.json" `
  --plugin-dir "D:\C#\插件驱动的科研算法集成平台\Plugins\ReservoirSandThickness"
```

`request.json` 最小结构（protocolVersion 2.0）：

```json
{
  "protocolVersion": "2.0",
  "runId": "run_test",
  "capabilityId": "general.regression",
  "algorithmId": "xgboost_regressor",
  "pluginId": "xgboost_regression",
  "pluginName": "XGBoost 回归",
  "pluginVersion": "1.0.0",
  "entryPoint": "algorithm.py:run",
  "environment": "scientific-base",
  "inputs": {
    "data": {
      "path": "F:\\Data\\...\\00虚拟样本_完整信息.csv",
      "format": ".csv",
      "fields": {
        "target": "Real_Sand",
        "features": [
          "Arc_length",
          "Sum_of_energy",
          "Average_positive_amplitude",
          "Sum_of_magnitudes",
          "Window_length"
        ]
      }
    }
  },
  "parameters": {
    "train_ratio": 0.75,
    "n_estimators": 300,
    "learning_rate": 0.05,
    "max_depth": 3
  },
  "preprocessing": {
    "needsTarget": true,
    "needsFeatures": true,
    "targetKind": "numeric",
    "missingPolicy": "drop",
    "numericOnly": true
  },
  "outputDir": "Temp\\smoke_run\\artifacts",
  "resultPath": "Temp\\smoke_run\\result.json",
  "startedAt": "2025-01-01T00:00:00+08:00"
}
```

`protocolVersion 1.0` 的请求仍可运行（缺失的 `capabilityId`/`algorithmId` 等字段会留空，
`preprocessing` 缺失时按默认值处理），但新插件联调请按 2.0 写。

## 7. 复用共享层：`Python/common/`

平台把「与算法数学无关的公共动作」全部下沉到 `Python/common/`，
插件只声明自己的估计器与口径。**新增同类算法时优先复用，不要复制粘贴**。

| 模块                             | 提供                                                                                | 谁在用                                                  |
| -------------------------------- | ----------------------------------------------------------------------------------- | ------------------------------------------------------- |
| `common/preprocessing.py`        | `fit_transform()`、`resolve_strategy()`、`PreprocessingError`、`PreprocessingModel` | 所有插件骨架                                            |
| `common/regression.py`           | `run_regression()` 完整回归骨架                                                     | 逐行回归插件                                            |
| `common/classification.py`       | `run_classification()` 分类骨架（含混淆矩阵、逐类别指标、可选重采样）               | `ReservoirClassification`、`DiageneticFacies` 等        |
| `common/resampling.py`           | 类别不平衡处理：RWDLS 过采样、SMOTE                                                 | `DiageneticFacies`、`Lithofacies`                       |
| `common/sequence.py`             | `run_sequence_regression()` 滑窗序列回归骨架（按行序切分，不打乱）                  | `CurveReconstruction`、`CurveReconstructionTransformer` |
| `common/torch_cnn.py`            | `TorchCNNClassifier` 一维 CNN 分类器                                                | `Lithofacies`                                           |
| `common/torch_lstm.py`           | `TorchLSTMRegressor` 多层 LSTM 回归器                                               | `CurveReconstruction`（LSTM 分支）                      |
| `common/torch_transformer.py`    | `TorchTransformerRegressor` Transformer Encoder 回归器                              | `CurveReconstructionTransformer`                        |
| `common/correlation_analysis.py` | 由 `context.correlation()` 间接调用                                                 | 插件与 `Python/analyze_correlation.py`                  |

> **PyTorch 包装类必须放在 `common/`，不要写进插件目录。**
> `Python/runner.py` 用 `importlib` 把插件模块注册成 `plugin_<目录>_<文件>` 这种动态名，
> `joblib` 的 pickle 会记下该模块名，脱离 runner 的独立解释器无法再导入它，
> `model.joblib` 就成了废文件。放在 `common/` 下才有 `common.torch_lstm.TorchLSTMRegressor`
> 这类稳定导入路径，模型产物才能在平台之外重载。
> 同理，`context` 本身不可 pickle，需要日志/取消能力时按
> `log=context.log, check_cancelled=context.check_cancelled` 注入构造函数，
> 并在 `__getstate__` 里剔除。

`common/regression.py` 的 `run_regression` 已统一完成：读表 → 字段校验 → 预处理 →
相关性分析 → 训练/验证切分 → 只在训练集 fit 的 `MinMaxScaler` → 训练 → 验证指标
（MAE / RMSE / R² / 旧口径 MAPE）→ 全量预测 → 写 `prediction.csv` / `model.joblib` /
`scaler.joblib` / `preprocessing.json` / `preprocessing.joblib` → 组装 `results`。

**新回归算法只需要写这一层**：

```python
from sklearn.ensemble import GradientBoostingRegressor
from common.regression import positive_int, run_regression

def _build_estimator(parameters):
    return GradientBoostingRegressor(
        random_state=42,
        n_estimators=positive_int(parameters, "n_estimators", 200, minimum=10),
    )

def run(context, inputs, parameters):
    return run_regression(
        context=context,
        inputs=inputs,
        parameters=parameters,
        build_estimator=_build_estimator,
        model_label="梯度提升树",
        model_description="GradientBoostingRegressor，可用 joblib 加载",
    )
```

可选参数：

- `extra_metrics(estimator, features) -> dict`：补充算法特有的指标（如特征重要性），会并入 `metrics` 与 `results`
- 估计器若对目标量纲敏感（如 SVR），请在插件内部包一层目标缩放，参考 `Plugins/SVRRegression/algorithm.py` 的 `_ScaledTargetSVR`；
  不要改 `run_regression` 的通用口径

## 8. 新增算法检查清单

- [ ] `plugin.json` 字段完整、`id` 与 `algorithmId` 唯一且合法、`runtime.environmentId` 存在
- [ ] `capabilities` 用的是 `Config/capabilities.json` 里已注册的功能 ID
- [ ] `preprocessing` 按算法实际要求填写（是否需要目标列/特征列、是否只允许数值）
- [ ] 声明了 `optimization` 的插件确认算法侧真的使用了这些参数（否则每次试验结果会一模一样）
- [ ] `algorithm.py` 有 `run(context, inputs, parameters)`
- [ ] 表格输入使用 `inputs.<name>.fields.target/features`
- [ ] 回归类算法复用 `common/regression.py` 的 `run_regression()`，不复制骨架
- [ ] 数据读入后调用一次 `context.correlation(...)`，产出统一的相关性分析产物
- [ ] 每个长耗时阶段前后调用 `context.check_cancelled()`
- [ ] 所有 artifact 写到 `context.output_dir` 下并返回相对路径
- [ ] `results` 每项都带合法 `type`（`metric`/`table`/`log`/`image`/`file`/`model`）
- [ ] 不修改原始数据文件
- [ ] 无依赖缺失，或已在文档中写明
- [ ] 用真实数据跑通一次，记录实际指标与产物
