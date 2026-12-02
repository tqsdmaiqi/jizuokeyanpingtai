# 插件模板（`Plugins/_template`）

以 `_` 开头的目录不会被基座加载（`PluginManagerService.Refresh` 会跳过），
所以这里可以放半成品，不会出现在插件列表里，也不会报校验失败。

## 怎么用

1. 把整个 `_template` 目录复制到 `Plugins/` 下，改成你的插件 id，例如 `Plugins/MyAlgorithm`。
2. 改 `plugin.json` 里的 `id`、`algorithmId`、`name`、`method`、`description`、`capabilities`。
3. 只改 `algorithm.py` 里标了 `TODO` 的地方。
4. 点界面左上角「刷新插件」，新插件就出现了。

## 三个文件各自管什么

| 文件               | 作用                                                     |
| ------------------ | -------------------------------------------------------- |
| `plugin.json`      | 身份、功能归属、输入声明、参数表（界面按它自动生成表单） |
| `algorithm.py`     | 算法本体，入口固定为 `run(context, inputs, parameters)`  |
| `requirements.txt` | 依赖清单，供别人复现环境；基座不会自动装                 |

## 参数类型速查（`parameters[].type`）

| type          | 渲染成什么                       | 提交值         |
| ------------- | -------------------------------- | -------------- |
| `integer`     | 文本框，校验整数与 min/max       | 整数           |
| `number`      | 文本框，校验数值与 min/max       | 浮点数         |
| `boolean`     | 复选框                           | true / false   |
| `string`      | 文本框                           | 字符串         |
| `enum`        | 下拉框，候选来自 `options`       | 选中的字符串   |
| `file`        | 文本框 + 「浏览…」，校验文件存在 | 文件绝对路径   |
| `directory`   | 文本框 + 「选择…」，校验目录存在 | 目录绝对路径   |
| `column`      | 下拉框，候选来自当前数据表的列   | 单个列名       |
| `multicolumn` | 复选框列表 + 「全选/全不选」     | 列名字符串数组 |

`column` / `multicolumn` 的候选项由基座在数据表载入后自动填入，
**不要**在 `plugin.json` 里为它们写 `options`。

## 不该做的事

- 不要 `import` 自己另外写的公共模块却忘了随插件目录一起提交。
- 不要在 `algorithm.py` 里写 `df.corr()`，相关性统一用 `context.correlation(...)`。
- 不要把产物写到 `context.output_dir` 之外，也不要修改用户原始数据文件。
- 不要用绝对路径作为 artifact 的 `path`，要写相对本次运行 artifacts 目录的路径。
