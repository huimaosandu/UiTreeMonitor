# 发布说明 v2026.12.28（触发器表达式版）

- 版本：CalVer 2026.12.28（csproj `<Version>`，关于弹窗展示）；性质=**功能版**（新增条件表达式引擎与编辑区改版，非破坏性：旧任务结构化条件只读兼容）
- 载体：`dist\UiTreeMonitor.exe`（自包含单文件）+ `dist\UiTreeMonitor_win-x64_<时间戳>.zip`
- 合并：feature/trigger-var-picker → main（fast-forward，9affa7d..94d197e + 版本号/README 两笔发布 commit，发布头=见 `git log main -1`）

## 四要素

### 1) 改了什么
- **触发条件=多行表达式**（录制任务通用触发器）：花括号引用 `{变量}`/`{N.字段}`，比较 `== != > >= < <=` 与保留词 `包含/不包含/正则匹配`，符号逻辑 `&& || ! ( )`（`∩ ∪` 同义），算术 `+ - * / %` 与一元负号（乘除优先于加减，括号双用）
- **编辑区两页签**：「条件触发」（表达式 + 插入变量 + 符号分类下拉：比较/计算/布尔/集合）与「定时器」（定时器=特殊触发器，二者二选一，保存按当前页签生效）
- **保存 DryRun 语法校验**（错误带位置）；高级参数（边沿/防抖/冷却/超时/轮询）默认值内置，不再占编辑区（编辑旧任务仍保留已存值）
- **兼容**：旧任务 JSON 无 `expression` 字段=走原结构化条件路径零变化；编辑器载入旧条件自动转表达式文本

### 2) 为什么
- 用户重设计（20261229 指令）：触发条件从结构化条目改为"多行输入 + 插入变量与计算符号"，运算符用符号不用文字；定时器按 tab 收进同一弹窗；五轮截图反馈迭代收敛（5dab3d2→77baebe→f64283e→43f9d30→9affa7d）

### 3) 验证结果
- 全量测试 **396/396 绿**（合并后 main，Release 配置，`dotnet test -o _buildtmp_test2`，回执 `_test_release_20261228.log`：`已通过! 失败:0 通过:396`）；新增 TriggerExpressionTests（求值/算术/DryRun/Runner 端到端 3+ 条）与 TriggerVarRedesignTests/AggregateStepVarsTests
- 实机五轮迭代均有 UIA 树/截图证据通道记录（docs/test-log.md 二刷~五刷条目）
- 发布回执：见下「发布回执」节

### 4) 残留风险
- **录制路径仍用托管 UIA 桥**（既有问题，非本次引入）：进程内碰过 System.Windows.Automation 后原生通道 hwnd 元素 Name 降级为窗口标题（memory 有案）；本次未触碰该层
- 表达式里步骤引用 `{N.字段}` 的取数依赖运行期变量表——保存时只查语法不查引用存在性，引用拼错要等运行期才报（fail-closed 任务失败，报错带引用名）
- 算术操作数必须数值（不变文化解析）：目标值带千分位/单位后缀时 `{a}+1` 会在运行期抛 FormatException（报错含实际值，可定位）
- 弹窗固定宽 506px：极长表达式靠横向滚动，不自动换行

## 发布回执

- `publish.ps1` exit 0（日志 `_publish_release_20261228.log`）：`Package done: Single exe : dist\UiTreeMonitor.exe (76.8 MB)`；`Dist zip : dist\UiTreeMonitor_win-x64_20261228_1706.zip`
- 构建仅 1 条既有警告（MainWindow.xaml.cs:1353 CS8604，非本次引入）；按 memory 规则顺序执行：杀实例→publish→完成回执→启动 `dist\UiTreeMonitor.exe`
- 启动回执：uamcp launch_app pid=25824，hwnd=0x9B0F78「UI 结构树监控平台」，probe 141 节点 / action_count=32 / route=structure——主窗口结构健康
- GitHub：源码 push 成功（c17fc9b..908c21b main→main）；Release v2026.12.28 创建（id=500607558）+ 资产上传成功：UiTreeMonitor.exe 76.8 MB、UiTreeMonitor_win-x64_20261228_1706.zip 71.2 MB；`releases/latest` 校验=`v2026.12.28`；URL=https://github.com/huimaosandu/UiTreeMonitor/releases/tag/v2026.12.28
- 发布脚本注意（下次复用）：PS5.1 管道喂 `git credential fill` 会因编码报 invalid credential line——改临时文件 ASCII 重定向；上传 dist\UiTreeMonitor.exe 前先复制到 %TEMP%（运行中的单文件 exe 自锁）

