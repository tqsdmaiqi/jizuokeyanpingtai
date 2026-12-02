# 软件文件冗余清理机制 — 交付报告

日期：2025-02（本次迭代）
范围：**仅文件清理**。不涉及 Python 进程、GPU 显存、运行生命周期（第一项功能已独立交付，本次未改动）。

---

## 1. 现有目录/文件管理方式审计

| 位置                            | 实际内容                                                                                                                     | 是否自动清理                       |
| ------------------------------- | ---------------------------------------------------------------------------------------------------------------------------- | ---------------------------------- |
| `Cache/`                        | **不存在**。缓存全部在内存里：`DataAnalysisService._cache`、`DataCleaningService._cache`、`EnvironmentService._versionCache` | 内存缓存，点一次清理即释放         |
| `Logs/`                         | **不存在**。日志分散落盘：每个运行目录一个 `run.log` + `Temp/ui-crash.log`                                                   | 超期 `run.log` 可自动清理          |
| `Temp/`                         | 一次性中转文件、探针 JSON、崩溃日志、历史的验证工程目录（`ScratchSuffix = ".tmp"` 的半成品结果也在这里）                     | 整目录视为本程序缓存，可清理       |
| `Projects/<项目>/Runs/run_NNN/` | `request.json`、`parameters.json`、`result.json`、`run.log`、`artifacts/*.joblib`、预测结果 CSV                              | **禁止自动清理**，仅用户勾选后删除 |
| `Plugins/`、`Config/`           | 插件代码与配置                                                                                                               | **永不进入清理范围**               |

审计时的实测基线（清理前）：

- `Temp/` — 313 个文件，36,115,221 B（34.4 MB）
- `Projects/` — 185 个文件，9,370,614 B（8.9 MB），其中 `run.log` 19 个，`result.json` 19 个，`*.joblib` 40 个
- 合计 498 个文件 / 43.4 MB

---

## 2. 设计：删除资格由「路径归属」证明

`Services/FileCleanupService.cs` 是全功能的唯一实现，判定规则只有三条，**完全不看文件名**：

1. **临时缓存**：文件全路径必须真的以 `Path.GetFullPath(AppPaths.Temp) + '\'` 开头。
   即只有 `Temp/` 目录内的文件具备删除资格。`Temp` 是本程序独占目录，程序不把用户数据写进去。
2. **用户原始数据豁免**：读取每个运行目录的 `request.json`，收集 `inputSnapshots[].path`（兼容旧的 `inputs.*.path`），
   这些路径被登记为「用户输入」，即使它位于 `Temp` 内也永不清理。
3. **过期日志**：只认固定落点 `<Projects>/<项目>/Runs/<运行目录>/run.log`，
   且 `LastWriteTime < 今天 - 保留天数`。保留天数默认 30，范围 1–3650，存于 `Config/cleanup-settings.json`。

另外两条硬约束：

- `RunDirectories()` 只枚举 `<Projects>/<项目>/Runs/<运行目录>`；`DeleteRuns()` 用 `Path.GetFullPath` 与该集合做白名单比对，
  集合外的路径（包括 `Plugins`、`Config`、`C:\Windows` 之类）一律拒绝，不做任何 `..` 归一化猜测以外的放行。
- 清单一律先生成 `CleanupPlan` 给用户看（条数 + 字节数），确认后才 `Execute()`；`Execute()` 逐文件 try/catch，
  被占用（`IOException` / `UnauthorizedAccessException`）只计入 `Failed`，不中断整批清理。

同时 `Infrastructure/TempFilePolicy.cs` 被裁剪：删掉了按文件名前缀/扩展名猜测可删性的 `Plan()` / `Execute()` /
`GeneratedPrefixes` / `GeneratedExtensions`，只保留 `Classify` / `IsSafeToDelete` / `CleanScratch`。

### 受保护路径清单

- `Plugins/**`、`Config/**`（清理逻辑根本不枚举这两个目录）
- 所有 `request.json` 中登记的输入文件（用户原始数据）
- `result.json`、`artifacts/**`、`*.joblib` —— 只出现在「磁盘占用统计」里，永远不会出现在清理清单
- `run.log`（未超过保留天数的）

---

## 3. 界面入口

