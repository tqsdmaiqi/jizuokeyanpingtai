# 算法运行资源回收机制 — 交付报告

- 范围：只做算法运行的资源回收。数据清洗、Petrel 导出、超参数优化、软件磁盘清理一律未动。
- 构建结果：主工程 `0 个警告，0 个错误`；验证工程 `2 个警告（NU1900 离线源），0 个错误`。
- 自动化验证：`--cleanup` 模式 42 条断言全部 PASS。

---

## 1. 检查现有运行机制（现状与问题）

| 位置                            | 原有行为                             | 问题                                                   |
| ------------------------------- | ------------------------------------ | ------------------------------------------------------ |
| `MainWindow.RunAlgorithm_Click` | 直接 `await RunAlgorithmCoreAsync()` | 连点会并发启动多个 Python 进程                         |
| `RunAlgorithmCoreAsync`         | 运行结束只恢复 UI，未处理进程句柄    | `Process` 对象不释放，句柄泄漏；进程是否真退出无人确认 |
| 插件返回后                      | 无临时文件处理                       | `.tmp` 半成品文件可能长期堆积                          |
| 用户取消                        | 只写 `cancel` 后立即返回             | 插件不响应时没有任何兜底，进程永久残留                 |
| 软件关闭                        | 无任何清理                           | 关窗后本程序启动的 Python 仍在后台跑，GPU 显存不释放   |
| 结果区                          | 每次运行累积图表控件，只做视觉移除   | 旧的 `DataTable`/位图引用仍被 TabItem 持有             |

结论：运行链路没有"所有权"概念——不知道哪些子进程是自己的，也不知道什么时候才算真正结束。

---

## 2. 资源回收实现

### 2.1 新增 `Infrastructure/PythonProcessRegistry.cs`

进程所有权登记表，是"不误杀"的基础。

- `Register(Process, purpose)` / `Unregister(int)`：`ConcurrentDictionary` 记账。
- `KillAllOwned(Action<string>?)`：只遍历登记过的进程，返回实际终止数。
- 双校验防误杀：除 PID 外还比对**进程启动时间**，差值超过 1 秒即判定 PID 被系统复用，跳过不动。这样绝不碰其他软件（IDE、Notebook、别的脚本）启动的 Python。
- `KillOne` 使用 `Kill(entireProcessTree: true)` + `WaitForExit(5000)`，最后 `finally { process.Dispose(); }`。

配套 `PythonProcessCleanup` 三个工具：

- `CloseInput(Process)`：关闭 stdin 写端。子进程读到 EOF，阻塞的 stdin 监听线程能自然结束，不会变成僵尸。
- `KillTreeAndWait(Process, timeout)` / `KillTreeAndWaitAsync(...)`：终止整棵进程树并**等它真正退出**，永不抛异常。

### 2.2 新增 `Infrastructure/TempFilePolicy.cs`（对应 §3 三分）

| 角色                     | 判定                                             | 处理                 |
| ------------------------ | ------------------------------------------------ | -------------------- |
| 临时（Scratch）          | 以 `.tmp` 结尾，或位于 `AppPaths.Temp` 下        | 运行结束后可自动删除 |
| 正式结果（FormalResult） | 其余一切：`result.json`、`artifacts/*`、模型权重 | **永不自动删除**     |
| 中间（Intermediate）     | 归入正式结果保守处理                             | 不动                 |

核心约束落成代码：`CleanScratch` 只枚举 `*.tmp`，每个文件先过 `IsSafeToDelete` 守卫再删；`IsSafeToDelete("result.json")` 恒为 `false`。清理范围仅限**本次运行目录**，不是全局扫描。

### 2.3 改造 `Services/PythonRunnerService.cs`

`PythonRunHandle` 现在是一份完整的生命周期契约：

| 成员             | 作用                                                                          |
| ---------------- | ----------------------------------------------------------------------------- |
| `ProcessId`      | 子进程 PID，日志与残留排查                                                    |
| `HasExited`      | 进程**真的**退出了（不是"已请求终止"）                                        |
| `Completion`     | `Task<int>`，唯一可靠的结束信号                                               |
| `CancelAsync()`  | 两阶段：写 `cancel` → 等 5 秒协作退出 → 超时 `KillNow()`                      |
| `KillNow()`      | 关 stdin + 终止整棵进程树并等退出                                             |
| `Dispose()`      | 先 `ReleaseProcess(waitForExit: true)`（等进程真退出）再 `_process.Dispose()` |
| `DisposeAsync()` | 关 stdin → 必要时杀树 → 等 2 秒 → 出册 + Dispose                              |