## 回滚清单（本地桌面工具形态）

| 步 | 命令 | 预期回执 | 失败下一跳 |
|---|---|---|---|
| 1 停进程 | `Get-Process UiTreeMonitor,UiTreeMonitor.App -ErrorAction SilentlyContinue \| Stop-Process -Force` | 进程列表查无 | 无进程=跳过 |
| 2 恢复上一版二进制 | 上一版单文件 exe 无归档时：`git checkout e1ef5db~0 -- .` 后重跑 `publish.ps1`（版本回 2026.12.24 需先把 csproj Version 改回） | publish 日志 `Package done` | dist\publish 里有旧中间产物时先删再重跑 |
| 3 验核心路径 | 启动 `dist\UiTreeMonitor.exe`，新建一条含触发器的录制任务，保存表达式 | 弹窗关、任务列表出现 | 报缺 .NET=确认自包含没被破坏（exe 应 >60MB） |
| 4 数据兼容 | 旧任务 JSON 原样可被新版载入（expression 默认空走旧路径）；**新版保存过的任务**（含 expression 字段）被旧版载入：旧模型无该字段→反序列化忽略、结构化条件若已被编辑器清空则触发器退化为"无条件"——回滚后此类任务须重配触发条件 | 任务列表加载无报错 | 手改任务 JSON 删 `generalTrigger.expression` 字段 |
- 自启项：本项目无注册表 Run/计划任务自启项，无端口占用，无凭据文件——回滚不涉及
- 本次未命中"风险变更"（不动数据迁移/不改已有默认行为/不升级依赖），回滚未演练；步骤 2 实质=重跑一次既有 publish.ps1，风险低

## 上线观察

- 观察期：内部单人使用——真实使用满 3 次或 24 小时（取先到）
- 回滚触发条件：触发器保存 DryRun 误报合法表达式；或表达式触发任务在条件满足时不执行子步骤
- 观察记录（首发日 2026-12-28）：①时间段=publish 完成即启动（17:06 zip 时间戳）；②走了核心路径=dist 单文件 exe 冷启动（uamcp 实测 2.5s 出窗）+ 主窗口结构探测（141 节点/32 可操作控件，route=structure）；触发器编辑器的深层实机回归在开发期五轮迭代已完成（test-log.md），发布后未重复点击；③现象=启动零报错零弹窗，进程存活；结论=核心路径（启动+窗口结构）正常，深层触发器路径按回滚触发条件盯着（保存 DryRun 误报 / 条件满足不执行即回滚）
- 观察记录（观察期满后补：连续 24 小时或真实使用满 3 次的现象与结论）

## 跳过的层与偏差

- `docs/charter.md`、`docs/architecture.md` 本仓库不存在（四层文档体系未在此仓库落地）——验收基准改用：发布说明四要素 + 396 全量测试 + 实机五轮迭代证据（test-log.md）。此偏差如实记录，不补写 charter
- GitHub Release 最初标记"待确认"，用户后指令"发布源码和release到远程仓库"→ 已执行（回执见「发布回执」节）；release 说明文案取自本文档四要素精简版

## 自检留痕

| # | 检查项 | 结论与证据 |
|---|---|---|
| 1 | commit 按意图切分 | Core 配套补交 94d197e（独立意图=43f9d30 漏提交）；版本号 6b06e04；README e8cb744；触发器功能五笔已各有意图化信息（git log main -6） |
| 2 | 文档同步 | README 更新记录 e8cb744（用户可感知变化同 commit）；test-log.md 五刷条目随 43f9d30/9affa7d 入库；无接口/部署/多语言资源变更 |
| 3 | 残留风险+版本号 | 见上四要素第4条 4 项；功能版→CalVer 2026.12.28（csproj:20） |
| 4 | 回滚清单 | 本地表格 4 步含命令/回执/下一跳；数据兼容有结论（新旧任务 JSON 双向口径） |
| 5 | 观察期 | 内部单人：3 次使用或 24h；触发条件已写 |
| 6 | 复盘落点 | 本轮五刷教训（树里"在"≠屏上可见）已记 test-log.md 与 memory |
| 7 | charter 偏差 | 上节如实记录 |