侧栏第 6 行按钮「文件清理」→ `FileCleanup_Click`（`MainWindow.xaml.cs::CleanTemp_Click`）→ 打开 `FileCleanupWindow` 模态窗口。
运行中点击会被拒绝（`_isRunning` 判定），避免与正在写文件的运行抢占。

窗口四块：

1. **磁盘占用**：临时缓存 / 运行日志 / 运行结果三行的文件数与体积，附合计；右上「刷新」。
2. **清理设置**：保留天数输入框，改完立即落盘并刷新预览。
3. **预计释放空间**：`可清理 N 个文件，预计释放 X（临时缓存 a 个 / 过期日志 b 个）`；无内容时按钮禁用。
   点「清理临时缓存与过期日志」先弹确认框（含条数与体积、保护承诺），确认后才执行。
   执行完在「上次清理」位置显示 `已删除 N 个文件，释放 X。`，并写入运行日志。
4. **历史运行结果（需手动勾选后删除）**：每个运行目录一行（`run_NNN　体积　文件数　有结果/无结果　已归档`），
   勾选后点「删除勾选的运行结果」，二次确认（警告图标 + 不可恢复提示）才删除。

---

## 4. 测试结果

### 4.1 真实工作目录清理前后对比

| 项目     | 清理前           | 清理后                          |
| -------- | ---------------- | ------------------------------- |
| 临时缓存 | 313 个 / 34.4 MB | 0 个 / 0 B                      |
| 运行日志 | 19 个 / 34.8 KB  | 19 个 / 34.8 KB（未超期，保留） |
| 运行结果 | 166 个 / 8.9 MB  | 166 个 / 8.9 MB（未自动清理）   |
| 合计     | 498 个 / 43.4 MB | 185 个 / 8.9 MB                 |

- 计划：可清理 313 个文件，预计释放 34.4 MB（临时缓存 313 / 过期日志 0）
- 执行：已删除 313 个文件，释放 34.4 MB
- **清单中受保护文件数量 = 0**
- **受保护文件丢失或变更 = 0**（对 78 个 `result.json` / `*.joblib` / `request.json` 做 SHA-256 前后比对，逐个一致）
- 运行目录数 19 → 19（本次未调用 `DeleteRuns`）
- `result.json` 19 个、`*.joblib` 40 个，数量与清理前完全一致

### 4.2 窗口行为验证（沙箱）

在 `SCIPLATFORM_HOME` 指向的沙箱里构造 3 个缓存文件 + 1 个 90 天前的 `run.log` + 1 个含 `result.json`/`artifacts/model.joblib` 的运行目录，然后真实打开 `FileCleanupWindow`：

| 检查项                                                              | 结果 |
| ------------------------------------------------------------------- | ---- |
| 预览显示可清理 4 个文件，预计释放 3.4 KB（临时缓存 3 / 过期日志 1） | PASS |
| 磁盘占用合计可见（合计 3.4 KB，6 个文件）                           | PASS |
| 有可清理内容时清理按钮可用                                          | PASS |
| 运行结果列表列出 1 个目录、删除按钮可用（不勾选则不删）             | PASS |
| 清理删除 4 个文件（3 缓存 + 1 过期日志）                            | PASS |
| 过期 `run.log` 已删除                                               | PASS |
| `result.json` 保留                                                  | PASS |
| `artifacts/model.joblib` 保留                                       | PASS |
| 运行目录本身保留                                                    | PASS |

### 4.3 编译与启动

- `dotnet build`：**0 警告 / 0 错误**
- 清理后（`Temp/` 已空）再次启动 `插件驱动的科研算法集成平台.exe`：正常启动、无崩溃日志、可正常退出

---

## 5. 已知限制

1. `Temp/` 是整体视为缓存的目录，因此放在 `Temp/` 下的开发/测试工程（例如此前的 `Temp/UiVerification`）也会被清掉。
   这是"路径归属"规则的自然结果——需要在 `Temp/` 保留的东西请移出该目录。
2. `Temp/ui-crash.log` 属于 `Temp/`，会被一并清理。崩溃日志本来就是可再生的诊断信息，未做特殊保留。
3. 过期日志判定用文件 `LastWriteTime`；系统时钟被回拨时判定会偏保守（保留更多文件），不会误删。
4. 正在被别的程序打开的文件删不掉，会计入「M 个被占用已跳过」，需要关闭占用者后重试。
5. 运行结果的删除没有回收站，是直接 `Directory.Delete(recursive: true)`，因此强制二次确认。