构造函数中 `PythonProcessRegistry.Register(process, "插件算法运行")`，进程一创建即登记，杜绝"启动瞬间崩溃留下孤儿"的窗口期。

### 2.4 改造 `MainWindow.xaml.cs`

- **防连点**：`Interlocked.CompareExchange(ref _runGate, 1, 0)`，第二次点击直接记日志忽略，不再启动进程。
- **统一收尾**：`finally` 中固定顺序 `_activeHandle = null` → `handle?.Dispose()`（等真实退出）→ `TempFilePolicy.CleanScratch(context.Directory, AddLog)` → 恢复 UI → 刷新历史。
- **失败/异常同样走 finally**：Python 异常退出、请求构建失败都不影响清理。
- **关窗兜底**：`Window_Closing` 置 `_closing` → `KillNow()` + `Dispose()` → `PythonProcessRegistry.KillAllOwned(AddLog)`，并记录"在册 N 个，已终止 M 个"。
- **引用释放**：`ReleaseResultReferences` / `DetachDataGridSources` 只摘 `Tag == "dynamic"` 的 TabItem，先 `ItemsSource = null` 再移除，切断旧表/图/位图与可视树的引用。**明确不做 `GC.Collect()`**——强制 GC 会打断正在进行的算法运行，收益也不可控。

### 2.5 GPU / CUDA 上下文

`torch.cuda.empty_cache()` 不能替代进程退出——它只归还缓存块，CUDA 上下文和设备内存仍被占用。因此 GPU 算法的释放路径唯一：**进程真正退出**。`Dispose()` 里 `waitForExit: true` 就是这条保证；验证用 `nvidia-smi` 的 compute-apps 列表做客观证据，不看代码里的 `empty_cache` 调用。

### 2.6 顺带修掉的一个真实缺陷

取消信号此前**从未生效**。`StandardInputEncoding = Encoding.UTF8` 会让 `StreamWriter` 写入 UTF-8 BOM，Python 读到的是 `"\ufeffcancel"`，与 `"cancel"` 比对失败，插件继续跑到自然结束——只是恰好被 5 秒超时的强杀掩盖了。

修复两处：

- `PythonRunnerService` 改用 `new UTF8Encoding(false)`（无 BOM 写端）。
- `Python/runner.py` 的 `_listen_stdin` 先 `replace("\ufeff", "")` 再比对，兼容任何上游实现。

---

## 3. 测试过程

测试载体：`Temp/UiVerification` 控制台工程，`--cleanup` 模式。沙箱把 `Config`/`Plugins`/`Python` 复制到 `Temp/UiVerification/Sandbox`，通过 `SCIPLATFORM_HOME` 隔离，不触碰真实项目数据。

测试数据：60 行合成 CSV（`RMS_amplitude, Arc_length, Average_energy, 砂厚`，标签可解析），真实插件 `reservoir_sand_thickness` 跑 CPU 路径。

另外写四个临时探针插件专门构造异常场景：

- `cleanup_cancel_probe`：循环 600 次 `context.check_cancelled()`，验证协作取消。
- `cleanup_tree_probe`：`subprocess.Popen` 起一个 180 秒子进程，再把父 PID 与子 PID 写盘，验证进程树连坐。
- `cleanup_error_probe`：立即 `raise RuntimeError`，验证异常退出。
- `cleanup_gpu_probe`：两个 4096×4096 矩阵在 `cuda` 上相乘并 `synchronize()`，写入 GPU PID 后 sleep 3 秒。

运行命令：

```powershell
dotnet ".\Temp\UiVerification\bin\Debug\net10.0-windows\UiVerification.dll" --cleanup
```

调试过程中踩到并修掉的两个测试侧问题（记录备查）：

1. **同步等待死锁**：测试在 WPF `Dispatcher` 线程上 `.GetAwaiter().GetResult()`，而 `PythonRunHandle` 的 `await ReadLineAsync()` 续体要回 Dispatcher 排队，线程被自己阻塞 → 永久挂起。修复：`--cleanup` 模式入口 `SetSynchronizationContext(null)`。
2. **失败不可见**：`Check` 抛异常即终止，早于写结果文件，导致"跑完了但没产出"。修复：包 try/catch，失败也写出已通过的断言 + `FAIL` 行，并追加 `cleanup-progress.log` 记录每一步时间戳。

---

## 4. 测试结果

### 4.1 自动化断言（42/42 PASS）

原始输出见 `Temp/UiVerification/cleanup-checks.txt`，分组摘录：

**① 正常结束（CPU）** — 8 条

```
PASS running plugin is registered exactly once
PASS normal run exits with code 0 (got 0)
PASS normal run leaves no python process behind
PASS registry is empty after a normal run
PASS normal run reports success through result.json
PASS result.json survives process disposal
PASS normal run keeps its artifacts on disk (got 9)
```

**② 临时文件边界** — 6 条

```
PASS scratch cleanup removes exactly the two temp files (got 2)
PASS result.json and artifacts survive scratch cleanup
PASS result.json is byte-identical after scratch cleanup
PASS policy refuses to treat result.json as deletable
PASS policy classifies *.tmp as scratch
```

**③ 用户中途取消** — 5 条

```
PASS cancellable plugin is alive before cancel
PASS cancelled run exits cleanly (got 0)
PASS cancelled run terminates the python process
PASS registry is empty after a cancelled run
PASS cancelled run reports status cancelled
```

**④ 强杀进程树（插件忽略取消）** — 5 条

```
PASS blocking plugin and its child process are both alive
PASS kill now removes the parent python process
PASS kill now removes the child python process of the tree
PASS registry is empty after a forced kill
```

**⑤ Python 异常退出** — 4 条

```
PASS python exception exits with code 1 (got 1)
PASS failed run leaves no python process behind
PASS registry is empty after a failed run
PASS failed run reports status error
```

**⑥ 连续 3 次运行** — 7 条

```
PASS repeated run 1/2/3 exits with code 0
PASS repeat run 1/2/3 leaves an empty registry
PASS each run gets its own python process
PASS no python process survives three consecutive runs
```

**⑦ 关闭不误杀** — 2 条

```
PASS kill-all owns nothing when the registry is empty (killed 0)
PASS unregistered python from another source survives shutdown cleanup
```

**⑧ GPU 显存释放** — 5 条

```
PASS gpu plugin exits with code 0 (got 0)
PASS gpu plugin reports success before exiting
PASS gpu python process is gone, so its CUDA context is released
PASS registry is empty after a gpu run
PASS nvidia-smi lists no compute app holding the gpu after exit
```

### 4.2 独立复核（测试进程退出后再查一遍）

| 检查项                    | 结果                                                                  |
| ------------------------- | --------------------------------------------------------------------- |
| 残留 Python 进程          | 无（仅剩一个 14:49 启动的旧 python，非本程序拉起，按规则不碰）        |
| `nvidia-smi` compute-apps | 无任何 Python 进程持卡，只剩 dwm/explorer/Chrome 等常驻程序           |
| 沙箱项目目录下 `*.tmp`    | 0 个                                                                  |
| 正式结果完整性            | `result.json` SHA256 在清理前后完全一致；`artifacts` 9 个文件全部保留 |

---

## 5. 未解决问题与边界

| 项                        | 说明                                                                                                                                                                |
| ------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **取消是协作式的**        | 只在插件调用 `context.check_cancelled()` 的位置生效。纯 C 扩展长时间阻塞（如单次超长 `fit`）时，取消只能在 5 秒宽限后被强杀。行为正确，但会丢失该次运行的中间产物。 |
| **GPU 无真实插件可测**    | 仓库内没有任何已安装插件使用 GPU，§4 的 GPU 场景由合成探针插件（`cleanup_gpu_probe`）覆盖，走的是与真实算法完全相同的 `runner.py` → 子进程 → 退出路径。             |
| **不做强制 GC**           | 按约束不调用 `GC.Collect()`。表/图/位图的托管引用通过摘除 `ItemsSource` 与移除 TabItem 释放，实际回收交给运行时。                                                   |
| **`nvidia-smi` 依赖驱动** | 该断言包在 try/catch 中，环境无驱动时只打印提示，不影响其他断言。本机（RTX 5060，torch 2.8.0+cu129）可用。                                                          |
| **未做软件磁盘清理**      | 按约束，`TempFilePolicy` 只清理本次运行目录下的 `*.tmp`，不扫描、不清空全局 `Temp`，不删除任何历史运行记录。                                                        |
| **NU1900 警告**           | 验证工程的 2 条警告均为离线环境无法访问 nuget.org，与本次改动无关。                                                                                                 |
