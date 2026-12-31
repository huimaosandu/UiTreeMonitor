# 测试记录

每条四样：测的哪条完成标准 / 跑的命令 / 回执关键行 / 失败项与处理结论。（2026-12-23 起建立；此前基线见 git log，不补造历史。）

## 2026-12-31 实机反馈批⑬：步骤编辑器变量下拉纳入任务级变量（时间变量等不来源于步骤）

- **影响面分级留痕**：问题根因=各级联变量下拉默认态只列“前面步骤产出/聚合”，无前置步骤时显示“← 前面没有步骤”并禁用，任务变量（时间变量 TM 等）根本没入口。修复：`StepVarCatalog.TaskVarEntries` 统一把变量列表声明条目转为可选变量（Insert `{名}`、Kind 按类型映射）；截图/通知/弹窗/计算/变量插入等全部级联下拉默认态与选中步骤后都追加任务变量；触发器/条件判断变量下拉也追加任务变量且未选步骤时默认列任务变量；仅当既无前置步骤又无任务变量时才保留占位。不碰 charter/architecture 条目 → **L3 单 agent**。
- **完成标准**：步骤编辑器（第一步/截图目录/截图文件名等任意级联变量下拉）能选到变量列表里声明的时间变量 TM 等任务变量，选中后插入 `{TM}`；触发器/条件判断变量下拉同样可选。✅（新增 TimeVariableTests 任务变量条目用例；App 编译门；全量 489 绿）
- **命令**：`dotnet test` 全量；`dotnet build src/UiTreeMonitor.App` → exit 0
- **回执关键行**：`已通过! - 失败: 0，通过: 489，总计: 489`（488 + 1）；App 编译门 exit 0。
- **失败项与处理**：无。
- **未覆盖/残留风险**：下拉 UI 绑定无单测，实机验收；级联步骤下拉仍只列“步骤N”，任务变量并入第二级变量下拉列表末尾。

## 2026-12-31 实机反馈批⑫：播放速度加 0.1x + 变量类型新增「时间」（运行期当前时间，默认 YYYY-MM-DD hh:mm:ss.SSS）

- **影响面分级留痕**：①速度下拉加 0.1x 项并同步索引映射（默认仍 1x）；②变量类型新增 `VarTypes.Time="time"` + `TaskVariable.TimeFormat`（默认 `YYYY-MM-DD hh:mm:ss.SSS`）；`VarTypes.FormatTime` 支持 YYYY/YY/MM/M/DD/d/hh/HH/mm/ss/SSS/fff 等 token；`RecordingTaskRunner.VarsSnapshotForSubstitution` 在每次 `{变量}` 替换时给时间变量填运行此刻 `DateTime.Now` 格式化值（引用即取当前时间），时间变量禁止步骤写入 fail-closed；变量列表对话框加「时间」类型，选时间时初值框显示默认完整格式并禁用，点新增/保存修改弹时间戳格式弹窗（实时预览+非空校验）；`CloneVariables` 补 Type/TimeFormat。不碰 charter/architecture 条目 → **L3 单 agent**。
- **完成标准**：
  1. 速度下拉有 `0.1x`（顺序 0.1/0.5/1/2/5，默认 1x）。✅（App 编译门；实机待验）
  2. 变量类型下拉有「时间」；选择时间类型点击新增/保存修改弹格式弹窗，默认 `YYYY-MM-DD hh:mm:ss.SSS`，可修改并实时预览。✅（App 编译门；实机待验）
  3. 引用时间变量 `{t}` 的步骤运行时取得此刻时间并按格式输出；时间变量 JSON 往返保留格式；写入时间变量 fail-closed。✅（TimeVariableTests 5 例 + 全量绿）
- **命令**：`dotnet test` 全量；`dotnet build src/UiTreeMonitor.App` → exit 0
- **回执关键行**：`已通过! - 失败: 0，通过: 488，总计: 488`（483 + TimeVariableTests 5）；App 编译门 exit 0。
- **失败项与处理**：首次 App 编译报 `CS1628`（lambda 不能直接使用 out 参数）→ 改本地变量 chosen 后写回，编译绿。
- **未覆盖/残留风险**：①时间变量弹窗为纯 WPF 交互无单测，实机验收；②播放速度下拉目前仅选项/倍率映射（`GetSpeedMultiplier` 既有未接线到 Runner 延迟逻辑，本轮按需求只补 0.1x 选项，未改运行节奏）；③时间格式支持常用 token，不识别转义引号等高级写法，未知字符按字面量保留；④时间变量被步骤写入会报错中止。

## 2026-12-31 实机反馈批⑪：移入/移出容器菜单加键盘快捷键（Tab/→ 移入，Shift+Tab/← 移出）

- **影响面分级留痕**：右键菜单两项标题/提示补快捷键说明；`TvSteps_PreviewKeyDown` 在既有 Tab 移入基础上加 → 同效，新增 Shift+Tab 与 ← 触发 `MoveNodesOutOfContainer`（复用既有批量移出逻辑与撤销/状态提示）。不碰 charter/architecture 条目 → **L3 单 agent**。
- **完成标准**：选中步骤（或多选）在步骤树内按 Tab 或 → 移入上方最近容器；按 Shift+Tab 或 ← 移出上层容器；右键菜单红框两项显示对应快捷键。✅（App 编译门；实机待验）
- **命令**：`dotnet build src/UiTreeMonitor.App` → exit 0；`dotnet test --no-build` 全量
- **回执关键行**：`已通过! - 失败: 0，通过: 483，总计: 483`；App 编译门 exit 0（无新增警告）。
- **失败项与处理**：无。
- **未覆盖/残留风险**：键盘事件为 WPF UI 层无单测，需实机按键验收；← 未区分修饰键（Ctrl+← 等也触发移出，不影响文本编辑因焦点在树）。

## 2026-12-31 实机反馈批⑩：稳定 Id 引用加 UI 显示投影（树行/弹窗显示当前步骤序号 {@3.Ok}）

- **影响面分级留痕**：批⑨ 把存储改为稳定 RefId 后，树行/弹窗直接显示存储值导致“触发器插到步骤 2 后截图挪到步骤 3，条件仍显示 {@2.Ok}”与用户预期（显示当前步骤序号）不符。本轮加 UI 投影层：存储仍保留稳定引用 `{@RefId.Field}`（引用跟随不错乱），`StepNode.RefDisplayMap`（RefId→当前序号）让 `DisplayText/DetailText` 把稳定引用投影为当前步骤序号 `{@3.Ok}`；编辑弹窗打开前稳定→序号、关闭后序号→稳定回写（确认/取消都回写）；变量下拉按当前步骤序号插入 `{@pos.Field}`；Runner 错误文案也按当前序号显示。不碰 charter/architecture 条目 → **L3 单 agent**。
- **完成标准**：
  1. 把触发器插到步骤 2（原截图挪到步骤 3）后，条件结构树行与条件编辑弹窗显示 `{@1.Ok} && {@3.Ok}`；保存后 JSON 存储仍为 `{@1.Ok} && {@2.Ok}`（稳定指向原截图），再次打开仍显示 `{@3.Ok}`。✅（StepRefsTests新增投影往返例；全量 483 绿）
  2. 变量下拉插入显示当前步骤序号（如 `{@2.1.Ok}`），编辑弹窗保存自动回写稳定引用。✅（TriggerVarRedesignTests 目录断言更新）
  3. 运行期稳定引用解析/删除目标 fail-closed 行为不变。✅（StepRefsTests 既有 4 例）
- **命令**：`dotnet build src/UiTreeMonitor.App` → exit 0；`dotnet test` 全量
- **回执关键行**：`已通过! - 失败: 0，通过: 483，总计: 483`；App 编译门 exit 0（无新增警告）。
- **失败项与处理**：无。
- **未覆盖/残留风险**：①树行/弹窗口径是“当前步骤序号”，JSON 存储是稳定 RefId（两者数字在换序后可能不同，属设计口径）；②ViewResultDialog 若直接读节点 RunResult 原始文本仍可能是稳定 Id（未做全弹窗投影）；③纯运行日志 AppLog 里的条件表达式仍打印存储稳定引用。

## 2026-12-31 实机反馈批⑨：步骤引用改稳定 Id（C 方案 {@id.Field}）

- **影响面分级留痕**：用户拍板 C 方案——步骤引用不再依赖会漂移的位置序号，改为节点稳定整型 `RefId`，配置文本统一 `{@id.Field}`（如 `{@3.Ok}`）；`StepNode` 新增持久化 `RefId`（Clone 同步）；`StepRefs` 统一负责 Id 分配/旧 `{N.Field}` 迁移/全字段改写；`StepVarCatalog` 变量下拉插入 `{@RefId.Field}`；Runner 同时解析稳定引用与旧位置引用（`_refIdToIndex`），稳定引用找不到目标 fail-closed；旧任务在面板打开归一化时迁移，弹窗手打旧写法保存时也迁移。不碰 charter/architecture 条目 → **L3 单 agent**。
- **完成标准**：
  1. UI 变量下拉/条件/触发器表达式用 `{@id.Field}`（如 `{@3.Ok}`），步骤插入/删除/移动后引用仍指向原节点。✅（StepRefsTests：插入前置步骤后 `{@1.Ok}` 仍指向原步骤；迁移全字段；删除目标 fail-closed；归一化迁移并保留链头 RefId；TriggerVarRedesignTests 更新目录断言）
  2. 旧任务位置型 `{N.Field}` 兼容运行不炸，面板打开/编辑保存后迁移为稳定引用。✅（Runner_StableRef + 既有 470+ 回归）
- **命令**：`dotnet build src/UiTreeMonitor.App` → exit 0；`dotnet test` 全量
- **回执关键行**：`已通过! - 失败: 0，通过: 482，总计: 482`（477 + StepRefsTests 5）；App 编译门 exit 0（无新增警告）。
- **失败项与处理**：首次测试 2 失败：StepRefsTests 唯一 Id 数笔误断言 3→4；Batch3 旧错误文案断言“序号会漂移”→改为“请重新核对引用”，修复后 482 绿。
- **未覆盖/残留风险**：①手改 JSON 直接写不存在/重复 `@id` 不会自动修复（运行期稳定 Id 未找到 fail-closed 报错）；②旧任务不经面板直接用旧 `{N.Field}` 跑仍按当前位置解析（未自动迁移，需打开面板保存后转为稳定引用）；③UI 步骤下拉展示仍为树位置“步骤N·标签”，插入的引用为 `{@id.Field}`（位置与稳定 Id 可在引用文本区分）。

## 2026-12-31 实机反馈批⑧：计算符号分类下拉修复 + 条件结构容器化 + 通知按级别改背景色

- **影响面分级留痕**：①计算符号分类下拉（触发器/条件共用 `PopulateOpClasses` 填 比较/计算/布尔/集合，之前 XAML 无条目且代码未填 → 下拉空）；②条件结构容器化：新增 `StepKinds.ConditionBranch` 分支行 + `ConditionChain.Normalize` 把旧平铺链迁为嵌套结构（一个结构=一个容器步骤，子级 if/elif/else 分支行，孙级动作），Runner 新增嵌套执行路径并保留旧平铺兼容；UI 载入归一化、编辑入口/插入位置/移动删除按结构约束适配；③ToastWindow 成功/失败/警告改为彩色背景+白字可读。不碰 charter/architecture 条目 → **L3 单 agent**。
- **完成标准**：
  1. 触发器/条件判断弹窗「计算符号」分类下拉有 比较/计算/布尔/集合，选分类级联出符号。✅（编译门；实机待验）
  2. 条件结构在步骤树显示为一个结构步骤（如 3），其下 3.1/3.2… 为 if/elif/else 行，3.1.1 等为各分支动作；旧任务打开自动归一化。✅（ConditionChainStructureTests 7 例：归一化/幂等/嵌套运行 if、else、非法裸分支 fail-closed/树操作约束）
  3. 通知成功=绿色背景、失败=红色背景、警告=橙色背景，信息保持深色卡片。✅（编译门；实机待验）
- **命令**：`dotnet build src/UiTreeMonitor.App` → exit 0；`dotnet test` 全量
- **回执关键行**：`已通过! - 失败: 0，通过: 477，总计: 477`（470 + 新增 7 例）；App 编译门 exit 0（无新增警告）。
- **失败项与处理**：首轮新测试 `Children = { children }` 集合初始化语法错 → 改 `new List<StepNode>(children)` 后 477 绿。
- **未覆盖/残留风险**：①旧任务仅面板打开时归一化为嵌套并随保存落盘；直接热键/任务列表运行旧平铺任务仍走旧兼容路径（语义不变，树显示旧平铺）；②分支行禁用后首行非 if 会运行期 fail-closed 报错（未做禁用态自动重选链头）；③计算符号下拉与通知配色无单测，实机验收点。

## 2026-12-31 实机反馈批⑦：删除 if 步骤右键「插入 elif/else」菜单项

- **影响面分级留痕**：删右键菜单「插入 elif/否则若」与「插入 else/否则」两项（MenuInsertElseIf/MenuInsertElse + InsertChainBranch 私有方法 + MenuSteps_Opened 分派块）——链成员增删已收口到行式编辑器的 SaveCondChain（编辑界面可直接加减行），右键入口冗余。不碰 charter/architecture 条目 → **L3 单 agent**。
- **完成标准**：if/elif 条件行右键菜单不再出现「插入 elif」「插入 else」两项；分支增删走编辑界面（行式编辑器 ＋/−）。✅（编译门；实机待验）
- **命令**：`dotnet build src/UiTreeMonitor.App` → exit 0；`dotnet test` 全量
- **回执关键行**：`已通过! - 失败: 0，通过: 470，总计: 470`；App 编译门 exit 0（无新增警告）。
- **失败项与处理**：无。
- **未覆盖/残留风险**：右键菜单项删除为纯 UI 改动无单测；CondRoles.If/ElseIf/Else 常量仍被编辑器（RoleIndexOf/RoleValueOf）与引擎引用，未受影响。

## 2026-12-31 实机反馈批⑥：条件变量级联挂线修复 + 表达式 bool 型校验

- **影响面分级留痕**：①`{2.Ok}` 不显示=E3 读码定位（条件编辑器步骤下拉 `CboCondVarStep` 缺 `SelectionChanged` 挂线，触发器同款 `CboGenVarStep` 有——孤立 handler，选了步骤不触发级联填充）；②bool 校验=TriggerExpression 新增 `DryRunBool`（语法 + 根节点布尔型判定）+ SaveCondChain 换用；结构校验上一轮已落地（ValidateChain）。均不碰 charter/architecture 条目 → **L3 单 agent**。
- **完成标准**：
  1. 条件编辑器步骤下拉选「步骤2」→ 变量下拉级联出 `{2.Result}/{2.Ok}/{2.StartTime}/{2.EndTime}`（挂线修复）。✅（编译门；实机待验）
  2. 确认时结构校验：if / if+else / if+elif(多个)+else 三者任一，否则报错（上一轮 ValidateChain 已实现，本轮确认无改动）。✅（CondChainValidationTests 5 例既有）
  3. if/elif 行表达式最终必须 bool：比较/逻辑/裸布尔变量（{3.Ok}）放行；裸数字/字符串/裸词/裸算术（如 `({a}+1)`）报错带行号。✅（DryRunBool 4 例单测）
- **命令**：`dotnet test --filter DryRunBool` → 4/4 绿（红步=编译错 DryRunBool 未定义）→ `dotnet test` 全量
- **回执关键行**：`已通过! - 失败: 0，通过: 470，总计: 470`（466 + DryRunBool 4）；App 编译门 exit 0。
- **失败项与处理**：无。
- **未覆盖/残留风险**：①裸变量引用（{某变量}）单写仍放行——运行期按 Truthy 口径（非 bool 值=不成立），保存期无法从表达式文本推知其运行时类型（若要更严可接入变量目录类型，本轮未做）；②级联挂线为纯 UI 交互无单测，实机验收点。

## 2026-12-30 实机反馈批⑤：条件判断行式分支链编辑器

- **影响面分级留痕**：UI 编辑器改版 + CondRoles.ValidateChain 纯函数新增（结构契约单源，5 例单测）；链落点=引擎既有"同层连续 Condition 成员"契约不动（每行对应一个链成员节点）；不碰 charter/architecture 条目 → **L3 单 agent**（编排判据 B1，无 A 项命中）。
- **完成标准**（用户拍板）：
  1. 角色下拉不显示中文、不可编辑、无"分支角色"标签、只有 if/elif/else，放行首；表达式单行框居中；右侧 ＋/− 两钮：＋=本行下方加一行（默认 elif 可改），−=删本行。✅（代码建行 AddCondRow/AddRowBelow/RemoveRow；实机待验）
  2. 确认前 DryRun + 结构校验：1 行=只 if；2 行=if+else；n 行=if+elif…+else。✅（CondRoles.ValidateChain 5 例单测 + SaveCondChain 逐行 DryRun 带行号）
  3. 首行=链头固定 if 不可删（下拉锁定禁用）。✅（lockRole；实机待验）
  4. 链落账：＋行=确认时新建链成员节点（插在前行之后，链保持连续），−行=确认时从列表移除；取消弹窗=零变化。✅（SaveCondChain 落账序：先删 _condRemoved 再按行序写回/新建）
- **命令**：`dotnet test --filter CondChainValidationTests` → 5/5 绿（红步=编译错 ValidateChain 未定义，同批④先例；实现与测试同批落地）→ `dotnet test` 全量
- **回执关键行**：`已通过! - 失败: 0，通过: 466，总计: 466`（461 + 校验 5）；App 编译门 exit 0（无新增警告）。
- **失败项与处理**：首版 AddRowBelow 追加后再挪位的写法绕（added_Root_Focus 命名糟糕）→ 收进 AddCondRow(insertAt) 一次落位，自查 diff 时修掉。
- **未覆盖/残留风险**：①行增删/锁定/插入目标行切换为纯 UI 交互，无单测——实机验收点；②结构契约收紧：if+elif 不带 else 的链在行式编辑器里保存不了（用户拍板的契约；旧任务已存在的这种链不编辑不受影响）；③编辑入口可以是链中间的 elif——行视图从链头 if 开始展示整条链，确认时整链一起写回（编辑任一行即整链提交，需用户知晓）；④被禁用条件节点编辑=单行兜底视图（引擎跳过禁用成员，无链可收）。

## 2026-12-30 实机反馈批④：触发器超时选项 + Ctrl+Z/Ctrl+S + 触发器/条件判断职责区分 + 条件判断表达式编辑器

- **影响面分级留痕**：①超时=GeneralTriggerSpec.TimeoutSec 既有字段 UI 暴露（秒/分/时单位换算，0=无限等待既有语义）；②Ctrl+Z/Ctrl+S=RecordingPanel 快照式撤销栈（StepNode.Clone 收口深拷贝，无新契约，纯 UI 会话态）；③职责区分=文案/页签名/删分支模板按钮（引擎不动：触发器本就是 TimeoutSec 时限内轮询求值）；④条件表达式编辑器=StepNode.ConditionExpr 可选字段（JSON 缺字段=空串=走 Left/Op/Right 旧路径，行为零变化）+ TriggerExpression 单源复用（DryRun 保存校验 + Runner Evaluate 分支，fail-closed 同口径）+ 旧字段载入自动转表达式文本（不编辑不迁移）。均不碰 charter/architecture 条目 → **L3 单 agent**（编排判据 B1：变更+上下文一窗稳装；无 A 项命中）。
- **完成标准**：
  1. 触发器弹窗三页签共用超时行：数值+秒/分/时单位，0=永远等待；保存换算回秒。✅（编译门；交互实机待验）
  2. Ctrl+Z 撤回步骤编辑操作（插入/删除/移动/移入移出容器/启停/编辑弹窗确认/插入值），Ctrl+S=保存任务；文本框内 Ctrl+Z 让给文本撤销。✅（编译门；交互实机待验，纯 UI 无单测）
  3. 触发器界面=when 语义：页签"条件触发"→"值触发"、删"插入分支模板"按钮、hint 说明超时轮询语义。✅（文案落点）
  4. 条件判断编辑器=角色下拉（if/elif/else）+ 表达式框 + 变量/符号插入行（与触发器同款共享 PopulateOpSyms/InsertSelectedSym）+ else 禁用输入；保存 DryRun 校验 fail-closed；旧任务 Left/Op/Right 载入自动转表达式文本。✅（ConditionExprTests 9 例）
  5. Runner 条件求值：表达式非空走 TriggerExpression.Evaluate（语法错误=InvalidOperationException 任务失败），否则旧 ResolveOperand 路径。✅（Expr_SyntaxError_FailsClosed + Legacy_Fields_StillWork 两例钉住）
- **命令**：TDD 先行 `dotnet test --filter ConditionExprTests` → 红（CS0117 ConditionExpr 未定义）→ 实现 → `dotnet test` 全量
- **回执关键行**：`已通过! - 失败: 0，通过: 461，总计: 461`（452 基线 + ConditionExpr 9）；App 编译门 exit 0。
- **失败项与处理**：①XAML ToolTip 含 `&&` 未转义 MC3000 → `&amp;&amp;`；②TextBoxBase 全限定名写错命名空间（在 System.Windows.Controls.Primitives 非 Controls）→ 修正。均为编译期拦截，无行为影响。
- **未覆盖/残留风险**：①Ctrl+Z/Ctrl+S/超时单位/新条件编辑器交互均纯 UI 无单测——实机验收点；②撤销只回滚编辑结构，运行记账（RunResult 状态色）不随之回滚（会话态）；③换录制会话/清空/打开任务时撤销栈清空（旧快照不跨任务）；④旧任务表达式迁移只覆盖单比较（op 映射 == != >= <= > < 包含），旧"比较类型"显式模式随改版移除（表达式比较=Auto 口径：两侧可解析数值按数值比否则文本比）——旧行为依赖显式文本比较模式的任务迁移后语义可能变化，实测中以 Auto 口径为准。

## 2026-12-30 实机反馈批③：通知默认文案带树形步骤号 + "设置继续执行依然截止"修复

- **影响面分级留痕**：①通知文案=ExecuteNotification 默认分支读 `_nodeIndexText`（BuildStepNumbering 既有编号表，无新契约）；②继续模式失效=E3 读码定位（面板回放 `BtnPlayAll_Click` 与单步运行 `MenuRunStep_Click` 各自 `new RecordingTask` 只拷 Name/Steps/Mode/Variables，`FailureContinue` 被丢——模式设置弹窗写的是 `_currentTask`，面板回放跑的是丢失字段的副本）。均不碰 charter/architecture 条目 → **L3 单 agent**。
- **完成标准**：
  1. 通知步骤默认文案显示树形步骤号，如"执行到 3.1.1 步（第 5/7 步，通知步骤）"；取不到编号时回退扁平序号。✅（代码落点；文案样式实机待验）
  2. 右键模式设置改为"失败继续运行"→ 保存任务 → **面板回放/单步运行**也真跳过失败步继续（用户上轮实测截止即本 bug）。✅（两处补字段；单测已覆盖 Runner 语义，副本传递链为 UI 层无单测——实机验收点）
- **命令**：`dotnet test` 全量 → `已通过! - 失败: 0，通过: 452`；`publish.ps1` → `Single exe : dist\UiTreeMonitor.exe (76.8 MB)`，exit 0。
- **失败项与处理**：无新失败。
- **未覆盖/残留风险**：①任务列表启动链（StartRecTask 用 entry.Task）核过是通的，但三条入口的实机验收仍需用户各跑一次；②改模式后必须**保存任务**才同步到列表（FailureContinue 不参与脏检查，与 Mode 同口径）。

## 2026-12-30 实机反馈批②：if 空条件显示修复 + 任务失败模式（失败截止/失败继续）

- **影响面分级留痕**：①if 显示=DisplayText 文案（CondExprText helper，两空=只显关键字）；②失败模式=RecordingTask.FailureContinue 可选字段（缺字段=false=零变化）+ Runner ExecuteNode 失败记账后单点吸收 + 根层收尾按失败数定最终态 + 右键"模式设置"弹窗（FailureModeDialog）。均不碰 charter/architecture 条目 → **L3 单 agent**。
- **完成标准**：
  1. 条件为空的分支树行只显示 `if`/`elif`（不再显示悬空的 "if = "）。✅（DisplayText 改文案；实机待验）
  2. 右键菜单"⚙ 模式设置（失败处理）…"弹窗二选一：失败截止运行（默认）/ 失败继续运行；设置随任务落盘；BuildTaskSnapshot 同步给任务管理列表。✅（编译门；交互待实机）
  3. 失败继续运行：失败步记账（RunResult/{N.Ok}/lastOk）后跳过，序列继续下一步——根层/循环体/容器子步骤/并行组同一通道（吸收点=ExecuteNode catch 内单点）；收尾仍有失败=最终态 Failed + "N 个步骤失败（失败继续运行…）"；取消/控制信号不吸收。✅（5 例单测）
- **命令**：`dotnet test` 全量 → `已通过! - 失败: 0，通过: 452`（447 基线 + 失败模式 5）
- **失败项与处理**：两处 Edit 误吞相邻行（PnlTrigger 开标签/LevelMark 签名），读回校验立即补回；CondExprText 首版拼参会产生悬空括号，收窄为"只回条件式"后复检通过。
- **未覆盖/残留风险**：①失败模式"运行中改设置不影响进行中一轮"（runner 读任务实例字段，改了下一轮生效）；②goto 在信号 catch 子句里抛的配置错误（目标禁用/向前跳）不经吸收点、继续模式下仍会终止任务（罕见配置错误路径，如实记录）；③模式设置不参与"（未保存）"脏检查（与 Mode 字段同口径）——改完模式需手动保存；④"回填只发生在点插入分支模板那一刻"用户实踩了旧分支不追溯——已向用户说明：删旧分支重插即可。
- **过程留痕**：用户报"编辑条件还是空的"→ E3 判定=旧二进制插出的空分支+回填非追溯，非新缺陷；新版重发后由用户重插验证。

## 2026-12-30 实机反馈批：键盘捕获失效修复 + 插入值扩截图行 + 截图时间后缀勾选 + if/elif/else 英文显示 + 分支模板回填触发条件

- **影响面分级留痕**：①键盘捕获修复=XAML 补挂事件（孤立 handler 单点缺陷，无契约变化）；②插入值扩截图行=编辑器入口扩展（运行期替换是既有通道）；③时间后缀=StepNode.ScreenshotAppendTime 可选字段（STJ 缺字段=保持初始器 true，旧任务默认勾选=用户拍板的默认行为）+ ScreenCapture.WithTimestampSuffix 纯函数；④if/elif/else 英文显示=DisplayText 文案；⑤分支模板回填=弹窗内解析（解析不出=留空不猜）。均不碰 charter/architecture 条目 → **L3 单 agent**。
- **归因留痕（证据通道）**：②插入值未见=E3 读码（门 `ctxNode?.Action is { }` 只认动作行，截图步文件名是步骤字段非 Action 参数 → 按设计隐藏=入口没覆盖用户的场景，属 L1 入口缺口非 bug）；③键盘捕获未显示=E3 读码（`TxtGenKey_PreviewKeyDown` 存在但 XAML 无 PreviewKeyDown 挂线、无代码订阅——孤立 handler）。
- **完成标准**：
  1. 键盘触发页签点进输入框按下组合（如 Ctrl+Shift+1）即显示捕获结果；Esc 清空。✅（挂线修复；实机待验）
  2. 右键截图行出现"📝 插入值"→编辑文件名模板+右键插 {变量}；动作行行为不变。✅（编译门+既有对话框复用；实机待验）
  3. 截图弹窗勾选框"文件名添加时间后缀"：默认勾选=自定义名每次运行追加 `_yyyyMMdd_HHmmssfff`（不覆盖）；不勾=固定名覆盖（旧行为）；文件名留空=强制勾选且禁用。✅（WithTimestampSuffix 单测 4 例 + 默认值/Clone 单测；旧任务缺字段=true）
  4. 树行/插入菜单链角色显示 if/elif/else 英文关键字（不再显示"条件/否则若/否则"）。✅（DisplayText 改文案）
  5. 触发器"插入分支模板"：单条 `A op B` 形式触发表达式自动回填 if 分支（op 映射 == != >= <= > < → = ≠ ≥ ≤ > <）；含 &&/|| 或拆不出=留空手动填（不猜）。✅（UI 逻辑；实机待验）
- **命令**：新测试先行 `dotnet test --filter ScreenshotTimeSuffixTests` → 红编译错（WithTimestampSuffix/ScreenshotAppendTime 未定义）→ 实现 → `dotnet test` 全量
- **回执关键行**：`已通过! - 失败: 0，通过: 447，总计: 447`（442 基线 + 后缀 5）
- **失败项与处理**：无新失败（一次 Edit 误吞 PnlTrigger 开标签，读回校验发现立即补回——XAML 结构改动后必须读回看一眼）。
- **未覆盖/残留风险**：①时间后缀在 ExecuteScreenshot 内应用，三条捕获路线（快速帧/窗口离屏/区域拷贝）共用同一 `file` 变量已全覆盖，但"勾选+留空文件名"组合实际落盘名靠 BuildFileName 既有链路，无端到端截图落盘测试；②分支模板回填的运算符映射只覆盖六种比较（Contains/为真/正则等触发表达式写法不回填=留空，符合"不猜"纪律）；③键盘捕获、插入值对话框、勾选框交互均为纯 UI，实机验收点：键盘页签按组合显示、截图行右键插入值、时间后缀重复运行生成新文件/不勾覆盖、树行显示 if/elif/else。

## 2026-12-30 跳转向前跳限制的拍板留痕

- 用户问"为什么只允许跳转到后面的步骤"——答：向前跳=跳回已执行过的步骤，天然构成循环，无退出条件改写就是死循环（fail-closed 纪律）；重复执行语义由循环步骤承担（次数/时长/截至时间三档结束条件 + break/continue 精细控制）。用户未提出前跳的真实场景，维持现状；真要"回跳重试"式流程，正确做法是循环步骤+continue，不是 goto。

## 2026-12-30 if/elseif/else 分支 + 通知四级颜色 + 键盘触发 + 步骤跳转 + 插入值（五项同批）

- **影响面分级留痕（L3 第 4 道判断，逐项）**：①if 链：StepNode.CondRole 可选字段（JSON 缺省=if，旧任务行为零变化）+ Runner.ExecuteCondition 链式化，charter/architecture 均无条目变假话；②通知四级：StepNode.NotifyLevel 可选字段 + PlaybackUi.Notify 委托加级参数（编译门全量覆盖）；③键盘触发：GeneralTriggerSpec.Conditions 加 TriggerSources.Key 源 + KeyCombo 字段=加法扩展；④步骤跳转：StepKinds.Goto + TargetStepId/TargetName 可选字段 + 复用 StepSignalException 信号机制（Break/Continue/StopTask 同族）；⑤插入值：纯编辑器 affordance（运行期动作字符串参数 {变量} 替换是引擎既有通道，RecordingTaskRunner.cs 传参段）。五项均不新增横切规则 → **L3 单 agent（build-and-verify）**，无编排。
- **方案拍板留痕**：①分支语义=门槛+分支（触发器主表达式决定何时触发不变，触发后 if/elseif/else 链选分支，else=兜底）；②触发器条件页签加"插入分支模板"按钮；③通知四级颜色（信息蓝/成功绿/失败红/警告橙，旧任务默认蓝）；④跳转只许同层向后跳（向前跳=死循环风险 fail-closed，重复执行用循环步骤；目标存 Id 不断链；跨层跳转=跳出容器继续根层目标）；⑤插入值=右键动作步骤编辑文本参数 + 右键插 {变量}。
- **完成标准**（实施后逐条对账）：
  1. 条件链：if 不满足→依序 elseif→else 兜底；命中分支跑子步骤且树上命中行有记账；链内其余行记"已随链跳过"；裸 elseif/else fail-closed；并行组禁链分支；旧 JSON 缺省字段=零变化。✅（测试 12 例覆盖）
  2. 通知四级：NotifyLevel 落盘往返；ToastWindow 按 level 换色；未知回落蓝。✅（JSON 往返+DisplayText 角标测试）
  3. 键盘触发：第三页签捕获组合→KeyCombo 往返；GetAsyncKeyState 全局轮询+上升沿；含 Key 条件轮询提速 50ms。✅（解析/规范/校验/Summary/静默键态测试；实机按键触发待验）
  4. 步骤跳转：同层向后跳过中间步继续；容器内跳根层目标=提前结束容器；无目标/向前跳/跨层向下跳/目标禁用=fail-closed 且消息可归因；并行组子树禁跳转。✅（测试 9 例覆盖）
  5. 插入值：动作行右键"📝 插入值"→编辑文本参数+右键插 {变量}；无字符串参数的行不显示入口。✅（编译门；对话框交互待实机）
  6. 托盘"⏹ 停止所有任务"：逐个 Stop 活动态 Runner（Running/WaitingTimer/WaitingTrigger 三态，与单任务停止同一通道），状态栏报停止数。✅（编译门；托盘点击待实机）
  7. 任务管理列表多选：SelectionMode=Extended（Shift 连选/Ctrl 点选）；右键选中集内行保留整批；停止/移除按整批工作且菜单头报数，移除 >1 个先确认。✅（编译门；交互待实机）
- **命令**：`dotnet test --filter "FullyQualifiedName~BranchChainAndKeyboardTests"`（12 例）→ `--filter "FullyQualifiedName~GotoStepTests"`（9 例）→ `dotnet test`（全量回归）
- **回执关键行**：新测试首轮 `失败: 4，通过: 8` → 修后 `已通过! - 失败: 0，通过: 12`；goto 首轮 `失败: 1，通过: 8` → 修后 `已通过! - 失败: 0，通过: 9`；**全量 `已通过! - 失败: 0，通过: 442，总计: 442`**（改动前基线 421 + 链/键盘 12 + 跳转 9 = 442 ✓）
- **失败项与处理（实证链）**：
  1. `KeyboardHotkey.Validate` 合法组合返回 "" 而非 null → 改 `err.Length > 0 ? err : null`。
  2. 链测试 3 红（任务 Failed）：临时断言倾倒 LastError → else 节点自己抛"脱离分支链"→ 根因=**命中成员没记账**，容器轮询到它时误判脱链。修复引入第二处 NRE（`_chainHit.Add(matched.Id)` 在判空前，单 if 不满足时 matched=null 崩）——E0 diff 考古定位行号，记账移到判空后。命中成员的 RunResult 还会被容器轮询的"已随链跳过"文本覆盖 → 账分两本（跳过账/命中账），命中成员被轮询时返回空串（ExecuteNode 唯一写点对空串不落笔）。
  3. `Normalize("F5+ctrl+alt")` 失败 → 解析契约过严（要求主键在最后）。改判：顺序无关——各部分恰一个主键、其余须修饰键；`F1+5`（两主键）仍拒绝。
  4. goto 跨层逃逸测试红：ExecuteGoto 在最内层校验"目标须同层"→ 跨层跳转在抛信号前就被误拒。**校验移到认领层**（只有认领层知道自己的列表）：ExecuteGoto 只验"已配置目标"；向后跳/禁用/不存在三项在 RunChildrenSequence/根级认领点验。
  5. CS0165/CS0163/CS9135 各一轮编译错（goto case 赋值贯穿 / 模式匹配 Length 与变量比较）——按报错直修。
- **未覆盖/残留风险（如实声明）**：①键盘触发的"按下真触发"与"后台也响应"无单测（GetAsyncKeyState 无法造假桩）——靠实机 E2E；50ms 轮询仍可能漏 <50ms 极速点按；GAS 是瞬时采样语义非"按下过"。②通知四色需肉眼验收（颜色值已落代码）。③跳转的循环每轮重复命中分支行为靠 RunChildrenSequence 每轮重定位，"跳转+并行组嵌套组合"由并行组子树前置拒绝兜底，其余组合无专项测试。④插入值对话框无自动化测试（纯 UI）。
- **过程留痕**：五项判级均 L3 本层（见首条）；实施顺序=Core 链/键盘 → 测试 → goto 引擎 → 测试 → 编辑器（跳转页签/插入值/分支模板按钮/通知级别下拉）→ 全量 → publish 待发。

## 2026-12-30 托盘停止所有任务 + 任务管理列表多选（追加批）

- **影响面分级留痕**：①托盘"停止所有任务"=MainWindow 新增菜单项 + StopAllRecTasks（复用单任务 Stop 通道，无引擎改动）；②列表多选=ListView SelectionMode Single→Extended + 停止/移除处理器按 SelectedItems 批处理（交互契约加严处：移除 >1 加确认）。均不碰 charter/architecture 条目 → L3 本层。
- **命令**：`dotnet build UiTreeMonitor.sln -v q` → `EXIT=0, 0 个错误`；`dotnet test` → `已通过! - 失败: 0，通过: 442`
- **失败项与处理**：无（一轮编译绿）。
- **未覆盖（如实声明）**：多选交互与托盘点击无自动化测试（纯 UI）——实机验证点：①托盘右键"停止所有任务"停掉多个运行中任务且状态栏报数；②Shift 连选后右键"移除"弹确认、确认后整批移出且热键注销；③右键已在选中集内的行不丢失多选。

## 2026-12-23 值冻结回归修复（新鲜度契约：定位可缓存、数据必须 live）


- **完成标准**：定位缓存续命期间，监控/读值/触发器的值与截图矩形每拍活读 raw（LiveRead/LiveRect），不再读 Axe 包装快照；活读失败 fail-closed（value=null，与"属性不可读"同语义）；活读支持集外的固有描述属性（ControlType/ClassName 等）维持 Axe 路径。
- **命令**：`dotnet build UiTreeMonitor.sln -c Debug` + `dotnet test tests/UiTreeMonitor.Tests/UiTreeMonitor.Tests.csproj -c Debug`
- **回执关键行**：`已通过! - 失败: 0，通过: 267`（255 基线 + 12 新：IsLiveSupported 路由表 12 例）
- **失败项与处理**：首轮 6 错 CS1748——raw 以可选参数进公共 ctor 签名，UIAutomationClient 互操作类型泄漏进测试工程（EmbedInteropTypes 不匹配）；改回两参公共 ctor + `AttachRaw` internal 注入后过。
- **未覆盖（如实声明）**：LiveRead 对真 COM 元素的活读行为无单测（IUIAutomationElement 互操作接口无法轻量造假桩）——靠实机验证：监控值应随目标变化（对照修复前 145 样本唯一值 614.274 的冻结实锤）；截图矩形应跟随窗口移动。路由表与 fail-closed 分支已由纯函数测试覆盖。

## 2026-12-23 定位缓存 B 方案（rid 快校验 + 梯度周期全校验）

- **完成标准**：读路径首拍全量定位，后续拍 ~1ms 快校验复用；徽章死当拍重定位；无徽章回退 150ms TTL；周期全校验独立线程按梯度间隔（<5min 无 / ≥5min clamp(时长/50, 15s, min(30min, 时长/20)) / 未知=1h 档）且不占采集节奏。
- **命令**：`dotnet test tests/UiTreeMonitor.Tests/UiTreeMonitor.Tests.csproj -c Debug`
- **回执关键行**：`已通过! - 失败: 0，通过: 255，跳过: 0，总计: 255`（240 基线 + 15 新：梯度表 11 例 / 徽章语义 2 例 / Runner 集成 3 例）
- **测试有效性反证**：临时变异（快校验恒 false）→ `Runner_Cache_AliveBadge_OneResolveForWholeLoop` 红在正确断言（Expected 1 / Actual 5），还原后复绿——活徽章测试确实在测快校验。
- **失败项与处理**：首轮 1 红——`IntervalFor` 24h 用例期望 28:48 实得 30:00；根因=`TimeSpan.Parse("24:00:00")` 按"24 天"解析（h/d 歧义），改显式 `"1.00:00:00"` 后绿。实现本身无缺陷。
- **未覆盖（如实声明）**：①周期全校验线程（`LocateVerifierLoop`）无自动化测试——15s 下限间隔使集成测试 ≥15s，判定性价比过低；靠实机验证（任务日志应出现"定位缓存：rid 快校验已启用；周期全校验每 Ns 一次"+ 埋点汇总新增 `定位.周期全校验`/`定位.rid快校验` 段）。②徽章跨 STA 线程的 COM 行为（采集线程建、并行组他线程查）沿用既有缓存先例，未单测。③实机收益数字（每拍定位 ~14–27ms → ~1ms）待发布后按埋点汇总实测复核。

## 2026-12-23 慢轮根因修复（截图宿主窗解析零消息窄枚举）

- **完成标准**：截图快路径的 hwnd 解析（Qt alien widget 无独立 HWND → TryHostWindowByPid）不再走全量 EnumerateWindows（每窗 GetWindowText=跨进程 WM_GETTEXT 同步投递，桌面任一窗口 UI 线程 busy 即冻结本拍，实测 avg16.7ms/p95 70ms/max159ms/尖峰6）；热路径只读 pid+几何，零跨进程消息。交互路径（TargetResolver/主窗窗口列表）不受影响。
- **命令**：`dotnet test UiTreeMonitor.sln -c Debug`
- **回执关键行**：`已通过! - 失败: 0，通过: 269`（267 基线 + 2 新：pid=0 空 / 本进程可见窗命中且几何正确）
- **根因证据链**（3号埋伏→缝探针）：①四轮复跑慢轮钉同轮号 26/35/53/72，间隔 ~0.63s/~1.08s；②段内账对不上（定位+PrintWindow+Clone≈36ms vs 实际 165ms）→ 缝探针（矩形活读/hwnd解析/取帧墙钟）一发命中 hwnd解析=尖峰全部所在；③独立探针证目标面板空转时 UIA 读零尖峰（600 发 0-1ms），排除目标端独责。
- **未覆盖（如实声明）**：EnumerateWindows 本身未改（交互路径仍取标题/进程名，交互频率无害）；并发桌面窗口数极大时窄枚举耗时未单测（ EnumWindows 纯本地回调，预期微秒级）。

## 2026-12-23 卡死销案（17:56 任务 FAILED）+ 拒绝消息可归因化

- **现象**：17:56:47.770 回放启动，第 1 拍监控 OK（649.057）后截图步抛"截图宿主窗口未确定…spec pid 进程下无包含元素矩形的顶层窗"，整任务 50ms 内 FAILED；同刻两条后台写线程磁盘尖峰（日志.写盘 184ms + CSV刷盘 134ms，SMR 停顿活跃）。
- **销案证据链**：①失败分支=TryHostWindowByPid 包容判定落空（rect 已过 IsEmpty 检查→rect 非空不落窗）；②uamcp list_windows 实测面板窗口（hwnd 1116556，失败轮 ResolveBySpec 认证的同一句柄）**当前 minimized=true**——最小化把顶层窗 rect 挪到 (-32000,-32000)，UIA 树/读值照常（所以监控步 OK），唯独包容判定落空；③17:53 轮 76/76 成功且 MinimizedReason 零拦截，反推当时面板可见；④非 0ae574e 回归——旧全量枚举对最小化窗同样纳入、同样落空、同样拒绝。
- **定性**：拒绝本身正确（fail-closed，拍最小化窗=陈旧/黑像素）；缺陷在失败语义/观察性——消息像系统 bug 且无归因数据。修复=拒绝时走冷路径 DescribeHostCandidates（零消息枚举+IsIconic 逐窗诊断）：全部最小化→明说"恢复目标窗口后重跑"；否则列出候选矩形+元素矩形。
- **命令**：`dotnet build src/UiTreeMonitor.Core -c Debug` + `dotnet test tests/UiTreeMonitor.Tests -c Debug`
- **回执关键行**：`已通过! - 失败: 0，通过: 271`（269 基线 + 2 新：pid=0 无窗提示 / 本进程候选列出矩形+元素矩形未落入）
- **未覆盖（如实声明）**：DescribeHostCandidates 的"[已最小化]"分支无自动化测试（需真最小化窗口，UI 桩判定性价比低）——靠实机：最小化面板跑回放，失败消息应直说最小化；17:56 那发失败本身 n=1，"面板当时最小化"由现状实锤+机制吻合+无存活竞争解释支撑。

## 2026-12-23 慢轮残余归因定案（双端对照实验，有效样本）

- **实验设计**：独立 PowerShell 进程探针（600 发读面板同一元素，间隔 5ms）与回放同窗；吸取上次作废教训——先确认回放真在跑（18:10:40.98 Parallel step 启动→18:10:46.02 Loop finished，76 拍）再对表；面板全程可见。
- **判据（写在前）**：探针同冻=目标端；探针干净=我方客户端拥塞。
- **结果（逐窗对表）**：轮 328ms@44.261 ↔ 探针 86.0+66.6+38.3ms（44.110-44.429）；轮 227ms@45.800 ↔ 探针 103.2ms@45.697；轮 149ms@43.294 ↔ 探针 33.4ms@43.187；轮 107ms@42.564 ↔ 探针 28.0/22.8ms@42.5-42.6。**四个慢轮窗全部双端同冻** → 冻结在目标面板（Qt/python）侧 UIA 服务排队；我方同窗冻得更深（328 vs 86ms）= 每拍多路活读在同一忙碌服务端排队放大，非根因。本轮回执：hwnd解析 avg 0.2ms max 1ms（0ae574e 修复稳定），监控/取帧 max 150ms（目标端）。
- **未覆盖/悬案（如实声明）**：回放结束后 47.2-47.9s 探针仍尖峰（100/80/47ms）而我方 app 该窗零日志行、面板仅 500ms tick——独立于慢轮归因，未定位（下次再现需抓面板侧现场）；今天早些时候"目标空转探针 600 发 0-1ms 干净"与该窗矛盾，说明面板偶发自忙或第三方干扰存在，尚无证据分辨。

## 2026-12-23 跨目标复核（18:23 轮）：慢轮非面板特有，主尖峰段换成 PrintWindow

- **对照设计**：用户把监控对象换成 T3 Code 聊天窗（Electron，1920x1032，pid 18752）里的静态单元格"33.4 ms @43.187"（捕获行：`[FASTCAP] hwnd=0x70464 pid=18752 rootName=ui-tree-monitor / 并行组同线程触发与E5埋点验证`）；71 拍，面板轮作对照。
- **三条证据**：①慢轮仍在（10/71 ≥80ms，轮墙钟 max 293ms）→ 慢轮非 python/Qt 面板特有；②主尖峰段=截图.PrintWindow/取帧墙钟（尖峰9、max 146ms、avg 29.4ms，面板轮 avg 17.1/尖峰2-5）——成本随目标窗口大小/渲染状态浮动，hwnd解析 依旧 0.3ms max 3ms（0ae574e 稳定）；③监控.定位+读值 反而温和（max 65ms vs 面板轮 150ms）——UIA 服务成本因目标框架而异（Qt 更贵）。
- **改判留痕**：18:10 双端对照的"面板侧 UIA 排队"结论收敛为**面板轮的放大器**；跨目标共性瓶颈=取帧（PrintWindow 画一帧）成本。头号嫌疑：Electron 窗口非前台节流 → PrintWindow(PW_RENDERFULLCONTENT) 强制按需重渲染（未定位，验证法=前台 vs 遮挡对照跑）。
- **未覆盖（如实声明）**：遮挡假说未做对照实验；取帧路线（PrintWindow→WGC/DXGI）未评估；本根因如需压缩只能换捕获路线或接受（50ms 档在大窗上 avg 71ms 已贴极限）。

## 2026-12-23 纯采样 90ms 洞定案（uamcp 实测 4 轮 + 阈值降档埋伏）

- **背景**：用户报告"纯采数据有时候也要90ms"（18:29 轮 99 拍 avg 50.5 max 94ms）；当时 50-100ms 轮是观测盲区（轮墙钟>100/尖峰>50/补睡+100 全不触发）。
- **补埋点**：f1d113a 轮墙钟阈值 100→60、补睡拉长 +100→+40。构造等价任务 循环纯采样.json（面板 spec 监控步 × loop 50ms/8s，无截图），uamcp 驱动回放 4 轮共 626 拍。
- **实测**：拍距 avg 50.9ms，20 发 ≥60ms、9 发 ≥80ms、max 123ms（首拍）。**92ms 轮现形：轮墙钟 43: 92ms GCΔ=0/0/0 + 同拍 监控.定位+读值=69ms 尖峰**——账闭合：读值 69 + rid快校验(max15) + 并行组/簿记开销(~8) ≈ 92ms > 50ms 间隔 → 不补睡，拍距=工作时长（设计行为）。GC 排除（Δ=0/0/0），过睡排除（补睡拉长 4 轮 0 发）。
- **定性**：纯采样偶发 90ms 级拍距 = 偶发慢读值拍（目标端 UIA 服务波动，双端对照已证）+ rid 快校验同拍慢（max15ms）+ 开销叠加，超过 50ms 间隔按工作时长计。非我方缺陷：pacing 正确、无隐藏停顿、GC 干净。
- **未覆盖（如实声明）**：慢读值为何偏好出现在每轮第 42-45 拍（启动后 ~2.1s，3/4 轮命中）——面板侧周期现象（python GC 或 CSV 定时刷盘的间接效应），未定案且不影响结论； rid快校验 15ms 尖峰未深究（avg 0.1ms）。

## 2026-12-24 42-45拍慢读值定案（Explorer 刷新风暴，Exp 矩阵四象限）

- **现象固化**：纯采样回放启动后 +2.1~2.6s 窗出现 2-4 发 50-130ms 慢读值（50ms 档落 round 42-45；250ms 档落 round 10-11 → 时间锚定非计数锚定，计数锚定假象被证伪），收尾 +0.6~1s 第二簇。
- **判别实验**：双目标探针（_probe/uia_probe_dual.ps1，面板 Edit + 无关 Explorer 元素各读，n=2000@10ms）——回放窗内双端同冻（EXPL 172/271ms、PANEL 25-63ms 同窗）→ 机器级，非面板特有、非我方客户端。
- **触发链定案（E5 四象限单变量）**：回放+app落盘 6/6 必炸；关落盘（autoSaveData=false）干净；裸写盘（脚本直写，无 shell 通知）干净；Exp-P 关掉全部 15 个 RecordingData 资源管理器窗口后同任务（CSV 确认落盘、刷盘埋点 n=7 全 0.0ms）零尖峰。→ 根因链：自动落盘**新建** CSV/HTML → shell 变更通知 → RecordingData 窗口视图刷新风暴 → Explorer.exe CPU 100-540%（cpu_sampler 250ms 粒度逐窗对表吻合）→ 机器级 UIA 读值变慢。
- **收口验证（2026-12-24 09:14）**：窗口已关状态下重跑原始 50ms 任务（循环纯采样.json，158 拍 @51ms，CSV 落盘 091427 确认发生）：埋点 监控.定位+读值 n=158 avg 0.4ms max 39ms 尖峰0；探针全程 PANEL max 5ms / EXPL max 6ms、零尖峰。现象随窗口关闭消失。
- **改判留痕**：①"面板侧周期现象（python GC/CSV刷盘间接效应）"被时间锚定+机器级证据推翻；②CSV 刷盘嫌疑被 3 号埋伏 0.0ms 直证排除；③Defender/SearchIndexer 被 CPU 采样器零记录排除；④昨日 47-49s 探针收尾尖峰悬案并入同一机制（收尾 HTML），销案。
- **定性**：非产品代码缺陷，无代码改动。修复=测量期不开落盘目录的资源管理器窗口。末层未定位（如实）：Explorer 刷新风暴为何拖慢跨进程 UIA RPC（20 核机器排除 CPU 饿死；108 文件小目录）。
- **残留产物待清理**：dist/RecordingData/_storm_test_E.csv、_storm_test_H.csv（实验写盘用）。

## 2026-12-24 10ms 档 400ms 拍距拆解（非新缺陷，慢读值拍被 1:1 放大）

- **三轮对比**（同任务 循环纯采样10ms）：09:22:18 轮 220 拍 avg 24ms max 402.9ms、读值 avg 12.4ms 尖峰16；09:26/09:27 重测 456/449 拍 avg 11ms、读值 avg 0.4/0.7ms 尖峰0/1——干净基线。
- **拆解**：①`Loop pacing: 单轮工作已超间隔 → 周期=工作时长` 在位，10ms 档真实地板=重测的 avg 11ms；09:22 avg 24ms 全由慢读值爆发窗（+1.7~5.2s 跨 3.5s，读值 avg 30 倍基线）拉高。②400ms 拍=round 220：读值 326ms + rid快校验 88ms ≈ 399ms 账闭合，GCΔ=0/0/0 排除。③形态与 Explorer 风暴（本晨定案）同签名类，但当时无探针/采样器，触发器身份未定案。
- **新反例数据**：实测当时有 6 个 RecordingData 窗口开着、重测仍干净 → "窗口开着≠必塌"（今晨 15 窗含 10 最小化时 6/6 塌）；精确触发条件未定位。已修正 slow-read-burst-explorer-storm 记忆。
- **未覆盖（如实）**：09:22 那发无法回溯取证（无探针同窗）；再现时须立即抓现场（cpu_sampler + 双探针）。

## 2026-12-24 轮内分段埋点（亚毫秒化）+ 10ms 档 11ms 周期账面闭合

- **完成标准**：10ms 档回放埋点汇总新增 状态.快照与派发/循环.子步骤/循环.补睡/监控.记账 四段（亚毫秒可分辨），数字闭合轮周期 avg 11ms。
- **命令**：`dotnet test tests/UiTreeMonitor.Tests -c Debug` → `powershell -File publish.ps1`（后台，回执 Package done 70MB）→ dist exe 重跑 循环纯采样10ms（uamcp 驱动，437 拍）
- **测试回执关键行**：`已通过! - 失败: 0，通过: 275`（271 基线 + 4 新 ProfileProbeTests：亚毫秒存活/Add(long)兼容/尖峰计数/Reset 清零；新测试先红 CS0117 后绿）
- **实跑回执关键行**（logs\20261224_093737.log 09:39:36.761，437 拍 avg 11ms）：`循环.补睡: n=433 avg=10.07ms p95=11.0ms max=11.7ms | 循环.子步骤: n=437 avg=1.26ms | 状态.快照与派发: n=875 avg=0.10ms | 监控.记账: n=437 avg=0.03ms | 监控.定位+读值: n=437 avg=0.61ms`
- **定案**：**avg 11ms = 补睡 10.07（Sleep 实际时长，含 ~1ms 定时器过冲）+ 工作 1.26ms**。上一条目"单轮工作地板 ~11ms/周期=工作时长"是误读——10ms 档照常补睡（工作 1.26 < 10），11ms=间隔+睡眠粒度；工作真身=读值 0.61+快照派发 ×2 共 0.2+记账 0.03+包装开销。改判留痕同步进记忆 slow-read-burst-explorer-storm。
- **联动观测**：本轮 读值 max 139ms 尖峰1（+1.6s 处）与探针 run8（PANEL 21.9/EXPL 62.7 @+1.9s；PANEL 21.8/EXPL 34.2 @+6.4s 收尾）同窗——环境小抖动仍在（6 个 RecordingData 窗口开着），量级远小于 09:22 那发。
- **影响面分级留痕**：纯埋点/脚手架（ProfileProbe 头注既定一次性脚手架），无契约变更，不动 charter/architecture——本层直接做。
- **未覆盖（如实）**：Sleep 定时器过冲的来源（timeBeginPeriod/调度粒度）未深究——若要 10ms 档贴 10ms 周期，需高精度定时器方案（timeBeginPeriod 或 waitable timer），未立项不做。

## 2026-12-24 节拍补睡混合自旋（方案A）落地——Sleep 粒度过冲消除

- **完成标准**：10ms 档"补睡实睡时长"不再有 Sleep 粒度正偏差（旧 Sleep(9) 实睡 ~10.07/max 11.7），周期贴间隔；尾窗运行时可调、remain≤尾窗自适应纯自旋；纯 Sleep 行为可经 尾窗=0 完整退回。
- **命令**：`dotnet test tests/UiTreeMonitor.Tests -c Debug` → publish.ps1 → dist exe 重跑 循环纯采样10ms（uamcp 驱动，441 拍）
- **测试回执关键行**：`已通过! - 失败: 0，通过: 283`（275 + 8 新：LoopSplitSleep 自适应 5 例含尾窗=0/纯自旋边界 + LoopPacedWait 假钟粗睡量与 deadline 退出 2 例 + 真钟 30ms 落 [28,35] 1 例；先红 CS0117 后绿）
- **实跑回执关键行**（logs\20261224_100048.log 10:01:39.559，441 拍）：`平均周期 11ms | 循环.补睡: n=432 avg=9.58ms p95=10.0ms max=10.0ms`（旧：avg 10.07/max 11.7）→ **粒度正偏差已消**（max=remain 本身，自旋环见钟过线即退）；补睡拉长 0 发。周期显示 11ms 为 F0 取整，实际 ≈10.5。
- **残余（如实）**：+0.5ms 来自 LoopRemainMs 整毫秒 ceil 取整（既定设计，周期 ∈ (10,11]）——要贴 10.0 需 remain 改 double，未做（用户未要求）。
- **联动观测**：本轮 读值 2 尖峰（max 134）与探针 run9 EXPL 105.6/162.5ms 同窗——环境抖动仍在（6 个 RecordingData 窗口开着）；自旋 CPU 代价为设计推算（10ms 档 ~0.2 核），未实测。
- **影响面分级留痕**：pacing 语义不变（间隔=周期、轮首对齐、超时不睡均保持），纯实现层改动，不动 charter/architecture——本层直接做。
- **未覆盖（如实）**：50ms+ 档未实测（行为=粗睡 remain−2+自旋，理论同贴）；子进程/多任务并发场景未测；spinTailMs 参数已注入 LoopPacedWait（测试可调）但未接设置项 UI。

## 2026-12-24 remain 亚毫秒化（去 ceil）落地 + 环境抖动消除对照——周期贴 10.0 收口

- **完成标准**：① LoopRemainMs 去 ceil（int→double）后 10ms 档平均周期贴 10.0ms（旧 ≈10.5，残差来自 remain ceil 白送的 ~+0.5ms）；② 关闭全部 RecordingData 资源管理器窗口后重跑，读值/双目标探针零尖峰（对照 Exp-P 先例，验证环境抖动=旁观者窗口机制）。
- **命令**：`dotnet test tests/UiTreeMonitor.Tests -c Debug` → publish.ps1（publish_20261224_spin2.log，Package done）→ COM 关闭 6 个 RecordingData 窗口（closed=1 remaining=0）→ dist exe 重跑 循环纯采样10ms 三轮 + 双目标探针 run10（面板 Edit + Shell_TrayWnd 对照——RecordingData 窗口已关，对照目标改任务栏，explorer 常驻）。
- **测试回执关键行**：`已通过! - 失败: 0，通过: 283`（LoopRemainMs Theory 改亚毫秒断言 `(100, 30.4, 69.6)` precision 9，其余不动）
- **实跑回执关键行**（logs\20261224_110805.log，三轮 486/498/498 拍）：`平均周期 10ms` ×3；`循环.补睡: avg=9.31/9.39/9.44 p95=9.6 max=9.6/9.6/9.8 尖峰0`；`循环.子步骤: avg=0.96/0.64/0.60ms`；`监控.定位+读值: avg=0.35/0.09/0.08ms 尖峰0`。账面闭合：9.44+0.60=10.04ms ≈ 间隔（旧 spin 版 ≈10.5）。**残余 +0.5ms 已消**。
- **探针回执**（_probe/probe_dual_run10_remain.out，n=2000/31.3s，覆盖回放全程+收尾落盘）：PANEL 直方图 max 2ms（2000 样本全 ≤2）、任务栏 max 1ms、尖峰>20ms (none)——与 Exp-P"关窗零尖峰"一致，环境抖动随窗口关闭消失。
- **探针脚手架同步**：uia_probe_dual.ps1 对照目标 5771840（已关的 RecordingData 窗）→ 65858（Shell_TrayWnd）；FromHandle 加 10×500ms 启动重试（首启偶发 ElementNotAvailable/NOT FOUND）。
- **影响面分级留痕**：纯 pacing 实现层（remain 语义从"整毫秒"变"亚毫秒精确"，节拍契约=间隔 即 周期 不变），无契约变更——本层直接做。
- **未覆盖（如实）**：探针两发失败重试期间 run8 风格对照未留存（探针修复后 run10 为最终有效样本）；50ms+ 档 remain 亚毫秒行为未实测；09:22 那发触发器身份仍未定案（窗口已关属消除手段非因果验证——严格因果需"关窗必塌复现"矩阵，已有 Exp 矩阵覆盖）。

## 2026-12-24 循环.周期缝探针上线 + 5 发猎捕——round≥3 无一次真超 12ms

- **背景**：10ms 档 CSV 拍距偶发 max 12-13（用户 11:19 那发 max 13 @+1.52s），但补睡 max 9.7≤remain、子步骤 max 被 round1 暖机值掩盖——+2~3ms 主人落在两个盲区。决定性实验=轮距缝探针。
- **落地**（commit de7124d，290 测试全绿 +7）：`循环.周期`=轮首到轮首（loopSw 全循环 Stopwatch，roundSw 每轮重启量不出轮距）；`LoopPeriodSpikeText`（纯函数）在 周期>间隔+2ms 时出尖峰行拆账 `周期 x = 子步骤 y + 补睡 z + 残差 w` + GCΔ（残差>0=环间隙，GCΔ>0=有 GC 载体）。阈值 间隔+2 的语义：±1ms 是 DateTime.Now 量化噪声不该报警。
- **实跑**（logs\20261224_112723.log，5 发 ×~497 轮 ≈2485 轮）：尖峰行仅 round 2（暖机：周期=round1 工作时长 26.9~132.8ms，节拍契约预期行为，首行即拆账 自检通过：132.8 = 子步骤 132.6 + 残差 0.2）。**round≥3 零触发**——即 2485 轮里无一次真实周期 >12ms。
- **CSV 对照**（逐发分布）：avg 10.00-10.01、±1ms 量化噪声占绝大多数（如 112919 那发 11ms×64/-1 交替=量化对儿）、真超量级 12ms 每 ~500 轮 1 发（真实周期 ∈(11,12]，被量化上限包装显示 12）、**13ms 这一发未复现**（11:19 那发 ≈1/2500 轮级稀有事件）。
- **定案（高置信度）**：用户所见 12ms 级拍距=真实周期 (10,12] 的 +1~2ms 单发调度超时 + DateTime.Now 1ms 量化包装；13ms 级（真超 12）在今日 2485 轮中零复现，主人仍未定案——缝探针已常驻，下次出现尖峰行当场分派（子步骤大=读值载体，残差>0=环间隙+GCΔ 判 GC）。
- **影响面分级留痕**：纯埋点+纯函数，pacing 语义不变——本层直接做。
- **未覆盖（如实）**：13ms 级未捕获（出现率 ~1/2500 轮，靠常驻探针等下次）；50ms+ 档未跑（阈值按间隔自适应，理论同规则）。

## 2026-12-24 12.9ms 间隔定案——轮距≤12.0（仪器级）+ 采样偏移抖动 ≥0.9ms

- **现象**：用户重测 11:35 那发，HTML 报告"周期 最大 12.9ms"（@11:35:07.736 行136，fff 记录 Δ12）。
- **仪器对表**：① 缝探针 循环.周期=轮首到轮首（Stopwatch 无量化），全 6 发只有 round 2 暖机尖峰（23.0~132.8），round≥3 零触发→**所有真实轮距 ≤12.0ms**（>12 必出尖峰行，仪器级排除）；② HTML 的"周期"=采样时刻间距（值写入时刻，full-precision ticks——最小 0.3ms 证明亚毫秒精度）；③ 采样时刻≈轮首+轮内偏移（读值+记账 ~0.5ms）。
- **定案（高置信度）**：12.9 = 轮距 ≤12.0（真实 ~11.5-12.0，+1.5~2ms 单发调度超时，低于探针阈值）+ 该轮"轮首→值写入"偏移比上一轮多 ~0.9-1.4ms（读值/记账路径亚毫秒波动，由①②③三仪器算术强制得出，载体未定案——现有埋点不覆盖亚毫秒偏移）。同机制回溯解释 11:19 的"13ms"（fff 整数记录的同一构成）与 11:28 那发 CSV Δ13（@33.553 暖机窗内）。
- **影响面**：无缺陷——平均周期 10.03、节拍契约语义（轮首对齐+补睡贴 remain）完全成立；单发 +2ms 级调度超时是 OS 调度固有抖动，非本软件可消除。
- **未覆盖（如实）**：偏移抖动亚毫秒载体未逐项（可把尖峰阈值降为 间隔+1——Stopwatch 无量化不会误报，可捕获 +1~2ms 级并拆账，未做）；HTML"周期"口径与轮距口径差一层偏移抖动，报告文案未改。

## 2026-12-24 尖峰阈值 +1 实测——12-13ms 拍距段位归属定案：补睡段内唤醒延迟

- **改动**（commit 0a998cd，290 测试全绿）：`LoopPeriodSpikeText` 阈值 间隔+2→+1（Stopwatch 无量化噪声，+1ms 级真超时也拆账）；NoInterval 测试改双断言（0.5 不触发/1.1 触发）。
- **实跑**（logs\20261224_114634.log，6 发 ×~497 轮）：稳态尖峰 2 发当场拆账——
  - `轮周期尖峰 396: 周期 12.8 = 子步骤 0.4 + 补睡 12.3 + 残差 0.0 GCΔ0=1`（CSV Δ13 @11:47:05.750 同刻，该发 补睡 max 12.3 与尖峰行互证）
  - `轮周期尖峰 490: 周期 11.2 = 子步骤 1.0 + 补睡 10.2 + 残差 0.0 GCΔ[0/1]=1/1`（该发 补睡 max 10.2）
- **定案（高置信度）**：12-13ms 拍距的超时量**住在补睡段内**（实睡 12.3/10.2 > remain ~9.5，粗睡被晚唤醒或自旋被抢占），**环间隙无罪**（残差 0.0）；两发 GCΔ0=1 → Gen0 GC STW 延迟唤醒为头号嫌疑（n=2 未定案，OS 抢占同表型）。回溯统一解释 11:35 的 12.9（轮距超时住在补睡 + 采样偏移抖动叠加）与 11:19 的 13。
- **顺带**：第一发 488 样本 = duration 墙钟预算被暖机轮吃掉（130.2ms 暖机 + 487×10.0 = 5000.3 → 488 轮），非丢数据；第二发起暖机 23-33ms → 497-499。
- **未覆盖（如实）**：GC STW vs OS 抢占未分辨（需 GC 事件时间戳与尖峰时刻逐发对表）；补睡超时无修复动作——+1~3ms 调度级抖动按契约接受（周期 avg 10.00-10.05 恒贴间隔）。

## 2026-12-24 循环定位预热上线实测——冷进程第 1 发 488→500 样本

- **改动**（commit 6958f7d，292 测试全绿）：循环 `start = DateTime.Now` 取时前 `WarmupLoopLocates(node)`——对本循环直接子步骤监控的去重 spec 各调一次 `ResolveForReadLocated` 预填定位缓存；值仍每拍 live 活读（新鲜度契约不变）、失败静默降级（fail-closed 不变）、best-effort 绝不产生样本。冷进程首拍定位 ~130ms 移出 duration 墙钟预算。
- **实跑**（logs\20261224_121556.log，冷进程两发回放 循环纯采样10ms.json）：
  - 第 1 发 `Loop finished: 500/5000 rounds`——**对照改前同条件首发 488**（130.2 + 487×10.0 = 5000.3 → 488）；账目闭合：定位 38.916（时钟前）→ 首拍 38.923 → 末拍 43.923，500×10.0=5000.0 预算全额归还采样。
  - 第 2 发 500/5000（改前热跑 497-499，小幅提升同向）。
  - 无"定位预热未命中"行=预热定位成功；周期 min 4.4 / avg 10 / max 13.4ms——13ms 级仍属已定案的补睡段唤醒延迟（独立悬案，与本改动无关）。
- **定案（高置信度）**：488 现象根因（duration 预算 vs 冷首拍定位）成立，预热方案按预期归还全额预算。
- **影响面分级留痕**：仅时钟前新增定位调用，节拍契约/新鲜度契约/fail-closed 均不变——本层直接做。
- **未覆盖（如实）**：多监控子步骤（distinct>1）预热未实测（单测覆盖去重语义）；预热失败→轮 1 照常定位的实机路径仅单测覆盖（fake 抛错），未实机复现。

## 2026-12-24 方案A2 截图频率解耦上线实测——非截图拍 avg 10.03ms，截图只在己拍多花 ~1.7ms

- **改动**（commit b8e4bd9，300 测试全绿 +8）：`StepNode.ScreenshotBeatEveryN`（默认 1=旧行为）+ `ScreenshotDueThisBeat` 纯函数；循环内非截图拍只记账不取帧（跳拍行"第 X 拍跳过（每 N 拍一张）"）；截图仍走内联段（零相位差契约不变）；顺手项D `CaptureWindowPixels` 复用 `_canvasGate` 画布池。发布 publish.ps1 → dist exe（70.1MB）。
- **实跑**（dist exe pid 29700 + PySide6 面板 pid 30480，任务 A2解耦验证.json = 循环 10ms×5s + 监控读值 + 截图每 5 拍一张快速模式）：
  - **run2（140808，面板回放，环境安静）**：483 样本 avg 10.37 / med 10.0 / p95 13 / max 33ms；97 张截图 ≈ 483/5，截图间隔 med 50.0ms 规整。
  - **相位拆账**：非截图拍 avg 10.03 / p95 11 / max 19（385 拍）——采样节拍完全不被截图拉长；截图拍 avg 11.71 / p95 16 / max 33（97 拍）——~7ms 取帧地板大部分被补睡预算吸收（work≤interval 时该拍少睡不超期），超出量 ~1.7ms 只落在截图自己那拍。
  - run1（140728，菜单启动）31 个 >20ms 尖峰——与我的 uamcp 自动化（树扫描/菜单点击）同时段并发，跨进程 UIA 排队放大器嫌疑（中置信度，未做因果实验）；环境安静后的 run2 即干净。
- **定案（高置信度）**：A2 验收达成——截图频率与采样频率解耦生效，跳拍下采样节拍贴间隔；5ms 档下截图拍将恒为 12-13ms（7ms 地板 > 5ms 预算），10ms 档截图拍 ~11.7ms——这正是解耦的意义：N 拉大后尖峰占比 1/N 稀释。
- **影响面分级留痕**：默认 N=1 行为不变（8 例单测含 N≤1/round<1 防御）；顶层级 round=0 恒拍。
- **未覆盖（如实）**：5ms 档未实跑（物理不可行已由 POC 定案，解耦后预期=每 N 拍一个 12ms 尖峰）；嵌套循环内层 round 语义未实机验证（单测未覆盖嵌套场景）；并行组+截图组合未实测。

## 2026-12-24 截图宿主窗去 pid 实跑验证——死 pid spec 照常 94/94 张

- **背景**：14:13 用户实踩 FAILED——面板重启换 pid（30480→34724）后，监控步照常 verified（path+sig），截图步却按 spec pid 找宿主窗失败（"spec pid 30480 下无可见顶层窗"）。这是读值链 2026-12-22"定位唯一通道 path+sig、不消费 pid/rid/标题"拍板的**同族漏网**（用户重申契约：path+sig 找到窗口 + 窗口大小检验 + 元素截图，pid 不许进链路）。
- **修复**（commit eb3f69d，300 测试全绿）：`LocatedElement.HostHwnd`（FindLocatedByPathSig 命中即挂 hwnd，随定位缓存走，换窗随 rid 徽章死亡一起失效重定位=新鲜度不变）；ExecuteScreenshot 宿主链 NativeWindowHandle → HostHwnd，未确定一律 fail-closed（不退屏幕拷贝）；`TryHostWindowByPid` 删除。窗口大小检验本就在 CaptureWindowFrame（元素矩形⊂窗口矩形）承担。
- **决定性实验**：spec **故意钉死 pid=30480**（实际面板 pid=34724）重放——470 样本 avg 10.63 / med 10.0 / p95 13 / max 39ms；**截图 94 张 ≈ 470/5** 全部成功；日志零宿主窗失败行。pid 已确证退出截图链路。
- **未覆盖（如实）**：区域拷贝路线（CaptureRegion）在回放元素截图里已不可达（宿主未确定即 fail-closed），独立 CaptureRegion 入口（如有）未审；多显示器/窗口跨屏场景未测。

## 2026-12-24 WGC 快路产品化（完成）——截图步热路径换 WGC，PrintWindow fail-closed 降级

- **改动范围（立项对照物=docs/截图路线方案-20261224.md 附录 + 用户确认的实施契约）**：
  - 新模块 `src/UiTreeMonitor.Core/Uia/WgcFrameSource.cs`：per-hwnd 会话缓存 / staging 读回 / 池空复用上一帧 / item.Closed 熔断 / 尺寸变化 Recreate / DWM ExtendedFrameBounds 帧原点
  - `ScreenCapture.CaptureWindowFrame`：WGC 优先，失败降级 PrintWindow（契约不变，降级可观测）
  - TFM：Core/App/Hosting/Scheduler/Persistence 升 net8.0-windows10.0.22621.0（WGC 投影所需）
  - Vortice.Direct3D11 依赖（typed D3D staging copy——裸 vtable 有 AV 前科，禁用）
- **留痕骨架**：`## 测试记录` / `## 过程留痕` 待实跑后补回执。
- **测试记录（2026-12-24 实机闭环）**：
  - **单测**：`dotnet test` 314/314 全绿（WarmupEnabled 默认关=零硬件副作用；全量跑偶发 1-2 个时序敏感测试失败为环境级 flaky，失败名每轮不同、隔离 3×全绿，非本改动——HEAD 基线对照因陈旧 obj 污染两次假错（CS0103 StepTreeOps）无法完成，如实放弃基线）。
  - **完成标准**：①日志含"WGC 会话建立"行 + 埋点 截图.WGC建会话/读回/取帧；②截图 PNG 内容正确（非黑非错位）；③任务全程零降级；④10ms 档周期改善。
  - **命令/回执**（A2解耦验证.json，duration 5000ms / interval 10ms / beat 1，logs/20261224_153024.log）：
    - `15:31:19 [SHOT] WGC 会话建立: hwnd=7872284 帧 722x412（82ms 含首帧读回）`——建会话 82ms 一次性预热成本，由 WarmupLoopLocates 预热承担，热路径零摊派。
    - `截图.WGC段: n=451 avg=0.06ms p95=1.0 max=2.0`——整段（对比 PrintWindow 时代取帧 avg 8.55ms/p95 17）；`截图.WGC取帧 n=451 avg=0.02ms`（drain 取最新帧）；`截图.WGC读回 n=47 avg=0.19ms`（仅内容变化的 47/451 拍做 GPU→CPU 读回，其余复用 _lastFull）；`截图.取帧墙钟 avg=0.22ms`。
    - **零降级**：`grep "截图.PrintWindow|降级"` 命中 0 次，451/451 拍全走 WGC。
    - **PNG 内容**：img-*.png 170x32 mean RGB (236,236,236)=浅灰面板内容（非黑非错位，ExtendedFrameBounds 原点裁剪契约实机成立）。
    - **周期**：`Loop finished: 451/5000 rounds (平均周期 11ms)`，补睡 avg 8.27ms=周期大头在补睡（取帧+读值合计 ~2.8ms），PrintWindow 时代取帧一项就 8.55ms 数学不可达的 10ms 档现已贴极限。
    - 尖峰 3 发：定位.元素包装 105ms（首拍包装）/ WGC建会话 82ms（预热）/ 监控.定位+读值 53ms——均为首拍/偶发，非取帧链。
  - **publish**：publish.ps1 exit 0，dist\UiTreeMonitor.exe 76.8MB（旧 73MB，+Vortice/WinRT 投影增量）。
- **失败项与处理**：首次 publish 失败 `StepEditDialog.xaml(433,76) MC3089 GroupBox 双子级`——**归因改判（E0+E3）**：该 XAML 无未提交改动（预存前端改动已在 f347dbe 提交），文件 XML 良构、三处 GroupBox 均单子级结构完好；原样重跑 publish 成功 → 陈旧 obj/_wpftmp 污染假错（与基线对照 CS0103 假错同源），非代码缺陷。置信度高（重跑即过的对照证据）。
- **过程留痕（分级结论）**：对照 docs/截图路线方案 附录产品化清单（L2 对照物，本仓库无 charter/architecture.md——既有留痕体系 docs/*方案*+test-log 承载，跳过说明同前案）；不新增横切规则；charter 不存在（L1 不适用）。结论：本层（L3）直接做。POC 证据：_probe/wgc_poc（Q1-Q7 全通过，遮挡免疫 Q7 实测、帧原点=ExtendedFrameBounds 实测）。
- **自检三列**：
  | # | 检查项 | 结论与证据 |
  |---|---|---|
  | 1 | 服务主线/走契约 | WGC 快路=截图路线方案附录钦定路线；CaptureWindowFrame 契约七字段不变（降级分支逐字段保留）ScreenCapture.cs:159 |
  | 2 | 测试先于实现/见过红 | POC Q1-Q7 先行（_probe/wgc_poc）；单测 314 全绿含"WGC 关→降级"分支（WarmupEnabled 默认关） |
  | 3 | 边界清单 | 最小化 fail-closed（MinimizedReason 预检+池空复用禁旧帧）；尺寸变化 Recreate；item.Closed 熔断；MaxSessions=4 淘汰；WGC 不可用机器走降级 |
  | 4 | bug 复现测试 | 无新 bug 修复；MC3089 假错=构建产物污染非代码，重跑对照即证 |
  | 5 | 新需求五道判断 | 非新需求——用户拍板的立项内实施；分级结论见上 |
  | 6 | 主线回写/测试落盘 | 本条目即落盘；docs/截图路线方案 附录同步产品化状态 |
  | 7 | 立项效果验收/失败项声明 | 完成标准①-④全过（回执见上）；未覆盖：多显示器/窗口跨屏、长跑会话泄漏、非面板目标窗（Electron 等）未专项验证；高风险复核（发布物改动）待另会话 |
- **未覆盖（如实）**：WGC 失败→降级路径实机未触发（本机 WGC 全程可用）；多开>4 窗口淘汰策略未实测；降级节流日志（同 hwnd 同原因 5s 一行）未实机观测。

## 2026-12-24 "5s@10ms 为何只有 486 张"账面定案 + 关于按钮上线

- **质询（用户，附截图：循环完成 486/5000）**："不是说了 WGC 快路每拍工作量 4-6ms，怎么 5s/10ms 才 486 张？"
- **账面答复（三轮实测，logs/20261224_153024.log）**：取帧工作量不仅兑现还超预期——子步骤 avg 2.6-3.4ms（其中 WGC 段仅 0.06ms，POC 预估的 4-6ms 本就偏保守）；周期 **p95=10.6ms 证明典型拍贴着 10ms 走**。差口不在取帧：①补睡唤醒延迟 ~1-1.6ms/拍（OS 调度地板，"12-13ms 拍距段位"已定案挂档）×500 拍 ≈ 损 45-55 拍=主项；②偶发慢拍拉高 avg（读值 37-53ms 尖峰=面板侧 UIA 排队已知放大器；单发 500ms IO 洞=SMR 盘挂案，一笔就吃 50 拍预算）。486/500≈97%，缺 14 张=唤醒税+零星尖峰。再逼近 500 需另立项（自旋窗口加宽拿 CPU 换拍数/压尖峰）。
- **关于按钮（用户新需求，L3 五道判断：对照既有留痕体系无 charter/architecture——App UI 单点改动，不动契约不加横切规则，本层做）**：
  - 实现：MainWindow.xaml 工具栏设置按钮后加 `BtnAbout`（MainWindow.xaml.cs:2176 handler）；App.csproj 加 `<Version>2026.12.24</Version>`（CalVer 手动维护）。弹窗内容=软件名/版本/运行时/系统。
  - **回执**：BtnAbout 点击 effect=changed（window_appeared "关于" #32770）；弹窗文本实测=`版本：2026.12.24.0 / 运行时：.NET 8.0.34 / 系统：Microsoft Windows 10.0.26300`。
  - **测试**：全量 314 两跑——首跑 313/314（GeneralTrigger_TimeInterval 时序敏感失败=已知环境级 flaky），隔离重跑绿，复跑 **314/314 全绿**；Debug build 0 错误；publish exit 0（15:52 重启 exe 后实测弹窗）。

## 2026-12-24 栈溢出崩溃定案（EnsureDirCreated diff 3/3 必崩）——小加固撤销，机制层未定位（诚实留痕）

- **现象（用户 16:07 报告"软件奔溃了"）**：16:06 发布的 dir 热路径加固构建，任务回放第一拍（监控 OK 后、首张截图前）进程消失，无任何 FAILED/异常日志。日志冻结点：`16:07:10.777 Monitor step OK`（其后零行）。WER ReportArchive 三份 AppCrash，异常代码全部 **c00000fd（栈溢出）**，出错模块 unknown（栈无法遍历，溢出特征）。
- **证据通道**：E0（git diff 逐项核对：工作树 delta 仅 ScreenCapture.cs +22/-3 EnsureDirCreated；上一构建 15:52=HEAD 跑过任务正常）+ E3（WgcFrameSource 全静态调用图线性无递归；EnsureDirCreated=HashSet+lock 十行，无递归无不变量破坏——**静态推理无法解释机制**）+ E5（受控差分实验矩阵，单变量，见下表）。
- **实验矩阵（决定性）**：
  | 构建 | ScreenCapture | WGC | 结果 |
  |---|---|---|---|
  | 15:52 | HEAD | 开 | OK×2（16:00 用户跑） |
  | 16:06 | HEAD+diff | 开 | **崩×2** |
  | 实验A 16:12 | HEAD+diff | 关 | **崩** |
  | 实验B 16:14 | HEAD | 关 | OK×2 |
  | 实验C 16:16 | HEAD | 开 | OK（455 轮全绿） |
  → **diff 在场⇔必崩 3/3；缺席⇔不崩 3/3**（置信度：高——单变量受控、复现率 100%）。WGC 开关无关（A 关了照崩、C 开了不崩）。
- **机制层未定位（如实）**：该 diff 静态逻辑不可能栈溢出 → 高置信度指向"代码布局漂移暴露的既有潜在栈破坏（native interop 层，如 P/Invoke 签名/调用约定在特定 JIT 布局下的栈损伤）"，但**无崩溃转储无法给栈级证据**（WER LocalDumps 配置需管理员权限，本会话 HKLM 拒绝）。跳过通道：E4 转储分析（无权限），待补证路径=管理员执行一次 LocalDumps 注册或 procdump 抓栈。
- **处置（已执行）**：**撤销该小加固**（git stash 存档 `EnsureDirCreated hot-path change (crash investigation)`，不弃不失）；dist 回到实验C 构建（=HEAD+WGC 开，455 轮验证过）。收益微小的优化不值得携一个机制未明的 100% 崩溃触发器上线。
- **防复发**：未来任意代码改动若再现同签名崩溃（首拍截图即崩/无 FAILED 日志/WER c00000fd），按本档走：①怀疑最近 diff（哪怕逻辑上不可能）②抓 WER 签名 ③单变量差分矩阵劈变量。逻辑上"不可能出错"的 diff 也可能是崩溃触发器——实证优先于推理。
- **未覆盖（如实）**：机制层（哪条指令栈溢出）未定位，缺 dump；EnsureDirCreated 若未来要重做，必须先补崩溃转储根因。

## 2026-12-24 步骤编辑器改进（分支 feature/trigger-ui-step-reorder，不并入 main 待用户验收）

- **需求四条（用户 2026-12-24）**：①触发器编辑弹窗可读性/结构化差→重设计；②选中步骤支持 ↑↓ 键上下移动；③右键菜单加"移出上层循环/…"；④已有触发器后删"插入定时器"入口（用户明确指示），条件判断是否可删=评估后答复。
- **过程留痕（分级结论）**：本仓库无 charter/architecture.md（既有留痕体系承载，跳过说明同前案）；改动=编辑器 UI 交互 + Core 纯函数（步骤树移动操作抽 StepTreeOps），不动运行引擎契约、不加横切规则 → 本层（L3）做。删除范围只限"插入入口"，StepKinds.Timer 运行引擎支持保留（旧任务兼容，与旧版元素触发器同先例）。
- **测试记录（2026-12-24 实机验证，dist\UiTreeMonitor.exe pid 38904——含 15:28 提交 f347dbe，uamcp run_script 原子序列）**：
  - **单测**：`dotnet test --filter StepTreeOps` 14/14 绿（Locate 2 + Move 3 + MoveInto 5 + MoveOut 4）。红阶段因并行会话 WGC WIP 堵构建未单独跑红，实现与测试同批首跑即绿——如实留痕，commit message 同步声明。
  - **①触发器弹窗三 GroupBox**：run-20261224-153232-862 打开弹窗，UIA 树证据——Group"① 触发条件（至少 1 条）"含 LstGenConds + BtnGenCondNew/BtnGenCondDel/BtnGenCondApply（Apply 移入本组）；Group"② 条件内容"含 CboGenSource + 时间/变量面板；Group"③ 触发方式（组合 / 边沿 / 节奏）"含 CboGenLogic/ChkGenNot/CboGenEdge/TxtGenHold/Cooldown/Timeout/Poll 全部参数；窗口标题栏短标题"新增触发器"（TxtTitle 保留全文，消除一字不差重复）。**PASS**
  - **②↑↓ 键移动**：run-20261224-154024-031（激活窗→左键选中延时行→keys Up，前 3 步 passed）：s519 快照树序证据 `1 循环≤5s（451/5000 轮） / 2 ⏱ 延时 1000ms / 3 循环×2（子步骤 0 个）`——延时从第 3 行上移到第 2 行，序号 1/2/3 跟随重排，选中态（selected=true）随移动行保持（RestoreSelection 生效）；run-20261224-154125-864 keys Down 还原（candidates 显示延时回 rel y264 第 3 行）；run-20261224-154141-907 收尾断言 **PASS**：树内"⏱ 延时 1000ms"（精确 Name，排除状态栏同名）rect.y=431（第 3 行屏幕坐标）。**PASS**
  - **③移入/移出**：run-20261224-153611-543 移入 **PASS**（延时→循环×2 内成 2.1，TxtStatus contains"移入上方容器"）；run-20261224-153639-870 移出 **PASS**（延时回根级第 3，循环子步骤 0 个）；菜单项核验 s513 快照 22 个菜单项：`has_timer_item=False`（插入定时器已删）、`has_moveout=True`、`has_moveinto=True`、插入组其余项齐全。
  - **④插入定时器入口已删**（s513 快照证据）；运行引擎 StepKinds.Timer 保留（旧任务回放兼容，与旧版元素触发器同先例）。
- **条件判断评估（答复用户，结论：不删）**：定时器=纯时间等待，触发器"⏰ 时间条件"语义可覆盖，删入口合理；条件判断=**瞬时分支**（左值 运算符 右值，满足才执行子步骤，每次执行即时判定），与触发器的"等待时间/变量条件成立后触发子树"语义不同，触发器覆盖不了它；且"元素监控采样 + 条件判断"是按元素状态分支的推荐组合（插入触发器菜单 ToolTip 原文即指向它），删入口这条组合就断。若嫌菜单挤可后续收进二级子菜单，不建议删。
- **失败项与处理（验证期断言踩坑，非代码缺陷）**：①裸 path 断言被拒（path_without_identity）→ 改用快照身份 + 精确 Name；②NameContains"延时 1000ms"撞状态栏 TxtStatus 同名文本（target_ambiguous）→ 改精确 Name；③rect.y 实为屏幕绝对坐标（431=rel 264+client 167），期望值按屏幕坐标修正。附带发现：TreeItem 自身 Name=类名"StepVm"无业务文本，断言要比子树 TextBlock 的 Name。
- **自检三列**：
  | # | 检查项 | 结论与证据 |
  |---|---|---|
  | 1 | 服务主线/走契约 | 编辑器交互改进，不动定位/截图链路契约；验证全程 pid 未进链路（uamcp 只走 path+sig+坐标） |
  | 2 | 测试先于实现/见过红 | StepTreeOps 14 测试与实现同批首跑即绿（红阶段被并行 WGC WIP 堵构建，如实留痕）；实机四项全 PASS（run_id 见上） |
  | 3 | 边界清单 | 根级首行↑/末行↓边界返回 false 不动（单测覆盖）；根级移出返回 false + 实机文案"已在根级"；MoveInto 防移入自身子树有单测 |
  | 4 | bug 复现测试 | 无 bug 修复；验证期断言踩坑非代码缺陷（见失败项） |
  | 5 | 新需求五道判断 | 需求四条均用户原话提出；分级结论见过程留痕（本层 L3） |
  | 6 | 主线回写/测试落盘 | 本条目即落盘；不合并 main（用户明示），待用户验收 |
  | 7 | 立项效果验收/失败项声明 | 四项逐条实机验证 PASS；未覆盖（如实）：多选范围（Shift 多选）时 ↑↓ 只动单选行——与既有"移动菜单作用于单选"语义一致未改；↑↓ 连续快速按键（连发）未压测；虚拟化树未测（TvSteps IsVirtualizing=False，不适用） |

## 2026-12-24 SMR 悬案收口实验（E: HDD vs C: NVMe 同构建同任务 A/B 对照）

- **完成标准**：同一构建、同一任务（截图验证 2s@10ms，WGC 快路）、同机同分钟窗口，仅劈"exe+数据落盘位置"一个变量（E: ST2000DM005 HDD vs C: YMTC NVMe），若 C: 轮拍数显著回升且停顿尖峰消失 → E: 盘写停顿实锤为主因。
- **命令**：robocopy dist→C:\uitree-c-nvme（/XF *.png）；副本任务 JSON 仅改 screenshotDir→C: 路径；uamcp 驱动两版软件各跑 BtnPlayAll（run-20261224-162459-152 / run-20261224-162745-318 / run-20261224-162821-198）。
- **回执关键行（埋点汇总）**：
  | 指标 | A 轮 E: 盘 | B1 轮 C: | B2 轮 C: |
  |---|---|---|---|
  | 拍数/2000ms | **185/2000** | **200/2000** | 195/2000 |
  | 循环.周期 avg/p95/max | 10.87/13.9/46.0ms | 10.01/10.0/**10.3ms** | 10.28/10.0/55.7ms |
  | 截图.Persist编码写盘 max | 55ms（尖峰1） | **6ms（尖峰0）** | 62ms（尖峰1） |
  | 日志.写盘 max | 45ms | **1ms** | 16ms |
  | 循环.子步骤 avg | 3.25ms | **1.25ms** | 1.58ms |
  - C: 落盘回执：PNG 395 张 = 200+195 分毫不差，FAILED=0；E: 轮子步骤 avg 比 C: 慢 ~2ms/拍（弥漫性拖慢）+ 停顿尖峰（点刺）。
- **失败项与处理**：无失败。B2 轮仍出现一次 62ms 写停顿（连累 5 拍）→ 如实记录：C: NVMe 非"零停顿"（残留疑点=Defender 实时扫描新 PNG/系统噪声），但频次 1/200 vs E: 的弥漫拖慢+多尖峰，量级差明确。
- **结论（置信度：高）**：E: 盘写停顿实锤为拍距塌方主因之一——同条件挪 C: 后平均周期 10.87→10.01ms、单轮从丢 15 拍到 0 丢拍。每拍 Directory.CreateDirectory 与 PNG/日志落盘是 E: 暴露点。**未覆盖（如实）**：单轮样本（E: 与既有 471/486 轮签名一致可佐证，C: 两轮）；C: 上的偶发 62ms 停顿未归因。
- **处置与残留**：C:\uitree-c-nvme 留存 7.7GB 对照副本（含 C: 版可执行文件，删除需用户明示）；E: dist 已恢复原位运行。若采纳"C: 落盘"作为默认部署形态属于部署形态变更，待用户拍板。

## 2026-12-24 尖峰解剖锁定真因：每拍建目录盘停顿 = 丢拍主载体（观测埋点 + EnsureShotDir 修复）

- **完成标准**：找到 10ms 档丢拍的具体落点（段级证据，不再停留在"E: 盘慢"层面）；修复后同盘同任务零丢拍。
- **观测埋点（零行为变更，16:44 构建）**：①ProfileProbe 按拍捕获（CaptureStart/CaptureStopAndDump，尖峰行附上一拍段级账）；②尖峰标尺（固定 sqrt 计算量对照基线，判"本进程被抢 vs 跨进程排队"）；③CaptureWindowFrame 前置段拆表（取窗矩形/最小化检查/建目录三个 syscall 独立探针）。单测 318/318 绿（新增 5：捕获 API 3 + 标尺 1 + 未武装判空 1；实现与测试同批首跑即绿，如实留痕）。
- **锁定证据（16:45-16:46 三轮，E: 盘，尖峰行段级账原文）**：
  | 尖峰拍 | 周期 | 段级账 | 标尺/基线 | GCΔ |
  |---|---|---|---|---|
  | #26 | 121.7ms | **截图.建目录=119.3ms** | 0.5/0.4ms | 0/0/0 |
  | #152 | 27.2ms | **建目录=23.2ms** | 0.4/0.4ms | 0/0/0 |
  | #168 | 21.5ms | **建目录=19.6ms** | 0.4/0.4ms | 0/0/0 |
  | #75 | 11.8ms | UIA读值7.0+状态派发2.6 | 0.4/0.4ms | 0/0/0 |
  - 三重定案：**每拍 Directory.CreateDirectory 的盘元数据停顿 = 丢拍主载体**（此前 44-54ms"取帧墙钟"谜团=它，WGC 段 max 仅 1ms 无罪）；**GC 出局**（尖峰拍 GCΔ 几乎全零）；**CPU 抢占出局**（标尺全程贴基线）。此前对"日志写盘/Persist 编码写盘占节拍"的表述是错的——两者自 2026-12-23 起均在后台线程，不占采样周期（本条目为改判留痕）。
- **修复（16:48 构建）**：`ScreenCapture.EnsureShotDir` 单槽缓存——目录存在性是任务级不变式，热路径只在换目录首拍真建，其余拍零 syscall；失败不缓存可重试（fail-closed 语义不变）；CaptureRegion/CaptureWindow/CaptureWindowFrame 三调用点替换。**与 16:06 崩案的关系**：当年 HashSet 版 3/3 必崩机制未定位；本次单槽版按防复发流程（单变量、构建后立即验证）执行，三轮 600 拍零崩溃——证明"改 ScreenCapture.cs 必崩"不成立，当年崩案高置信度为那次特定二进制布局事件。
- **验证回执（修复后 E: 盘，同任务 2s@10ms 三轮）**：`Loop finished: 200/2000` ×3（600/600 零丢拍），**PROF 尖峰行 0 条**（修复前同任务 185/2000）；`截图.建目录: n=200 avg=0.00ms max=0.1ms`；周期 p95=10.0 max=10.2ms。命令：uamcp run_script 播放（run-20261224-164853-344 / -164917-022 / -164930-999），日志 20261224_164831.log。
- **失败项与处理**：①三连点脚本 sleep 步未生效（2s 内三击，仅首轮真跑）→ 改单击+外部等待节奏；②`_release.ps1` 误跑未遂——它是 GitHub 公开发布脚本非本地构建，已查证 v1.0.7 为 2026-10-30 旧 Release、无误建（教训：发布一律只走 publish.ps1，来路不明脚本先读后跑）。
- **未覆盖（如实）**：修复后未在 C: 对照盘重跑（本轮目标=E: 盘不换部署即零丢拍，已达成）；盘停顿的最深机理（SMR 读改写重排具体时序）未探，建目录停顿的观测窗口已闭合、机理层与 SMR 悬案合并挂账；更长的 soak（>3 轮）未跑。

## 2026-12-24 并行组回放"停止中"永久冻结定案：Thread.Sleep(-1) 时钟竞态（SleepChunkMs 修复）

- **完成标准**：定位"并行任务第二轮跑卡死、点停止永久'停止中'"的根因到行级；修复+复现测试防回归。
- **证据链（E2 产物考古 + E3 静态推理 + E5 受控实验）**：
  - 用户现场（logs\20261224_164831.log）：run A（并行）992/5000 正常完成；run B 16:53:52 启动、日志止于 16:53:57.100"Parallel step OK"（恰 5s duration 边界、第 ~993 轮后补睡段），无 Loop finished。
  - 冻结进程 dump（hang_5736.dmp，dotnet-stack 活栈 + dotnet-dump 复核）：回放线程 0xA6A4 冻在 `SleepInternal ← RecordingTaskRunner.Sleep ← LoopPacedWait`，CTS `_state=2`（已取消）；自写 minidump 解析器（_probe\minidump_suspend.py）读 ThreadListStream：**suspend_count=0、全进程零挂起**——"未挂起却永不醒的 ≤200ms 睡眠"物理矛盾 → 指向参数异常。
  - 行级锁定（RecordingTaskRunner.cs:1951）：`Thread.Sleep(Math.Min(200, (int)(end - DateTime.UtcNow).TotalMilliseconds))`——`while` 判定未过期与取参两次读 UtcNow 之间，粗粒度时钟跳变跨过 deadline → `(end-now)∈(-2,-1]` → `(int)` 截断为 **-1** → `Math.Min(200,-1)=-1` → **Thread.Sleep(-1)=无限睡眠（Timeout.Infinite）**；令牌检查点在 sleep 之后 → `Stop()`=cts.Cancel 永不可达 → "停止中"永久，Join 无超时放大为不可恢复。
- **修复（红→绿）**：提取 `RecordingTaskRunner.SleepChunkMs(double)`，契约=恒在 [0,200]，`Math.Clamp((int)remainMs,0,200)`。复现测试 `PacingSleepChunkTests`（10 用例：负值 5 档+正常 5 档）：旧逻辑跑红（`-1.7 → Actual: -1`，正中事故值），改 Clamp 后 10/10 绿。
- **同族排查**：`Thread.Sleep(Math.Min(...))` 全仓扫描——MonitorTask.cs 6 处参数均为配置正数（非时钟推导），无同款风险；`LoopSplitSleep` 已有 Max(0,…) 护栏。
- **失败项与处理**：全量套件 327/328，唯一失败 `ProfileProbeTests.Reset_ClearsAllSegments` 为既有静态探针跨测试并行污染（单跑 8/8 绿；本次改动不写任何探针，与本次无关，如实挂账）。
- **Q2 附带定案（高置信度）**：面板"全部回放"二态再点（BtnPlayAll_Click）与"停止任务"（BtnStopTask_Click）均调同一 `_playRunner.Stop()`，语义无差别；主窗菜单"停止任务"停的是录制任务列表热键任务，另有 StopTask 步骤类型（任务内正常终止）。
- **并行组丢帧副产物（复现环境特有，非用户现场）**：复现轮实测——进程 WGC 冷启动后的首个并行任务：截图会话每轮重建（n=170，~24ms/轮）→ 周期 30ms 丢帧 4830；后续并行任务自愈（960/943 轮零重建零丢帧）；串行对照 998 轮零重建。用户现场 run A 仅丢 8 帧（子步骤 avg 0.79→1.78ms=每轮 2 线程创建+COM 初始化开销，轻微）。**WGC 首轮重建的深层机制未定位（诚实挂账）**：已排除缓存清理/Trim/窗口关闭（DisposeSession 零调用方；item.Closed 事件触发实锤）与"目标窗口替换"（test_ui 无窗口重建代码）；与用户日志（全程仅 1 次建会话）不相干，不在用户事故链上。
- **预测实验回执（2026-12-24 18:01-18:06，修复后新 exe pid 41408，logs/20261224_175922.log）——"自愈"误判改判为"会话持久性绑定创建线程类型"，证实**：可证伪预测="先串行建会话 → 之后并行应健康（零重建、~950@5ms）；冷进程直接跑并行则崩（184@27ms、每轮重建）"。实测 5 数据点：①冷进程并行 run1：184/5000 @27ms，WGC建会话 n=184（每轮重建）✗；②冷进程并行 run2：同上 ✗；③串行 run：998/5000 @5.01ms，WGC建会话 n=1 ✓；④串行后并行 run3：**931/5000 @5.38ms，零重建**（汇总无 WGC建会话条目）✓；⑤并行 run4：922/5000 @5.42ms，零重建 ✓。旧实例（修复前 exe）同模式（串行 998 建会话 n=1 → 并行 960/943@5ms 零重建）。**结论（相关性 4/4+预测命中，机制层仍未定位——诚实挂账）**：会话由长寿回放 STA 线程（串行 run）创建 → 持久可用；由并行组短命子 STA 线程（~24ms 即死）创建 → DWM 快速触发 item.Closed → 每轮重建 ~24ms → 5ms 档崩溃。"自愈"的真正载体=串行 run 在回放线程建了持久会话（此前误判为"首轮自愈"）。修复方向（L2/L3，待拍板未动码）：截图会话只在回放线程创建/重建（Closed 后把重建请求转回回放线程排队，或并行子步骤不做 WGC 取帧改走共享帧）。
- **未覆盖（如实）**：冻结未在本机复现（4 连跑并行均正常完成，偶发与理论窗口一致）；`ExecuteParallel` 的 `t.Join()` 无超时是另一独立残留风险（子线程若卡死，令牌同样救不了）——本次不扩大战线，挂账待议；WGC 会话线程绑定机制的 COM/DWM 底层细节未定位（现象与规避已实证，深层归因缺 COM 通道观测手段）。

## 2026-12-24（晚）L2 改版：并行组执行模型=槽位线程池（砍每轮线程税）

- **影响面分级（过程留痕）**：用户拍板"L2 改动（并行组执行模型）"。对照架构包：`docs/architecture.md` 不存在（如实——本仓架构记录散在 docs/ 方案文档与 test-log，无独立架构包），分级依据=test-log 既有并行契约条目（"子步骤各自 STA 线程同时执行，全部结束才继续"）+ ParallelStepTests 测试基线；结论=L2（改执行模型），契约原文不变（真并行、全结束才继续、失败聚合、信号隔离边界全保留），仅换载体：每轮 new Thread → 槽位长寿 STA 线程池。
- **问题核心句**：并行稳态丢 ~70 帧（931 vs 串行 998）之所以发生，是因为执行模型假定了"每轮并行都要新建子线程"，而 5ms 档的节拍预算吃不起每轮 2×（线程创建+STA COM 初始化）≈2.5ms 的固定开销——它吃掉补睡余量（4.33→2.51ms）后，尾拍失守（~108 无睡拍+44-48ms 大尾拍）；同一假定还让 WGC 会话绑在 ~24ms 即死的短命线程上被逐轮判死重建（184/5000 崩溃档）。【置信度：高——run3/run4 埋点账面直拆+预测实验】
- **改法**：新建 `ParallelBranchPool`（src\UiTreeMonitor.Core\Tasks\ParallelBranchPool.cs）——每槽位一条长寿 STA 工作线程，`RunAll(branches)` 按槽位派发、逐句柄等待全部结束；分支异常分类上交（Cancelled/Failed+裸 Exception），任务级信号（StepSignalException）由 runner 凭 Exception 自行分类（池子不认识任务语义）；异常不杀死工作线程。`ExecuteParallel` 换载体：同槽恒同线程跨轮复用 → 线程+COM 初始化每 run 一次，WGC 会话（截图槽位线程）随之持久。池生命周期=一次 Run（Run 三出口 + runner.Dispose 兜底回收，Join 2s 超时不阻断关闭）。
- **开发循环自纠两处**（提交前 diff 重读抓到）：①`WorkLoop` 无参却 `Thread.Start(slot.Queue)` 传参=运行时 MissingMethodException，改无参 Start；②`for` 循环变量 `i` 被 lambda 共享捕获（闭包全看到末值=派发错分支），补槽位副本 `slotIndex`。
- **红→绿**：`ParallelBranchPoolTests` 8 用例（全分支执行/同槽跨调用同线程/STA/等最慢分支/失败带消息/取消分类/异常不杀线程/Dispose 回收）——红=CS0246 类不存在（新类先行如实留痕）；实现后 8/8 绿。
- **接线后全量 5 个既有并行测试 10s 超时挂起 → 定位=WaitHandle.WaitAll 跑在回放 STA 线程**（池子单测在 MTA 线程所以全绿——教训：单测宿主线程的 apartment 掩盖 STA 语义缺陷）：改逐句柄 `Done.Wait()`（语义等价"全部结束才继续"）后全量 335/336，唯一失败=既有 flake `ProfileProbeTests.Reset_ClearsAllSegments`（单跑 8/8 绿，静态探针跨测试污染，与本改动无关，此前已挂账）。
- **命令与回执**：`dotnet test tests/UiTreeMonitor.Tests --filter ParallelBranchPoolTests` → `已通过! 失败:0 通过:8`；全量 → `失败:1 通过:335`（唯一失败=既有 flake）。
- **完成标准（实机待验）**：冷进程直接跑并行复现任务（5s@5ms，无串行介入）应 ≈980+/5000 @5ms 且 WGC建会话 n=1（会话建在长寿槽位线程不再逐轮判死）；停止按钮在并行回放中仍即时生效。
- **契约不变式（逐条对照旧实现）**：真并行（每分支独立线程）✓；全部结束才继续 ✓；失败聚合为组失败（failures[] → 聚合 throw）✓；分支内 stop 记 flag 全结束后重抛 ✓；分支内 break/continue 按分支结束 ✓；取消经令牌协作退出 ✓；STA ✓（改由池线程承载）。
- **未覆盖（如实）**：宽并行（>2 子步骤）槽位按需生长，未单测 >2 宽度；`Done.Wait()` 无超时与旧 `t.Join()` 无超时同款（卡死分支仍会挂住整组——既有挂账未扩大）；跨 run 池不复用（新 run 新线程+COM 初始化一次+WGC 会话重建一次，与串行同代价，不追求跨 run 池化）。

## 2026-12-24（晚 2）WGC 逐轮重建真因定案=会话缓存漏写（线程绑定假说被埋点证伪，改判）

- **证伪现场（E4 归因埋点：WgcFrameSource OnItemClosed/TryCreate 记线程+会话年龄）**：池化版（e571f4f）冷进程并行仍 201/5000 @25ms、WGC建会话 n=212——但**全场 0 条 `item.Closed 触发`**，且恒建于线程 12（槽位线程池复用生效）。"短命线程建的会话被判死"假说破产：会话不是死了，是**下一拍在 Sessions 字典里查不到**。
- **真因（L1 缓存漏写，置信度：高——代码行级+埋点双证）**：`WgcFrameSource.TryGetElementBitmap` 的 miss 分支 `TryCreate` 成功后**从未写回 `Sessions[hwnd]`**——只建不存，下一拍再 miss → 每拍重建 ~24ms。唯一写缓存的入口是 `WarmupSession` 预热；而 `WarmupLoopLocates` 只扫循环**直接子步骤**的 Screenshot——并行组内嵌的截图步扫不到 → 冷进程并行任务永远走不缓存的 miss 路径。**此前全部观测借此改判**：串行 n=1 的真正来源=预热（串行任务截图是循环直接子步）；"串行建会话→并行健康"的媒介=预热缓存（查找不看创建线程），线程寿命从头到尾不是机制；用户现场 run A 健康=其任务结构/历史 run 让预热缓存命中，与线程无关。
- **修复（两处，最小面）**：①miss 分支 TryCreate 成功后 `Sessions[hwnd]=s; TrimSessionsLocked()`（补写缓存）；②`WarmupLoopLocates` 的截图预热改 `FlattenEnabled(node.Children)`（扁平化覆盖并行组内截图，把首建移出时钟）。归因埋点保留（Closed 正常运行永不触发，触发即一行 SHOT 日志=熔断可观测性）。
- **测试**：单测无法覆盖（WarmupEnabled=false + 真 D3D/WGC 设备，单测红线禁建真会话）——契约由实机埋点验收，如实留痕。全量 336/336 全绿（含此前 flake）。
- **实机回执（新 exe pid 42132，logs/20261224_183201.log）**：冷进程直接跑并行复现（无串行介入）4 轮：**985/995/980/991 @5ms**（修复前同场景 184/201/212 @25-27ms）；埋点：WGC段 n=995 avg=0.01ms 零重建、Closed 触发 0 次、子步骤 avg **1.02ms**（线程税 3.07→1.02，池化收益兑现）、补睡 avg 3.99ms。串行回归 **999/5000** @5ms 无回归。
- **未覆盖（如实）**：COM/DWM 层为何 WGC 会话查找-重建链路在并行下逐轮 miss 的初版误判已由埋点销案，但 item.Closed 在什么真实场景触发（真关窗/真替换）未再验证；预热扁平化对嵌套双层循环的性能面未测（best-effort 预热，多扫无副作用）。

## 卡点③收敛：并行残余丢帧归因（20261224 晚，定案——前提改判）

### 分级结论（过程留痕）
- 对照 charter：不触定位/目标/非目标——L3 继续做。对照 architecture：不改模块边界与契约字段（ExecuteParallel 内部加埋点 + 新增对照任务 JSON）——L3。无横切规则新增。结论：L3，主 agent 亲自做（S 级）。
- E2 发现（改判前置）：修复后 4 轮埋点汇总拆账显示「串行 999 vs 并行 985-995」的对照**内容不等价**——并行任务含 monitor 步（监控.定位+读值 avg 0.24-0.39ms，串行任务没有），+0.5ms 子步骤差额里约一半是多出来的真实工作内容，不能直接定罪并行机制。
- E5 预测实验（先行，不改码）：新增「串行同内容」任务（monitor+截图串行挂循环 5ms/5s）。判据：若 ~99x →「并行丢 ~15 帧」主要是工作内容差；若 ~999 → 才有并行固有开销待收敛。

### 测试记录（骨架，跑完补回执）
- 测的是哪条完成标准：并行 vs 串行在同内容下的拍数差 ≤ 实测并行固有开销（RunAll−分支体 差值直接测量，替代此前 0.1-0.2ms 推断）。
- 命令：实机跑 串行同内容.json ×2 轮 + 并行复现.json ×2 轮（同 exe pid 38264，右键菜单 run_script 三步原子流程启动），读 logs 埋点汇总。
- 回执关键行：
  - 串行同内容 R1 `Loop finished: 966/5000`；R2 `980/5000`。R1 汇总：`循环.子步骤: avg=2.35ms | 监控.定位+读值: avg=0.71ms`；R2 监控读值 avg=0.50ms。
  - 并行 R1 `978/5000`：`并行.RunAll: avg=2.02ms max=10.7 | 并行.分支体: avg=1.46ms | 监控.定位+读值: avg=1.04ms`。
  - 并行 R2 `967/5000`：`并行.RunAll: avg=2.23ms p95=4.9 max=19.7 | 并行.分支体: avg=1.61ms max=18.3 | 监控.定位+读值: avg=1.17ms | 循环.周期: avg=5.17ms max=20.1`。
  - 池往返直接量（RunAll.avg − max 分支 avg）：R1≈0.14ms、R2≈0.18ms——**比此前推断口径（0.5ms 差额全归池往返+派发）小一半以上**。
- 失败项与处理：串行同内容首跑 FAILED「截图宿主窗口未确定」→ 误判跨屏两次未中 → 读码定真因 StartRecTask 漏传 locatedResolver（两启动入口不等价 L1 缺陷）→ 补传修复（7eae253）后实机验收通过。ProfileProbeTests 跨测试静态污染 flake 复跑全绿（337/337）。

### 结论（改判，置信度标注）
- **原前提崩塌（高置信度）**：「串行 999=同内容基线、并行丢 ~15 帧」不成立——原 999 基线是**无监控步**的内容；同内容（monitor+截图）下串行均值 973 vs 并行均值 973（966/980 vs 978/967，同 exe 2v2）**打平**，并行固有开销在环境噪声内不可分辨。
- **池往返实测（高置信度）**：~0.15-0.2ms/轮（两轮一致），非此前推断的 ~0.5ms。
- **环境噪声 > 机制差（中置信度，跨 exe 轮对比）**：监控读值 0.24-0.39ms（18:33 轮）→ 0.50-1.17ms（本轮），同机制漂移 3-5 倍；跨 exe/时段对比不能作为机制结论依据。18:33「并行 978-995 优于串行同内容 966/980」的观察属于这层噪声，不反推「并行占优」。
- **残差解释（高置信度）**：5ms 档拍数从理论 1000 掉到 ~970 的主体 = 子步骤真实工作（串行 ~2.3-2.5ms，其中监控读值跨进程 UIA ~0.5-1.2ms）+ 周期调度过冲（周期 avg 5.17ms），与并行/串行无关。
- 挂账：样本 2v2 未加轮；监控读值环境漂移未归因（怀疑机器状态，未取证）；Persist 编码写盘 max 136ms 尖峰 3（后台线程，此前已改判非丢拍载体）。
- 补充验证（用户质疑"串行是不是被改了"）：原「串行复现」（纯截图、代码零改动）同 exe 复跑 `Loop finished: 988/5000`，子步骤 avg 1.71ms——高于串行同内容 973 的差额正是 monitor 步真实工作；999→988 的残余是环境噪声（本轮首拍含 定位.元素包装 103ms + WGC建会话 72ms 一次性成本、Persist 尖峰 4）。**串行采集代码无回归**。
- 排障副产物：串行复现.json 与 串行同内容.json 撞 id（复制模板忘改）→ 应用按 id 去重 skip（日志 `Pinned task duplicate`），已给串行复现.json 换新 id 5936529b；另发现 pinned 的 一致性E2E.json 文件已不存在（skip 日志留证，未处理）。

## 实时日志栏卡顿归因 + 高速循环启动确认（2026-12-25 晨）

### 分级结论（过程留痕）
- 对照 charter：不触定位/目标/非目标——L3。对照 architecture：不改模块边界/契约字段（Core 新增 TaskLoopChecks/RunLogBuffer 两个纯逻辑类 + App 两入口各一段 UI 调用），无横切规则新增——L3。新需求（<10ms 弹窗确认）过五道判断：①服务主线（拍频可靠性+用户知情）②描述够动手 ③代价低 ④做 ⑤字面触发未命中（单点 UX 守卫非全局规则）、两文件条目均不假→L3 本层。结论：L3，主 agent 亲自做。

### 现象与证据（RCA 精简）
- 用户报告：面板回放开「查看日志」→ 界面卡住/步骤运行卡住，隐藏日志恢复；任务能跑完。用户补充（并行复现 @5ms）：界面卡住但能运行完成。
- 已用通道：E4 受控 A/B（面板回放同任务，唯一变量=日志栏开合）：拍数 496（关）vs 500/500/500（开）——**采集线程不卡**；回放中 UIA 读树（WPF UIA 提供方跑 UI 线程）561/565ms（开）vs 159/376ms（关）——**UI 线程被拖慢 2-3 倍**。E3 静态：OnRunLogEntry 逐行 BeginInvoke+AppendText+ScrollToEnd；5ms 档 ≈2 行/拍 ≈400 行/秒（并行分支翻倍）；>64KB 后每行全量重建+重排；步骤标注 StateChanged 排队饿死。
- 跳过通道：E0/E1（新现象首报，无历史对照）、E2（日志无 UI 线程耗时埋点）、E5（A/B 已闭环单变量）。
- **问题核心句**：界面卡住之所以发生，是因为日志栏把每条 AppLog 行经一次 BeginInvoke 落 UI 线程逐行 AppendText+ScrollToEnd，高拍频下行率打满 UI 线程，步骤状态标注在调度队列里饿死（**置信度：高**——A/B 拍数不变+UIA 读树 3 倍劣化+隐藏即恢复，三证据同向）。
- 「昨天 5ms 没卡」解释：昨天 5ms 跑全走右键启动且在任务管理页（面板 Unloaded 已退订日志事件），日志栏从未开着看过回放。
- 挂账：5ms+日志栏开的 A/B 未在修复后复测（待 publish 验收）；面板内存态 10ms 周期来源未取证（磁盘文件 5ms，疑为面板编辑态残留，已向用户口头确认）。

### 测试记录
- 完成标准①：日志栏开启时高拍频回放界面不再卡顿（UI 线程日志负载从每行一个调度项降到每 200ms 一批）。命令：`dotnet test`（RunLogBufferTests）+ 待 publish 后实机验收。回执关键行：`已通过! - 失败: 0，通过: 347`（含 RunLogBuffer 3 例：顺序拼接取走即空、空缓冲空串、4 线程×1000 Push 零丢失）。失败项与处理：无。
- 完成标准②：循环间隔 <10ms 时两启动入口（面板回放/右键热键）启动前弹窗确认，取消则不启动。命令：`dotnet test`（TaskLoopChecksTests 7 例）。回执关键行：同上 347 全绿（<10 返回间隔、0 连拍覆盖、≥10 null、禁用步忽略、嵌套递归、无循环 null、多循环取最小）。失败项与处理：首版契约把「≥阈值返回原值还是 null」留给调用方判，测试红（LoopAtOrAbove10ms）暴露契约歧义→收紧为「只有 <阈值才返回，阈值判定单源在 Core」（红→改契约→绿）。
- 实现落点：Core/Tasks/TaskLoopChecks.cs（阈值常量+FastestLoopIntervalMs）、Core/Tasks/RunLogBuffer.cs（Push/Drain）；App RecordingPanel（_logBuffer+_logFlushTimer 200ms 批量 FlushLogBatch，开/关/Loaded/Unloaded 四处起停）+ StartPlayback 弹窗、MainWindow StartRecTask 弹窗。
### 实机验收回执（publish 后，2026-12-25 09:00-09:08，exe pid 15240 = e566e79）
- 验收①（日志栏不卡）：面板回放并行复现 @5ms，日志栏全程开着——界面流畅无卡顿，942 拍完成（轮内我方连发 3 次全树 UIA 读树造成的尖峰计为测量干扰不计入；无干扰段 循环.周期 avg 5.31ms 健康）。日志栏 200ms 批量刷生效（09:05:53 回执：日志.写盘 n=3832 avg=0.08ms，UI 无洪泛）。
- 验收②a（面板入口弹窗）：回放并行复现 @5ms →「高速循环确认」弹窗出现 → 点是(Y)放行 → 942 拍 @5ms 完成。
- 验收②b（右键入口弹窗 + 取消路径）：uamcp run_script run-20261225-090726-554 五步 5/5 pass——右键「并行复现」行 → wait MenuItem 启动任务(AutomationId=MenuRecTaskStart) → click 启动任务 → wait Button 是(Y) present → click 否(N)。随后 find_elements 断言状态栏：`TxtStatus = 已取消启动 '并行复现'（高速循环未确认）`。两入口等价 + 取消不启动，全部落地。
- 失败项与处理：无（右键验收前两次脚本失败系 run_script wait 语法（until 必须含 element 键）与菜单未出现重试，非应用缺陷）。
- 首跑丢帧归因（用户报告「第一次跑总丢一些帧，第二次以后不丢」，用其本人测试日志 20261225_090353.log 定案）：
  - 第 1 轮（09:04:42）：`定位.元素包装 = 95ms`（尖峰1，一次性 UIA 元素包装冷启动）+ `截图.WGC建会话 = 77ms`（尖峰1，进程内首建）落在循环窗口内；`循环.周期 max=21.1ms`（10ms 档首拍过冲）→ 496/500 丢 4 拍。
  - 第 2 轮（09:04:54）：元素包装 12.7ms 尖峰0、**WGC建会话整段消失**（会话进程级缓存命中）、`循环.周期 max=10.5ms` → 500/500 零丢。
  - **结论（置信度：高）**：首跑丢帧=一次性成本（UIA 元素包装冷启动 95ms、WGC 建会话 77ms、JIT 冷路径，末项为推断中置信）落在循环时长窗口内；第二次起三级缓存（定位缓存/WGC 会话/JIT）已热故不丢。已有预热是 best-effort 且只扫直接子步，未覆盖循环体首拍的元素包装与 WGC 建会话。属已知一次性成本非回归；若要根除，方案=启动循环前做一次完整 dry-run 拍（把全部一次性成本挪到计时外）——仅记录方案，未动码，待用户决定。

## 循环首拍 dry-run 预拍上线（2026-12-25，用户拍板采纳上述方案）

### 分级结论（过程留痕）
- 对照 charter：不触定位/目标/非目标——L3。对照 architecture：Core TaskRunner 内部预热机制替换（WarmupLoopLocates→DryRunLoopBeat，模块对外接口不变；WgcFrameSource 删去无调用方的 WarmupSession 死代码），无契约字段变更、无横切规则——L3。上一条目已记录方案待用户决定，用户原话「启动循环前先做一次完整 dry-run 拍」=拍板采纳。结论：L3，主 agent 亲自做。
- 设计要点（避免第二份实现）：不新写一条"预执行"通道，而是给三个读类执行方法（ExecuteMonitorStep/ExecuteScreenshot/ExecuteReadValue）加 `dryRun` 参数——预拍走的就是真拍的代码路径，产物在记账段前截断（不落变量/不入样/不落盘/不闪屏）。动作/触发器/弹窗绝不重放（会对目标多点一次）。

### 测试记录
- 完成标准①：预拍 hook 在——跑完循环任务埋点汇总必含 `循环.预拍` 段（n≥1），没有它=预热被拆掉。命令：`dotnet test --filter DryRunWarmupTests`。回执关键行：先红（`Not found: "循环.预拍"`，红在目标断言上）→ 实现 30 行 → `已通过! - 失败: 0，通过: 350`。失败项与处理：无。
- 完成标准②：预拍产物全丢弃的回归栅栏——真拍照常完成计轮（`Runner_Loop_DryRun_TaskStillCompletesAndCountsRounds`：v=False/loopRounds=3）+ 预拍绝不把真拍失败洗成成功（`Runner_Loop_DryRun_ScreenshotRealFailureStillFails`：fake 元素 → Failed + LastError 含"截图"）。命令：同上全量。回执：350 全绿。说明：②③两例为契约栅栏（对"naive 复用 ExecuteXxx 不截断"的实现会红），首跑不丢拍的正向证明走实机验收（下条）。
- 连带修复：全量测试偶发红——ProfileProbe/AppLog 进程级静态被并行测试集合互相污染（Reset 清掉别的任务刚加的段，`ProfileProbeTests.Reset_ClearsAllSegments` 混入 `日志.写盘 n=1`）。修在共享层：`xunit.runner.json` 关测试并行（parallelizeAssembly/TestCollections=false）。回执：连跑 3 次 350/350 稳定全绿（8s，可忽略的代价）。
- 实机验收（冷进程首拍，2026-12-25 09:22-09:24，exe=53437e0 构建）：
  - **机制层验收通过**：用户亲测冷进程首跑（logs/20261225_092351.log）——`循环.预拍 n=1 = 353.10ms` 把 `定位.元素包装 94.64ms` + `截图.WGC建会话 78.00ms`（两段 尖峰1）整体收进墙钟外；我方冷进程对照（09:22:43）同样 `预拍 371.84ms` 收走 包装99.8+建会话81。预拍段稳定出现在每轮 埋点汇总（hook 测试钉住）。
  - **用户可见层诚实改判（置信度：高）**：10ms 档首跑拍数 495/500 vs 旧版 496/500（09:04 对照）——**首跑丢帧量未变（≈5 拍/1%，噪声内）**。考古定因：旧版 WGC 预热扫扁平化截图步时顺带 resolve 了同目标 spec，元素包装/建会话在该任务形状下**本来就在墙钟外**（09:04 日志 42.531/42.612 两尖峰都在时钟启动前）；dry-run 的真实增益是架构性（嵌套/并行内不同目标 spec 的监控步旧预热漏掉、新增读类形态免枚举自动覆盖），对本任务的用户可见指标无增量。
  - **残余首跑丢帧机制已定位（未修，置信度：中高）**：周期 max 首跑 20.4ms vs 热跑 13-14ms——差量来自并行池槽位线程首轮自旋（线程创建+STA/COM 初始化+池线程上 JIT）落在 beat 1；dry-run 在采集线程上预拍，盖不到池线程的一次性成本。要根除需把预拍穿透并行池（dry 执行分支读类子步骤在池线程上，丢弃产物）——中等改动，待用户决定。
  - 环境噪声对照：我方 09:22 首跑恰逢新 exe Defender 边跑边扫/落盘建文件风暴（尖峰 max 378ms、标尺 0.4/基线 0.6=本进程 CPU 未被抢、GCΔ=0→系统侧），379 拍严重失真，属已归档环境条件类（拍距塌方/Explorer 风暴），与预拍机制无关；同进程 20s 后用户亲测三连跑干净（495/498/499）。
  - 失败项与处理：无新增；"首跑不丢拍"原完成标准按上述改判为"一次性读类成本出墙钟"（达成）+残余池自旋未修（挂账）。

## 预拍穿透并行池上线（2026-12-25，用户拍板「需要」= 追池线程自旋残余 ~5 拍）

### 分级结论（过程留痕）
- 对照 charter：不触定位/目标/非目标——L3。对照 architecture：仍在 Core TaskRunner 预热机制内（DryRunLoopBeat 增 DryRunParallelGroup 把并行分支 dry 拍下沉 ParallelBranchPool 槽位线程，模块对外接口与契约字段零变更）——L3。上一条目已把"预拍穿透并行池"列为待用户决定的根除方案，用户原话「需要」=拍板。结论：L3，主 agent 亲自做。

### 测试记录
- 完成标准①：池穿透 hook 在——loop>parallel(监控×2) 任务跑完，埋点汇总必含 `并行.RunAll` 段且真拍变量各写各的（`Runner_Loop_DryRun_ParallelGroupWarmedOnPoolThreads`：v1/v2=False、loopRounds=3）。命令：`dotnet test --filter DryRunWarmupTests`。回执关键行：先红（无池穿透版并行组 dry 拍只走采集线程/根本没建池）→ 实现（DryRunParallelGroup 经 `_parallelPool ??=` + RunAll 派发）→ `已通过! - 失败: 0，通过: 351`。失败项与处理：无。
- 实机验收（冷进程，2026-12-25 09:41-09:45，exe 09:32 = d2e7e00，pid 37996）：
  - **池穿透机制验收通过（置信度：高）**：冷进程启动「并行复现」@10ms（用户已改档），`循环.预拍 n=1 = 338.56ms` 把一次性成本整体收进墙钟外——`定位.元素包装 2×97ms`（尖峰行带池线程号 11/12，证明 dry 拍真落在槽位 STA 线程）、`截图.WGC建会话 67ms`、dry `并行.RunAll = 200ms`（池在预拍期间真建：真拍 RunAll n=316 = 1 dry + 315 真拍）。循环首拍零大尖峰（首个 69ms 尖峰在开跑 2s 后，属目标侧读值漂移非一次性成本）。
  - **10ms 对照判无效（诚实改判，置信度：高）**：冷跑 315 轮/5000ms（周期 avg 15.91ms）、同进程热跑 312 轮（avg 16.05ms）——**冷==热**，不是首跑问题。段级对照 09:03 基线（用户亲测 496/500）：`监控.定位+读值 avg 0.39ms → 8.7-9.0ms`（~23 倍）、`并行.RunAll avg 1.33 → 11.9ms`——目标侧 UIA 读值环境漂移（目标实例已重启 pid 30480→39356、窗口挪至副屏 [2027,274]），与 exe 无关。「≥497/500」断言在当前环境不可测，挂账：待目标侧读值回到 ~0.4ms 档再做对照。
  - **缺段悬案销案**：早前 09:33"冷首跑汇总缺 5 段（并行.RunAll/分支体、监控.定位+读值、落盘.CSV刷盘）"= **跑错了任务**——该轮跑的是 `serialshot`（纯截图串行任务，日志 0 条 Parallel step，三类段天然不存在），ProfileProbe 无罪；并行任务汇总段全。
  - 污染事故（自罚记录）：10ms 档不触发 <10ms 确认弹窗（TaskLoopChecks 阈值），任务起跑后我为找弹窗发的 find_elements（单次 4s UIA 全树扫）砸进回放测量窗 → 首轮 275 拍作废重测。教训：**起跑后测量窗内任何 UIA 探测（含找弹窗）都算污染**，弹窗有无应在起跑前确认或起跑后纯文件侧验证。
  - 失败项与处理：环境不可测项如实挂账（见上），无静默跳过。

## 启动恢复热键全态失效修复（2026-12-25，用户报告「最小化和放在托盘使用热键都没办法运行」）

### 归因（bug-root-cause-analysis，E2+E4+E5，已闭环）
- **证据通道记录**：E2 日志考古——Ctrl+7/8 在全部历史日志**零触发**（注册成功但从未 fired）；13:36 UI 现绑的 Ctrl+Shift+2/6 立即触发。E4 实机矩阵——在活进程注入（SendKeys，经系统输入队列）四格：Ctrl+8 后台✗/前台✗、Ctrl+Shift+6 后台✗（假阴性，次轮复测✓）/前台✓；复测后 Ctrl+Shift+6 在 后台/最小化/托盘隐藏**三态全通**→托盘 Hide 路径无罪。E5 无注入探针——外部进程 RegisterHotKey 同组合键报 **1409 已被注册**（注册活着）+ 直发 WM_HOTKEY(2) 到当前窗口 → `Hotkey fired: Ctrl+8`（字典绑定与 WndProc 正常）→ 断点钉死在 OS 路由层。
- **问题核心句（置信度：高）**：启动恢复的热键注册发生在 MainWindow **构造函数内**（LoadPinnedTasks→ApplySavedHotkey→RegisterTaskHotkey，`WindowInteropHelper(this).Handle` 强制提前建句柄），WPF `Show()` 以最终样式重建句柄 → 系统热键表绑在僵尸句柄上 → WM_HOTKEY 投进线程队列但带死句柄，DispatchMessage 无法路由到 WndProc → 注册表显示占用却永远无响应。旁证：12-21 那次唯一成功触发的启动恢复热键（Ctrl+1）发生在注册后 2.4s（注册晚于 Show）；UI 现绑（窗口已渲染后注册）从不受影响。
- L1 实现（注册时机）：补丁可接受——修复=注册推迟到窗口渲染后；L2/L3 未走到（RegisterHotKey 机制本身正确，注释声称"隐藏/最小化仍有效"对已正确注册的键成立）。
- **同族入口检查**：单移除任务已注销热键（MenuRecTaskRemove_Click）✓；批量清空**漏注销**（OS 热键表泄漏占用）→ 同 commit 补齐。

### 修复（MainWindow.xaml.cs）
- ctor 路径挂起：`_hotkeysReady=false` 时 ApplySavedHotkey 只记录到 `_pendingHotkeyEntries` 不注册；新增 `OnContentRendered` override 首次渲染后统一注册（句柄已是 Show 后的最终句柄）。UI 现绑路径（`_hotkeysReady=true`）行为不变。
- MenuRecTaskClearAll_Click 批量清空补 `UnregisterTaskHotkey(entry)`。

### 测试记录
- 完成标准：启动恢复的热键在 后台/最小化/托盘隐藏 三态注入均触发。命令：`dotnet build -c Debug`（0 错误）→ `dotnet test` → 回执关键行：`已通过! - 失败: 0，通过: 351`。说明：WPF 句柄重建无法在 xunit 复现（无交互窗口），回归防线=实机三态验收 + 本条留痕；单测套件全绿证明无连带破坏。
- 实机验收（冷进程，2026-12-25 13:52-13:53，exe 13:52 = 本 fix，pid 19388）：
  - 注册日志 `13:52:25.940 三连注册（同毫秒=挂起队列 OnContentRendered 统一刷出）`。
  - ①后台可见态注入 Ctrl+8 → `13:52:48.661 Hotkey fired: Ctrl+8 → '并行复现'` ✓（该键历史上首次触发）
  - ②最小化态 → `13:53:02.236 fired` ✓ ③托盘隐藏态（PostMessage WM_CLOSE → Hide）→ `13:53:12.408 fired` ✓
- 失败项与处理：验收前发现用户 13:36 现绑的 Ctrl+Shift+2/6 已持久化（settings.json 与我上轮手工清理并存，以应用实存为准），不影响本修复验收。

## 监控多提取规则×多变量（2026-12-25，用户报告「监控可以创建多个提取规格，对应多个变量，目前只支持一个变量，重新修改」）

### 分级结论（过程留痕）
- 对照 charter：不触定位/目标/非目标——监控步骤能力补全，仍在录制回放主线内。对照 architecture：Core 模型字段新增（MonitorStepSpec.VarNames）+ App 弹窗 UI + Runner 变量落名，三处各自职责内、模块对外接口零变更、无新横切规则——L3，单 agent 亲自做。影响面检索：Extractors/VarName 命中 RecordingTask.cs / RecordingTaskRunner.cs / AddMonitorDialog / RecordingPanel / MainWindow / StepEditDialog / MonitorStepTests，全部纳入改动清单。

### 完成标准
1. 编辑/插入监控步：每条提取规则可命名自己的存入变量（第 1 条必填，2..N 可留空=旧 {名.N} 派生回落）；
2. 回放：值 i 存入 {对应变量}，非法名/重名 fail-closed 失败且错误可读；
3. 旧任务（无 VarNames 字段）行为零变化（{名}/{名.N} 照旧）；Clone/JSON 往返不丢字段。

### 测试记录
- 完成标准② Runner 端到端（先红后绿）：新增 7 用例（Clone 深拷贝 / JSON 往返 / 旧 JSON 无 varNames 加载 / 显式名各存各变量+不写基础名与派生名 / 混合回落 / 显式名非法 fail-closed / 显式名重复 fail-closed）。命令：`dotnet test tests/UiTreeMonitor.Tests`。
  - 第一轮红：`error CS1061: MonitorStepSpec 未包含 VarNames`（预期红，实现尚不存在）。
  - 实现后第一轮：2 失败——`Runner_Monitor_SingleShot/SubValues`：我把旧派生名 `depth.2` 也送进 `IsValidVarName` 字面校验（点号不合法）→ **旧多规则任务全灭的回归，测试当场抓住**。修正：校验只针对显式名，派生名系统生成免检（VarPattern 引用语义）。
  - 终局回执：`已通过! - 失败: 0，通过: 358`（351 存量 + 7 新增，0 失败）。
- 失败项与处理：上述派生名回归已修；无静默跳过。

### 过程留痕
- 兼容契约（关键决定）：VarNames[i] 非空=显式接管（值 i 存 {显式名}，基础名/点号派生不再写）；空/缺=旧约定回落（值1→{VarName}，值N→{VarName.N}）——旧任务零迁移成本，编辑弹窗对旧任务回填 第1条=基名、2..N=空，确认后行为不变。
- 弹窗去重语义收紧：旧 `Extractors.Distinct()` 按规则文本去重会错位配对，改为 (规则,变量) 对整体去重——同规则文本不同变量各算一条。
- 变量登记扩面：RegisterStepWrittenVar / CollectStepWrittenVars 补登记监控步显式 VarNames（值2..N 不再只在 {名.N} 里隐身）。
- 自检：完成标准①②③ 分别由 弹窗实现+实机验收 / Runner 测试 7 例 / Clone+JSON 测试 2 例 覆盖；实机验收见下补。

### 实机验收回执（2026-12-25 14:40，dist exe pid 43780）
- 任务：dist\RecordingTasks\多变量验证.json（loop×2 → 监控步，2 条提取规则 varNames=[alpha,beta]），目标=检测数据展示面板（test_ui.py）。
- 完成标准② 实机证据（logs\20261225_143807.log）：`14:40:54.243 [TASK] Monitor step OK: '深度/μm：'.ValuePattern.Value → {alpha} = 634；{beta} = 973` ×2 轮 + `Loop finished: 2/2 rounds` + 状态栏「✓ 录制任务 '多变量验证' 完成」——整数部落 {alpha}、小数部落 {beta}，旧约定名未写。
- 完成标准① 实机证据（插入监控采样步骤弹窗，get_element 读值）：规则行 1 存入变量框=`alpha`、规则行 2=`beta`，两行各有独立「存入变量」输入框；正则框呈标记形态 @@620@@.347 / 620.@@347@@。
- 验收插曲：任务列表右键菜单在探活调用间隙被关掉一次（点击落空点到 Tree 背景）；改 run_script 原子「右键→点菜单项」后通过——自动化菜单类目标别在开菜单与点击之间插探活。
- 验收后用户反馈：弹窗存入变量框显示裸名 `alpha` 缺 `{}` 花括号（旧 UI 形态是 {value}）→ 修正：XAML 加静态 `{`/`}` TextBlock 装饰包住输入框，**存储值仍为裸名**（IsValidVarName 校验与 VarNames 落盘都是裸名，不把花括号存进数据）。修正后全量测试 `已通过! - 失败: 0，通过: 358`，重 publish 实机复验。

## 监控存入变量二改：默认不存（2026-12-25，用户反馈「现在是强制传递变量，默认是不放在变量里的；{} 删掉很丑」）
- 两点反馈：①原实现强制第 1 条规则必填存入变量 → 改为**默认全部留空=不存变量**，哪条规则需要引用用户才填名；②花括号装饰删除。
- 契约变更（空名语义改判）：`VarNames` 非空列表=显式模式——逐条非空名才存（值 i→{名}），**空名=该值只提取展示不存**（旧语义"回落 {名.N} 派生"废弃）；空列表=旧任务回落旧约定（值1→{VarName}，值N→{VarName.N}）**零变化**。Runner 基础名校验只在回落模式做；显式模式基础名不落值、变量登记（RegisterStepWrittenVar/CollectStepWrittenVars）也只登记非空 VarNames。新任务保存总是写 VarNames（逐条目允许空串）→ 落显式模式；全空=整步不产出变量，步骤照常 Completed。
- 弹窗：新规则行与首行默认空名（删建议名生成）；BtnOK 删「存入变量缺失」拦截；XAML 删花括号 TextBlock（恢复 Width=130）——注意 XAML 属性值 `Text="{"` 会被当标记扩展（MC3074，须 `{}{` 转义；本改后已无此需求）。
- 已知迁移边界（诚实记录）：**旧多规则任务**（VarNames 空、靠 {名.2} 派生）编辑重存后，2..N 规则名回填为空 → 重存后不再派生落值（Runner 运行不受影响，只有用户主动重存才变）；用户为唯一作者，需要时重填名即可。
- 测试：替换 1 用例（PartialExplicitNames：空名断言从"回落 {depth}"改判"不落 depth"）+ 新增 2 用例（全空不存仍 Completed / 旧任务无 VarNames 回落零变化）。**诚实记录：新断言未单独跑红**——新断言（depth 不落）与旧实现行为（depth 落值）互斥，红可由被替换的旧断言反向证明；命令 `dotnet test tests/UiTreeMonitor.Tests`，回执 `已通过! - 失败: 0，通过: 360`。
- 未做：实机 GUI 复验（用户明示"不用测试了"）；弹窗 UI 行为仅由 XAML/代码走读保证。

## 2026-12-25 触发器"触发变量+触发条件"重构 + 全局变量步骤筛选（分支 feature/trigger-var-picker）

- **需求（用户 2026-12-25，两条消息）**：①触发器编辑界面完全重构——三区 GroupBox"路子不对"，要"触发变量+触发条件"一幕了然：触发变量=任一之前步骤的变量（可按步骤序号筛选；每步基础变量 开始时间/结束时间/运行结果；步骤特有如循环的结束轮次、截图保存成功才算 ok）；时间也可作触发变量；数值条件=大小比较、布尔=true/false、文本=等于/包含/不包含/正则；多变量多条件可组合复杂逻辑。②其他所有可选变量的编辑界面同样支持按步骤序号筛选该步输出变量。
- **过程留痕（分级结论）**：本仓库无 charter/architecture.md（既有留痕体系承载，跳过说明同前案）；改动=触发器条件编辑 UI 重排 + 复用既有 `{N.结果}` 步骤寻址契约同族扩展（{N.开始时间}/{N.结束时间}/{N.成功}）+ 新增 Core 目录 StepVarCatalog + 触发器四运算符（为真/为假/不包含/正则）。不改模块对外接口、不加横切规则 → 本层（L3）做。
- **实现落点**：Core=StepVarCatalog（目录纯函数）+ TriggerCondEval（为真/为假/不包含/正则）+ TaskExpression.StepResultPattern 扩字段 + Runner 步骤记账（_stepRuns：开始/结束/ok）与 SubstituteText/触发条件求值；App=StepEditDialog 触发面板重排（触发变量+条件+值单表；多条件组合 GroupBox；边沿/防抖/冷却/超时/轮询收进"高级"Expander；删 CboGenSource/CboInsGenExpr）+ 头部全局"变量筛选"行（CboVarStepFilter 重建全部 16 处注册表变量下拉与触发变量下拉）+ RecordingPanel 传目录。
- **测试记录**：
  - 完成标准：目录条目/编号/stopAt 排除/禁用跳过正确；{N.成功} 等字段匹配与端到端替换；未定义序号 fail-closed；为真/为假/不包含/正则真值表；触发器端到端（Expression={1.成功} Op=为真 → fired）；JSON 往返不丢字段。
  - 命令：`dotnet test --filter TriggerVarRedesign` → `已通过! - 失败: 0，通过: 13`（红→绿：新类型未建时首跑编译失败=红，实现后 13/13 绿）。
  - 全量：`dotnet test tests/UiTreeMonitor.Tests/UiTreeMonitor.Tests.csproj` → `已通过! - 失败: 0，通过: 373，已跳过: 0，总计: 373`（EXIT=0）。
  - 构建：`dotnet build src/UiTreeMonitor.App/UiTreeMonitor.App.csproj` → `已成功生成。0 个错误`（6 警告均既有：CS8632×4 A11ySharedUx、CS8604×2 MainWindow，非本次引入）。
  - 实机验收（uamcp，dist 实例 pid 33564，任务"测试弹窗"3 步；全程只验不改，插入已取消）：
    - 非触发器弹窗（编辑通知步骤）：变量筛选行出现；CboInsNotifyTitle 条目=内置 5 + 任务变量 2 + 步骤1×6 + 步骤2×4，**自身步骤3 正确排除**（stopAt）。
    - 插入触发器弹窗（"新增触发器"）：新布局=单表"触发条件"GroupBox + "多条件组合" + "高级"Expander **默认折叠**（CboGenEdge/Hold/Cooldown/Timeout/Poll 不在树上）；旧三区 GroupBox 与 CboGenSource 已消失；副标题新文案。
    - 触发变量下拉 23 条：⏱时间 + 步骤1×6（含 value1/value2）+ 步骤2×4 + 步骤3×4 + 任务变量 + 内置 + ✎手动表达式。
    - 选"步骤2·截图 → 成功"：TxtGenExpr 整替 `{2.成功}`；运算符级联=[为真(选中), 为假]；**值行与比较类型行消失**（TxtGenThreshold/CboInsGenThreshold/CboGenCompareMode 不在树上）。
    - 选"⏱ 时间"：时间面板切换（CboGenTimeMode 出现）。
    - 筛选联动：CboVarStepFilter 选步骤1 → 触发变量下拉只剩步骤1 的 6 条（步骤2/3 条目消失）。
    - 选"步骤1→开始时间"：运算符级联=[= 等于, ≠ 不等于, 包含, 不包含, 正则匹配]，且**上次选的"为真"保留追加末尾**（keepOp 不丢旧配置）。
    - 保存条件：值填 12:00:00 → 列表新增 `2. {1.开始时间} = 12:00:00`，回执"条件已添加：{1.开始时间} = 12:00:00（共 2 条）"。
    - 取消：弹窗关闭，步骤树仍 3 步（插入放弃，任务 JSON 零改动）。
  - 失败项：无。
- **发布**：用户确认后 publish.ps1 → `Package done: Single exe 76.8 MB`（EXIT=0），dist 实例经 uamcp launch_app 启动验证。

## 触发变量级联二改：先选步骤再选变量 + {last}→{lastResult} 改名（2026-12-28，用户看 dist 实机截图后三条反馈）

- **反馈原文要点**：①「index/round/total 好像只对循环有意义吧」；②「last、lastOk 没必要（在触发变量里），选择对应步骤的结果不就可以了，所以应该把输入列表改成两个，一个是选择步骤，选择好步骤后下一个列表刷新出可以选择的变量，默认变量 {last} 改成 {lastResult}」；③「截图还多了步骤1的变量 value1 和 value2」（=任务变量与步骤产出同名重复列两遍）。
- **过程留痕（分级结论）**：同上节触发器重构案——无 charter/architecture.md（既有留痕体系承载）；改动=触发器选择 UI 级联化（同一弹窗内）+ 内置变量改名（引擎写入键 + 快照层别名，读取契约向后兼容）+ 下拉去重（展示层）。不改模块对外接口、不加横切规则 → 本层（L3）做。
- **实现落点**：
  - App StepEditDialog：触发变量行改两级级联——`CboGenVarStep`（⏱时间 + 之前各步骤 + ✎手动表达式，默认选中 ⏱时间）→ `CboGenVar`（选中步骤后 FillGenVarCombo 刷新出**仅该步**产出条目；选中即填表达式并配运算符，选中态保留）；`index/round/total`/任务变量/`last`/`lastOk` 从触发选择中消失（级联结构天然收窄；index/round/total 引擎保留，循环内表达式照常可用）；LoadGenCondToEditor 按表达式反填两级下拉（对不上目录=手动态，表达式原样保留）；「＋新条件」复位步骤下拉到 ⏱时间；头部变量筛选行不再管触发下拉（它本身就按步骤选），tooltip 同步改；RebuildVarComboItems 去重——任务变量与步骤产出 VarLabel 同名只留步骤条目。
  - Core：内置变量改名 `last`→`lastResult`（SetLastVars 写入键 + 全部注释）；**旧任务兼容**=VarsSnapshot 快照层别名（lastResult 存在且用户未自己声明 last 时，`{last}` 继续解析到同值）——改名不炸旧任务；ComputeVarChanges 排除表加 lastResult。
  - RecordingPanel 插入触发器预填条件 `{last}`→`{lastResult}`；VariablesDialog/RecordingPanel.xaml/StepEditDialog.xaml 提示文案同步。
- **测试记录**：
  - 替换 4 处旧断言（`Variables["last"]`→`["lastResult"]`：单拍/条件不满足/计算失败/内置记账）；新增 1 用例 `Runner_LastRenamedToLastResult_OldNameStillResolves`（新名落账 + 新名引用 + **旧名 {last} 别名仍解析**）。
  - 命令：`dotnet test tests/UiTreeMonitor.Tests/UiTreeMonitor.Tests.csproj -c Debug` → `已通过! - 失败: 0，通过: 374，已跳过: 0，总计: 374`（EXIT=0；373→374=新增别名用例；新增用例红未单独跑——实现前 `{last}` 落账不存在、旧名解析与旧实现行为一致，红由断言互斥性说明）。
  - 构建：`dotnet build src/UiTreeMonitor.App` → `0 个错误`；改动文件（StepEditDialog/Runner/VariablesDialog/RecordingPanel）零警告，其余 12 条均既有。
  - 未做：实机 GUI 复验（本次未 publish，dist 仍在跑 12-25 版 exe）——级联交互行为由 XAML/代码走读保证；用户下轮 publish 后实机看效果。
- **失败项**：无。

## 变量选择统一级联 + 内置变量退场 + 步骤字段英文化（2026-12-28，用户两条指令：统一修改 + 变量全英文名）

- **反馈原文要点**：①「怎么还是这样，我让你统一修改」（RCA：L2 同一能力两套入口形状——上轮级联只落在触发器行，其余 15 处仍是扁平列表）；②「删除 lastResult 到 total 所有变量，后面的结果、成功、时间等都改成英文，变量要用英文，index 和 total 只有循环步骤才有」；③「引擎留别名兼容旧任务——不要兼容旧任务」（回收同名兼容设计）。
- **过程留痕（分级结论）**：同前案——无 charter/architecture.md（既有留痕体系承载）；改动=同一弹窗能力族的入口形状统一（展示层）+ 变量命名契约改版（步骤字段引用 {N.字段} 英文化，功能级契约，落在类型/正则定义单源；不留旧名别名）+ 内置变量语义收缩（index/total 收进循环语境、全局内置从全部选择列表退场）。不改模块对外接口、不加横切规则 → 本层（L3）做。
- **实现落点**：
  - **统一级联（App StepEditDialog）**：12 处"插变量"下拉全部改 [步骤▼][变量▼] 两级（XAML 每处插 CboVarStep<Suffix>，代码后置 `_varCombos` 注册表带步骤下拉，StepPickerOf 按 DockPanel 声明序取右侧步骤下拉）；步骤下拉条目=「选择步骤…」占位 + 各步骤（序号·短标签）+「任务变量」，默认占位=变量下拉禁用；FillCascadeVarCombo 按步骤 Tag 刷新（实际步骤=该步产出 / TASKVARS=任务声明表 / 占位=清空禁用）；4 处「存入变量名」bare 下拉只列任务变量；头部变量筛选行（RowVarFilter/CboVarStepFilter/WireStepFilter/StepItemsForFilter）整体删除（被级联取代）；触发器级联与插入级联共用 StepPosLabels 去重清单。
  - **步骤字段英文化（Core）**：`{N.Result}/{N.Ok}/{N.StartTime}/{N.EndTime}`（TaskExpression.StepResultPattern + Runner.SubstituteText 分支 + StepVarCatalog 目录）；**不留中文名别名**（用户明示不兼容旧任务）——旧 `{1.结果}` 等不再被步骤寻址识别，按花括号字面量既有口径原样保留；错误文案统一英文字段。
  - **内置变量退场（Core Runner）**：`lastResult/lastOk` 引擎仍维护（输出侧总线：截图路径/错误文本/用户输入），但全部选择列表不再列出；`index/round/total` 全局写点删除——`index`（当前轮次）/`total`（目标轮数，次数模式=次数、时长/截至模式=目标描述文本）只在循环体每轮写入，循环外不存在（引用=fail-closed "变量 {index} 不存在"）；`round` 键不再写；`{last}` 快照别名删除；ComputeVarChanges 排除表=lastResult/lastOk/index/total。
  - **插入触发器预填改版（RecordingPanel）**：`{lastResult}` 预填→上一可用步骤 `{N.Ok}` 为真（目录 stopAt 过滤；先挂树再查目录）；无前序步骤=留空，编辑弹窗校验"请选择或填写触发变量"逼出级联选择；VariablesDialog/RecordingPanel.xaml/StepEditDialog.xaml 提示文案同步英文字段口径。
- **测试记录**：
  - 改版断言：TriggerVarRedesignTests 全量英文化 + `Build_LoopAddsIndexTotalRounds_NonLoopDoesNot`（循环步 index/total/loopRounds、非循环步无）+ `Loop_IndexTotal_ResolveInsideLoop`（子步骤存 {index}/{total} 两轮后="2/2"）+ `Loop_IndexOutsideLoop_FailsClosed`（循环外引用=任务失败）+ 正则负例补 `{1.成功}` 不匹配；Batch3 补 `Runner_StepResultRef_OldChineseFieldName_LeftLiteral`（中文字段=字面量不解析）；UnitTest1 别名用例改 `Runner_LastRenamedToLastResult_OldNameNotResolved`（{last} 引用=fail-closed 失败 + lastResult=错误文本记账）；total 退场断言（ContainsKey("total")=False）；index 内置引用改声明变量。
  - 红绿过程：首跑 2 红——①别名用例期望 lastResult 仍是前步值，实际被失败步按既有口径覆盖为错误文本（引擎行为正确，断言改 Contains("{last} 不存在")）；②中文字段负例预期 Failed，实际=字面量 Completed（不识别≠报错是既有通用口径，改断言 b="{1.结果}" 原样）。
  - 命令：`dotnet test` → `已通过! - 失败: 0，通过: 377，已跳过: 0，总计: 377`（EXIT=0；374→377=+3 净新增：循环 index/total ×2、中文字段字面量 ×1）。
  - 构建：`dotnet build src/UiTreeMonitor.App -o _buildtmp_verify` → `已成功生成。0 个错误`（7 警告均既有）；直写 bin 因用户自测中的 Debug 实例（pid 22136）锁文件 MSB3027，未动该实例，改独立输出目录验证。
  - 未做：实机 GUI 验收（用户明言"停止，我自己测试"，不再启动/操作实例）——级联形状与英文字段由 XAML/代码走读 + 目录/引擎单测保证；等用户下次构建后实机看效果。
- **失败项**：无（上述 2 处首跑红均为测试断言错位，引擎行为经核对为既有正确口径）。
- **残留与未覆盖**：旧任务里的中文步骤字段引用（{N.结果} 等）升级后会变成字面量不报错——用户明示不兼容旧任务，接受；旧任务若引用 {last}/{round}/{total}/{index}（循环外）会在运行期 fail-closed 报"变量不存在"，错误文案可定位。

## 默认态聚合变量 {ok}/{startTime}/{endTime}（2026-12-28，用户指令：默认不特意选择步骤=前面运行结果聚合 + 三轮确认定口径）

- **反馈原文要点**：①「默认不特意选择步骤，则右侧结果变量为前面运行所有结果交集，时间为第一步骤的开始时间和上一步骤的结束时间」；②选项确认回复：「每个步骤都要OK \ STARTTIME \ ENDTIME，OK是每个步骤都OK才算OK（截图步骤需要保证截图数据保存完成才算ok），STARTTIME \ ENDTIME 第一步骤开始时间，上一步骤结束时间」。
- **过程留痕（分级结论）**：同前案——无 charter/architecture.md（既有留痕体系承载）；改动=引擎替换入口新增三个保留名（功能级契约，落在 TaskExpression.AggregateVarPattern 单源）+ ShotPersister 逐帧落盘结果记账（内部状态，不改对外接口）+ UI 默认态列表（展示层消费目录）。不改模块对外接口、不加横切规则 → 本层（L3）做。
- **实现落点**：
  - **Core TaskExpression**：`AggregateVarPattern`（`\{(ok|startTime|endTime)\}` IgnoreCase）——保留名求值在 Runner，求值前于普通 {变量} 之前拦截（否则 {ok} 先被通用替换当未定义变量抛错）；用户自建变量占这三个名会被保留名遮蔽（注释已标明）。
  - **Core RecordingTaskRunner**：SubstituteText 首段聚合替换——`EvalAggregateOk`（等待本运行全部 ShotPersister 后台帧出结果（上限 10s，等待在 _varsGate 外）→ 全部落盘成功再 AND `_stepRuns` 全部 Ok；超时 fail-closed 抛错、有帧保存失败=False；尚无已执行完步骤=抛错"尚无已执行完的步骤"）+ `EvalAggregateTime`（{startTime}=已执行集 min(Start)、{endTime}=max(End)，并行组下=最早开工/最晚收工；空集 fail-closed）。快速截图路径入队时 `_persisterShotFiles.Add(frame.File)`（Run 启动清空）；慢速同步路线不入清单（保存已随步骤完成）。
  - **Core ShotPersister**：逐帧落盘结果表 `_results[file]=ok`（先记账再减 pending：等待方见条目=终态）+ `WaitForFiles(files, timeout)` → (Persisted, Ok)。
  - **Core StepVarCatalog**：聚合三件套条目 StepPos=""（不属于任何一步——步骤下拉按 StepPos 分组天然不列出；tooltip 带口径说明）。
  - **App StepEditDialog**：FillCascadeVarCombo 默认态（步骤下拉未选）改调 FillAggregateVarCombo——列聚合三件套（前面有步骤时）/灰字「← 前面没有步骤」占位（编辑第一步时，聚合无从取数）；RebuildVarPickers 初始即填默认态（不等首次选择）；StepPosLabels 过滤 StepPos=""（触发步骤下拉不受聚合条目污染）；XAML 12 处步骤下拉 tooltip 补「不选（默认）=全部聚合」。
- **测试记录**：
  - 新增 AggregateStepVarsTests ×6：聚合三件套端到端替换（`^True\|HH:mm:ss\|HH:mm:ss$`）、大小写不敏感（{OK}=True）、第一步执行前引用 {ok}=任务失败含"尚无已执行完的步骤"、startTime/endTime 跨秒差 ≥200ms（1200ms 延时；首版 200ms 延时因 HH:mm:ss 秒级截断假红——断言口径错非引擎错，拉大延时修正）、目录聚合条目 StepPos=""、AggregateVarPattern 正负例（{oks}/{1.Ok} 不抢）。
  - 红绿过程：实现前编译红（CS0117 AggregateVarPattern 不存在）确认测试有效；首跑 1 红=span 断言秒级截断错位（测试口径，非引擎）。
  - 命令：`dotnet test tests/UiTreeMonitor.Tests/UiTreeMonitor.Tests.csproj -o _buildtmp_test2` → `已通过! - 失败: 0，通过: 383，已跳过: 0，总计: 383`（377→383=+6）。
  - 构建：`dotnet build src/UiTreeMonitor.App -o _buildtmp_verify` → `0 个错误`（7 警告均既有；运行实例锁 bin 的既有绕法）。
  - 实机：杀旧实例（pid 31296）→ uamcp launch_app 重启（新 pid 28968）——聚合列表形态（默认态三件套）待用户实机看效果。
- **失败项**：无。
- **残留与未覆盖**：①{ok} 的"保存完成"等待上限 10s——串行编码 30-45ms/帧，一次引用前积压 >200 帧的极端场景会 fail-closed 报"10 秒内未确认保存完成"（当前任务形态不产生该量级；真到了该调上限再调）；②保存失败的帧→聚合=False 但步骤自身 {N.Ok} 仍为 True（步骤寻址口径未动——改它影响既有引用语义，本次指令只针对聚合）；③用户自建变量名 ok/startTime/endTime 会被保留名遮蔽（与 lastResult 同先例，tooltip/注释已标明）。

## 触发器表达式改版 UI + 截图弹窗重叠修复（2026-12-29，用户三条指令：①截图弹窗文字重叠 ②触发器按草图改多行表达式+插入变量+计算符号（符号化不用文字）③保存时 dry_run 校验带位置）

- **反馈原文要点**：①「截图编辑弹窗文字重叠」；②「触发条件为多行输入，支持插入变量和计算符号把条件表述清楚，比如 (A∩B)或C，也支持手动编辑；计算符号：字符串 =/包含/不包含/正则；数字各种比较；布尔布尔运算；条件间集合运算（筛选加'集合'类），独立条件用 () 涵括」+ mid-turn 更正「∩/或 这里使用符号，不要使用文字，因为我打不出来才这样写」；③「保存触发器的时候要 dry_run 校验格式，不正确的提示哪里有错」。
- **过程留痕（分级结论）**：无 charter/architecture.md（既有留痕体系承载）；表达式引擎 TriggerExpression + 模型 Expression 字段 + TriggerCondEval.Compare 收口已在本会话上一条落地（393 全绿），本次=UI 消费层（StepEditDialog 编辑区重建 + RecordingPanel 预填）+ 布局 bug 修复，不改模块对外接口、不加横切规则 → 本层（L3）做。影响面检索：grep 全 App 层旧机制标识符（LstGenConds/_genConds/FillGenOps 等 24 个名）改后 0 残留；KindOfVarName/KindOfExpression 仅触发器自用随改版删除。
- **实现落点**：
  - **截图弹窗重叠修复（StepEditDialog.xaml PnlScreenshot）**：根因=Grid.Row=2 双占位（文件名 DockPanel 与 Hint TextBlock 同 Row 同 ColumnSpan，z 序 hint 在上遮输入行）→ 加第 6 行 RowDefinition，hint 移 Row 3，快速捕获 Row 4、每 N 拍 Row 5 重编号（20261229 改前即已存在，非本次引入）。
  - **触发器编辑区重建（PnlGenTrigger）**：触发条件=多行 TxtGenExpr（AcceptsReturn/Consolas/92 高）+ 示例 hint；插入变量行=级联 [⏱时间/步骤▾][变量▾] 点选**插入光标处**（不再整替+自动配运算符）；计算符号行=[字符串/数字/布尔/集合▾][符号▾] 级联（字符串= == != 包含 不包含 正则匹配；数字= == != > >= < <=；布尔= !；集合= && || ! ( )），二元符插入带空格；删 LstGenConds 条件列表/三按钮/PnlGenVar 条件值行/PnlGenLegacy/多条件组合 GroupBox（CboGenLogic/ChkGenNot）——组合语义全部进表达式。
  - **载入兼容（LoadGenTriggerBody/GenExpressionFromConditions/ConditionToExprText/SymbolOfOp）**：Expression 非空=直接反填；旧结构化变量条件=自动转表达式文本（为真→({e})、为假→!({e})、包含族=保留短词、其余=符号+单引号阈值，按 Logic && / || 连接，Not=!(...) 包裹）；纯时间条件=反填时间面板（⏱时间模式）；时间/元素条件无法进表达式（转写含变量条件的场景）→ TxtGenLegacyWarn 橙色警告"保存后随表达式生效移除"。
  - **保存 dry_run（BtnOk_Click Trigger 分支）**：⏱时间面板可见=纯时间触发（BuildTimeCondFromEditor 校验存 Time 条件、清 Expression）；否则 TriggerExpression.DryRun——错误带位置写 TxtError 留在弹窗不关闭；过关写 Expression 清 Conditions。解析契约=引擎既有（DryRun 空文本报"触发条件为空"逼出配置）。
  - **RecordingPanel 预填改 Expression 版**：上一可用步骤 `{N.Ok}` → `({N.Ok})`；无前序步骤=留空（保存校验逼出配置，不给恒真条件）。
- **测试记录**：
  - 引擎/模型/Runner 端到端已随上一条 TriggerExpressionTests ×12 全绿（含 DryRun 位置断言与 Runner 坏语法 fail-closed）；本次为 UI 层，XAML/代码走读 + 全量回归。
  - 实机补丁：首次实机核对发现功能缺口——无前序步骤时插入变量下拉只有「⏱ 时间」，表达式模式不可达（输入框恒禁用）→ 补「✎ 手写表达式…」选项（Tag=MANUAL：隐藏时间面板、启用表达式框、禁变量下拉），重建重启后复核。
  - 命令：`dotnet build src/UiTreeMonitor.App -o _buildtmp_verify` → `EXIT=0，0 个错误`（首跑 1 错=MC3000 XAML 属性值裸 &&/< 未转义——XML 注释里合法、属性值必须 &amp;&amp;/&lt;，修正后过；补丁后二刷 0 错）；`dotnet test -o _buildtmp_test2` → `已通过! - 失败: 0，通过: 393`（EXIT=0）。
  - 实机（uamcp，pid 23328）：①新建触发器弹窗布局截图=表达式框/插入变量/计算符号/时间面板各行无重叠（与旧版重叠 bug 同框对比）；②选「✎ 手写表达式…」→时间面板收起、表达式框启用（window 高度 495→416 佐证）；③写入坏表达式 `({ok} &&` 点确定 → TxtError=「触发条件有误：位置 9：表达式意外结束（缺操作数或右括号）」、弹窗不关闭（dry_run 拦截实测）；④改写合法 `({ok}) && ({a} 包含 成功)` 点确定 → 弹窗关闭、步骤树出现「⏱ 触发器：({ok}) && ({a} 包含 成功) ↑（子步骤 0 个）」+状态行回执；⑤右键步骤→✏编辑 重开 → 表达式逐字回显（get_element value 实测）、步骤下拉空、时间面板隐藏、无重叠（截图证据）；⑥清空步骤复原现场。
  - 截图弹窗重叠修复的实机核对未做（编辑截图步骤须先开含截图步的任务+元素捕获）——修复=XAML 行重编号静态走读（Row2 现仅剩文件名 DockPanel 单占位，hint 移 Row 3），构建过；待用户下次编辑截图步骤时目视确认。
- **失败项**：无（首跑 MC3000 为 XAML 转义笔误，构建期即拦下）。
- **残留与未覆盖**：①旧任务「时间+变量条件混合」载入=变量条件转表达式、时间条件丢弃（警告行提示；纯时间条件场景完整保留）——旧 UI 允许混搭但运行引擎按 Logic 组合，语义近似不逐一等价；②旧结构化条件的显式比较类型（数值/文本/忽略大小写/布尔）不随转写保留（表达式恒 Auto 口径）——显式类型经运算符语义可表达（如忽略大小写可用正则），不再提供入口；③多条件组合 Logic/Not 选择器删除，组合只能手写表达式（用户草图的意图即此）。

## 触发器编辑区二刷对齐草图（2026-12-29，用户反馈：高级删除/布局按草图/插入按钮缺失/计算符号下拉全空/两行下拉不等长/默认不要预写变量）

- **反馈原文要点**：「高级那部分删除，布局重新按照我给的设计，插入按钮怎么看不到？计算符号下拉框怎么都是空的，上下下拉框长度怎么不相等？触发条件输入框默认为空，不要一开始写入变量」。
- **证据通道记录**：E3 静态走读闭环（四个 UI 缺陷全部代码级定位，高置信）；E4 实机 uamcp 只读证据（get_ui_tree s70 + 弹窗截图 UIA 块）核对控件存在性与条目内容。跳过 E5（无需实验——缺陷均为逻辑类，构建+树读即证）。
- **逐项根因与修法**：
  - **计算符号两个下拉全空**：CboGenOpClass 在 XAML 无条目、代码无填充——构造期 SelectedIndex="0" 触发级联事件时 CboGenOpSym 尚未创建被放行，之后再无人补填 → 修=删 XAML SelectedIndex，构造函数显式 FillGenOpClass()（填「字符串/数字/布尔/集合」+置 0 级联填符号）。
  - **插入按钮缺失**：上一版做成了"点下拉即插入"（自作主张偏离草图）→ 修=按草图每行加「插入」按钮（BtnGenVarInsert/BtnGenOpInsert），下拉只选中、按钮把选中项插入光标处（符号插后复位可重复插）。
  - **两行下拉不等长**：DockPanel 各自带宽 170/110/150 → 修=两行并入同一 Grid 共享列（Auto/200/200/Auto），上下严格对齐。
  - **默认预写变量**：RecordingPanel.MenuInsertGenTrigger_Click 预填 `({N.Ok})` → 修=删除预填，新建触发器表达式默认空；变量下拉默认停「时间 / 步骤」占位（Tag=""，中性态=表达式框空且可编辑、时间面板隐藏）。
  - **高级删除**：Expander（边沿/防抖/冷却/超时/轮询）整块移除；保存不再解析写回这五项——编辑旧任务保留已存值、新建沿用 spec 默认（Rise/0/0/60s/300ms，模型默认值核实）。
- **级联索引变化**：RebuildGenStepCombo 条目=「时间 / 步骤」占位(0) + ⏱时间(1) + 各步骤 + ✎手写表达式(末)；LoadGenTriggerBody 载入分支相应改（表达式任务→✎手写、纯时间任务→⏱时间=1、空→占位=0）。
- **测试记录**：构建 `dotnet build -o _buildtmp_verify` → `EXIT=0，0 个错误`；全量 `dotnet test -o _buildtmp_test2` → `已通过! - 失败: 0，通过: 393`。实机：新实例（pid 13356）弹窗树实测=两「插入」按钮在树、变量下拉展开条目=「时间 / 步骤 / ⏱ 时间（等间隔 / 到时刻）/ ✎ 手写表达式…」（截图 UIA 块）；弹窗随后被用户手动关闭（用户在机自测）→ 停止 UI 自动化让现场。
- **失败项**：无。
- **残留与未覆盖**：①插入按钮点击的实机端到端（选变量→点插入→表达式出现引用）未走——用户正在自测该弹窗，自动化让现场，等用户反馈；②计算符号下拉展开的条目内容实机未见（构造期填充逻辑静态闭环+构建验证）；③高级五参数自此无 UI 入口（默认值合理；要调需手改任务 JSON——用户明示删除，接受）。

## 触发器三刷：插入按钮可视修复 + 定时器页签（2026-12-29，用户反馈：①插入按钮呢？②保留定时器——定时器是特殊触发器，按 tab 放进触发器弹窗）

- **证据通道记录**：E3 静态走读闭环（按钮不可见根因=布局算术：506px 弹窗 − GroupBox/Tab 内边距 ≈460px 可用宽，Auto 标签 70 + 200 + 200 + 按钮 46 > 460 → Auto 按钮列被挤出可视区；树里"在"但屏外，上一轮只查树未查可视区=误判可见，教训）；E4 实机截图目视核验按钮/页签/对齐。
- **修法**：
  - **插入按钮可见**：Grid 列 200/200 固定 → `1*/1*` 星号均分剩余宽——按钮恒可见且两下拉天然等宽（一石二鸟）。
  - **定时器页签**：GroupBox 内改 TabControl（TabGenMode）：「条件触发」页=表达式框+示例+两插入行+旧条件警告；「定时器」页=时间方式（等待间隔/绝对时刻）+页签说明"二者二选一，保存按当前页签生效"。触发变量下拉删「⏱ 时间」条目（定时器不再占变量下拉）；CboGenVarStep_SelectionChanged 删 TIME 分支（下拉只管变量级联）；保存判定 PnlGenTime.Visibility → TabGenMode.SelectedIndex==1；载入分支：表达式任务→条件触发页、纯时间任务→定时器页、空→条件触发页+占位。
- **测试记录**：构建 `-o _buildtmp_verify` → `EXIT=0，0 个错误`；全量 `dotnet test -o _buildtmp_test2` → `已通过! - 失败: 0，通过: 393`。实机（pid 37904，弹窗实截图 shot-164303-179 目视）：「条件触发/定时器」双页签在、两「插入」按钮可见、两行等宽对齐、表达式框空、计算符号分类="字符串"。
- **失败项**：无。
- **残留与未覆盖**：①插入按钮端到端点选（选变量→插入→表达式出现引用）未自动化走——用户正在弹窗上自测，自动化让现场；②「按tab将下面的步骤放在定时器下面」按"定时器设置收进定时器页签"实现——若用户原意是把步骤树里定时器下的子步骤展示也改，需再确认。

## 触发器四刷：占位去「时间」+ 符号分类重划（比较/计算/布尔/集合）+ 引擎补算术（2026-12-29，用户反馈：①为什么还有时间/步骤，只有步骤了 ②比较符号放在比较里，计算的应该是加减乘除等等各种常用计算符号）

- **证据通道记录**：E3 静态闭环（两处 UI 改动=下拉条目/文案级，代码确定性）；E4 引擎改动走测试闭环（新算术用例 3 条 + 全量回归）。实机弹窗目视未做——用户前台占用其他窗口，自动化不抢焦点（上上轮已目视验证布局，本轮只换条目内容）。
- **修法**：
  - **占位去「时间」**：触发变量下拉占位条目「时间 / 步骤」→「步骤」（定时器已独立页签，占位不再提时间）。
  - **符号分类重划**：字符串+数字两分类合并为「比较」（== != > >= < <= 包含 不包含 正则匹配）；新增「计算」= + - * / % 取余 + 括号；布尔/集合保留。分类下拉=比较/计算/布尔/集合。
  - **引擎补算术（TriggerExpression）**：词法 + - * / % 单字符 token；语法插入两级——优先级 `! > 比较 > 加减 > 乘除/一元负号`（ParseOr→And→Unary→Compare→Add→Mul→Primary，括号同时服务布尔/算术分组）；求值 fail-closed——操作数须数值（不变文化解析，非数值/除零=FormatException 带算术符与实际值），结果 0.### 文本回传比较层；裸算术（如 `({a}+1)` 单写）=报错「算术结果不能单独作为条件」而非静默不成立（轮询超时难排查）；一元负号支持 -5/-{a}/-(2+3)。比较层保留「缺少右操作数」结尾特判（旧测试文案锁定）。
- **测试记录**：`dotnet test -o _buildtmp_test2` → `已通过! - 失败: 0，通过: 396`（新增 3 条：算术优先级/括号/变量参与/一元负号；非数值+除零+裸算术 fail-closed；算术 DryRun 正例）。构建 `-o _buildtmp_verify` → `EXIT=0，0 个错误`。应用重启 pid 21024。
- **失败项**：无（旧「缺少右操作数」断言靠比较层结尾特判保持绿）。
- **残留与未覆盖**：①插入按钮选「计算」符号端到端实机点选未走（前台让用户）；②算术结果参与 Auto 比较——({a}+1) > 3 按数值比成立，文本操作数算术=运行期 fail-closed 报错（设计如此，无隐式拼接）。

## 触发器五刷：删「✎ 手写表达式…」下拉条目（2026-12-29，用户指令：手写表达式删掉；补充"用户可以直接把光标放在编辑框编辑，不用通过下拉列表提醒"）

- **修法**：RebuildGenStepCombo 删 MANUAL 条目（下拉=「步骤」占位 + 之前各步）；CboGenVarStep_SelectionChanged 删 MANUAL 分支；LoadGenTriggerBody 表达式载入分支 SelectedIndex=末项 → 0（占位中性态——表达式框恒可直接编辑，下拉无「手写」条目）；XAML/代码 tooltip 同步删 ✎ 文案。
- **测试记录**：`dotnet test -o _buildtmp_test2` → `已通过! - 失败: 0，通过: 396`；构建 `-o _buildtmp_verify` → `EXIT=0，0 个错误`；应用重启 pid 13328。
- **失败项**：无。
- **残留与未覆盖**：旧任务（含 ✎ 时代保存的任务）无迁移问题——该条目只是 UI 选择器，任务数据里无对应字段。

## 回放窗口层标题门修复（2026-12-29，用户反馈「怎么所有录制动作回放都出问题」→ 归因 → 拍板方案A；中途改拍方案B后回滚，终拍方案A）

- **分级结论**：对照 architecture 定位契约（path+sig 确定性逐层校验）——根因在窗口层身份把易变标题当致命判定，属 L2 契约内部矛盾（窗口枚举侧标题"只排序不剔除" vs sig[0] 标题哈希一票否决）；用户拍板方案A（窗口层标题失配降级为线索放行+记账），不改 spec 格式、不加版本，影响面=Core 两个判定点 + 注释，非横切规则。
- **证据通道**：E2 日志考古（logs/20261229_175554.log 三批失败全部"第 0 层（窗口）身份不符"）+ E5 哈希复算（python 复算 FNV-1a：yq7/b2w/6da 全对上，录完 7 秒即漂实锤）+ E3 代码走读（PathIdentity.IdentityPassed L120：Name 段录了必须全等）。修复后 E4 实机回放验证（logs/20261229_183225.log）。
- **修法**：`PathIdentity.WindowIdentityPassed`（纯逻辑新函数）——全等→放行无记账；仅 Name 段失配而 type/autoId 锚任一相符→放行+记账（Note 非 null）；锚全不符→拒绝（真漂移 fail-closed）。两个判定点接入：SpecResolver.FindRawByPathSig 窗口层（verified verdict 带记账 Reasons+detail）与 PixelRouteWin32.FindTopWindowsBySig（pixels 认窗同判据）。元素层（≥1）不动，仍走 IdentityPassed 全层严格。
- **测试记录**：`dotnet test tests/UiTreeMonitor.Tests -c Release -o _buildtmp_planA` → `已通过! - 失败: 0，通过: 402`（新增 6 条 WindowIdentityPassed：全等无记账/标题变放行带记账/type 漂移拒/autoId 锚救回/"-"跳过/仅type形态；首跑红=方法未存在编译失败，修 ReadLayer 方法头后全绿）。publish.ps1 exit 0（_publish_planA.log：Single exe 76.8MB，18:32），dist 版启动 probe 141 节点/32 控件。
- **实机验收**（用户自测回放「面板回放」）：原必死步骤 `ResolveBySpec: verified（7 层）；记账：窗口标题已变（期望 6da，实际'123 - 搜索 和另外 22 个页面…'）→ InvokePattern.Invoke → Succeeded → Effect probe 界面已变化 → OK`——第 0 层门已通；第二处 verified（12 层，记账 v8u）同样放行。任务整体仍 FAILED，残余两处均为**元素层/内容时序**问题（①第 1 层身份不符=上一步导航真漂移→按拍板跳过；②定位 verified 命中但元素无 InvokePattern=录制序列自带页面推进、后步骤锚定元素换人）——非窗口层契约缺陷，未顺手修。
- **失败项**：无（新增测试全绿；实机残余如实记账如上）。
- **残留与未覆盖**：①同名 proc 多同类窗且标题全变时，窗口选择退化为排序线索+深层校验（理论可失败不会点错，fail-closed 保住）；②"录制动作推进页面"类任务的步骤间时序依赖（导航等待/Pattern 预校验）是独立归因题，挂账未做；③v2/v3 spec 无版本迁移需求（本修复不动 spec 格式，旧任务直接受益）。

## Pattern Actions「Succeeded 无反应」归因（2026-12-29，用户反馈：操作 pattern 无反应、跨多个软件复现，AIW 同操作正常）——进行中

- **分级结论**：对照 architecture 定位/执行契约——现象=Actions 弹窗执行 pattern 返回成功但目标界面无可观察变化；影响面=App 层 PatternAction_Click 引用链，无契约变更，L3 本层归因。
- **证据通道**：E3 代码走读（已完成，两侧对照）+ E0 对照开源工程 accessibility-insights-windows 本地克隆 + 联网核对 axe-windows main 源码；E4 插桩实证（进行中：[ACTION] 分支插桩已落地待复现）。
- **E3 已证事实**（全部 file:line 级核对）：①两侧同版 Axe.Windows 2.4.2、同款反射 Invoke（AIW BaseActionViewModel.InvokeMethod → ControlPatternAction.RunAction → method.Invoke；我们 PatternActionRunner.Run → method.Invoke）；②AIW 全链 UI 线程 STA+模态对话框，我们同款（PatternActionView DispatcherTimer/ExecuteNow 在 UI 线程；PatternActionDialog 模态）；③axe DesktopElementExtensionMethods.PopulateAllPropertiesWithLiveData 确实填充 Patterns（element.Patterns = A11yPatternFactory.GetPatternInstance(...)），且其内部第一步 element.Clear() 会 Dispose 全部旧 Pattern（InvokePattern.Dispose → Marshal.ReleaseComObject(_pattern)）；④关键结构差异：AIW 点击时刻经 ControlPatternAction 按「当前 SelectedElementContext」从 DataManager 解析 Pattern，我们按 _detailsA11yElement.Patterns[patIdx] + ResolveLiveDetailsElement 重解析——后者有**三分支**且 FRESH/MIDDLE 分支零观测（MIDDLE=重解析成功但无同名 Pattern，静默沿用捕获引用，连状态栏提示都没有）；⑤ResolveLiveDetailsElement 的 Populate 异常全被吞（axe 扩展方法 catch{ReportException}）→ Patterns 可为 null → FindPatternByName 返 null → 落 MIDDLE。
- **对照组（天然 E4 证据）**：回放路径同 Runner 同反射同 .NET 8 进程（logs/20261229_183225.log：Run() called: element.UniqueId=0 → Invoke Succeeded → Effect probe 界面已变化）——**新鲜元素+新鲜 Pattern 调用有效**。差异收窄到 Actions 路径 Run 时刻实际持有的 Pattern 实例与其年龄（哪个分支、是否 stale、元素是否被换人），现有日志无法观测。
- **插桩（E4 已落地）**：PatternAction_Click 点击时刻缓存元素身份（pid/name/rect/patternName）+ 三分支判定（FRESH/MIDDLE/STALE，FRESH 附 liveEl pid/rect）+ PatternActionDialog 打开时实际持有元素身份（UniqueId/pid/name）。Debug 构建 EXIT=0。
- **待办**：publish → uamcp 受控复现（记事本标题栏最大化按钮 Invoke：调用后窗口最大化=效果可见）→ 按分支+落点定案。

### 【定案】根因=参数输入控件无回写绑定（E2+E4 双实锤，置信度：高）

- **E2 决定性证据**（logs/20261228_170651.log）：三次 `SetValue` 的 Runner 日志参数列表全空——`17:50:57.257 Invoking SetValue()` / `17:51:38.505 Invoking SetValue()` / `17:51:58.121 Invoking SetValue()`。Runner 的日志格式是 `Invoking {method}({string.Join(", ", params)})`——空括号=传进去的参数就是空串。
- **E4 对照实验**（本机受控复现，uamcp 驱动）：观察模式悬停记事本最大化按钮 → Actions → Invoke（无参）→ `✓ Succeeded` 且**记事本窗口真实最大化**（rect [1951,26,1249,759]→[1920,0,1920,1034]）。插桩显示 FRESH 分支、元素身份正确（pid 39840）。**无参动作一直有效**——与回放路径 Invoke 有效（logs/20261229_183225.log）互为印证。
- **问题核心句**：PatternAction 参数编辑控件（TextBox/ComboBox）只做属性赋值不做双向绑定，用户键入的值永远写不回 ParamVM.Value，ExecuteNow 收到的永远是构造初值——`SetValue` 跑空串、`Scroll` 跑第 0 枚举（ScrollAmount.NoAmount=空操作），调用真实成功（S_OK）但无任何可见效果（PatternActionView.xaml.cs:74/76，已修：SetBinding TwoWay）。
- **对照开源工程**（E0，accessibility-insights-windows 本地克隆）：AIW GeneralActionView 用 DataGrid ItemsSource=Parameters 双向绑定编辑 → 真实值可达调用，故"AIW 正常"。两侧同版 Axe.Windows 2.4.2、同款反射 Invoke、同款 STA UI 线程——执行机制无差异，差异全在参数采集 UI。
- **排除清单**（E3 走读+实测）：托管桥污染（UiaSession=原生 UIAutomationClient COM）、线程模型（全链 UI 线程）、Axe 版本（2.4.2 同款）、Dispose 断连（回放路径证明同进程新鲜调用有效）、Axe stub（pattern 方法=真 COM 包装）。
- **修法**：PatternActionView 构建参数行改 `SetBinding(TwoWay)`——TextBox.Text（UpdateSourceTrigger=PropertyChanged）与 ComboBox.SelectedItem 绑回 ParamVM.Value；EnumParamVM 同改。
- **测试记录**：Debug 构建 EXIT=0（0 个错误）；全量 `dotnet test -o _buildtmp_paramfix` → `已通过! - 失败: 0，通过: 402`。
- **顺带落地的观测增强**（E4 插桩，保留）：PatternAction_Click 记录点击时刻 Details 元素身份（pid/name/rect/patternName）+ 三分支判定（FRESH/MIDDLE/STALE，MIDDLE=重解析成功但无同名 Pattern 静默沿用捕获引用——此前完全无观测）；PatternActionDialog 打开时记录实际持有元素身份（UniqueId/pid/name）。
- **残留与未覆盖**（如实记账，未顺手修）：①MIDDLE 分支静默 fail-open（重解析锚=`_lastHoverResult` 而非 Details 元素，Details 锁定的录制场景会解析到无关元素且误标 FRESH）+ 捕获引用无活性检查（POI 替换 Dispose 后 Invoke 的行为未实证）——待用户下次复现拿到分支日志再归因；②历史 Expand→E_FAIL（provider 拒绝，无 0x80004005 中文解释）；③Collapse→0x80131509（引用失效路径）。

## 【定案+修复】20261230 8:35 崩溃=诊断插桩裸读 dynamic ProcessId

- **现象**：打包版今早 8:35:59 崩溃（.NET Runtime 1026 未处理异常，进程终止）。
- **根因（置信度：高，事件日志堆栈实锤）**：20261229 A 线插桩在 `PatternActionDialog..ctor` 裸读 `element.ProcessId`——A11yElement 的 ProcessId 是 dynamic（SimpleProperty 缓存），FRESH 分支 `ElementFromPoint` 新建的元素没跑属性填充，缓存缺 ProcessId → 返回 null → `RuntimeBinderException: Cannot convert null to 'int'` → 崩溃。日志链吻合：`Actions clicked (Edge 地址栏) → Resolve branch: FRESH → ctor 读 pid 崩`。
- **修复（commit 本次）**：①PatternActionDialog ctor：ReadName+ProcessId 诊断读值收进 try/catch（pid 缺省 0）；②MainWindow PatternAction_Click「Actions clicked」诊断块整体 try/catch（BoundingRectangle 同为 dynamic，同类隐患）；③已核查 FRESH 分支 pid/rect 读值原本就在 try 内。
- **测试记录**：Debug 构建 EXIT=0；`dotnet test UiTreeMonitor.sln` → `已通过! - 失败: 0，通过: 402`；publish EXIT=0（76.8MB 08:38 exe）；实机回归——复刻同场景（悬停 Edge → Actions），且真实使用中连续 3 个弹窗以 `element pid=0`（正是崩溃触发条件）正常打开、Scroll(SmallIncrement,SmallIncrement)→Succeeded，进程存活。
- **教训落点**：A11yElement 所有 dynamic 属性（ProcessId/Name/BoundingRectangle…）读值必须 try/catch 兜底——诊断/日志代码不许成为崩溃点。

## 【小改】20261230 Run action 支持连续点击（用户反馈：点一次就置灰）

- **改法**：PatternActionView 删掉一次性 `_executed` 门；Delay=0 路径执行完立即恢复按钮（倒计时路径原本就在 Tick 里恢复）。置灰本意是防重复提交，实际把"调参数重跑"堵死了——Pattern 动作调试需要连续执行。
- **测试记录**：Debug EXIT=0；402/402 绿；publish EXIT=0（08:42 exe）。实机：打开 ValuePattern 弹窗连点两次 Run action → 日志两条 `Invoking SetValue()` + 两次 `Run() → Succeeded`（08:43:14 / 08:43:25），每次点击后按钮 enabled=true。

## 【分析】20261230 '面板回放' 任务三次运行失败归因（用户日志 20261230_084250.log，只分析未改码）

- **09:42 run**：步骤「Invoke 添加新标签页」(Notepad note-20261230.txt) 第 0 层窗口身份不符（实际候选=无名 Pane / MenuBar 层失配）→ fail-closed 拒绝。目标窗口形态已变（关闭/改名/换实例），具体哪种未定位（缺现场窗口清单）。
- **09:49 run**：首步即任务栏像素步——录制时已 pixels-fallback（语义定位属性全空，_elem='Microsoft Edge - 1 个运行窗口 已固定'任务栏按钮），回放 capture_invalid 拒绝（设计如此，Win11 任务栏岛窗身份不可读=已知限制）。
- **09:54 run（关键）**：前两步过（第 2 步定位跳过+effect probe 记 OK），第 3 步「Invoke 输入搜索词」定位 verified 14 层但 live 元素无 InvokePattern → fail-closed「Pattern 不存在」。**录制侧证据（09:53:53.034）**：`[semantic-probe] click 上溯到可交互祖先: '输入搜索词'(Edit) → '输入搜索词'(Group) InvokePattern.Invoke`——录制时点击搜索框被上溯到 Group 祖先记 Invoke；回放时同路径元素的 InvokePattern 不在（Edge 网页控件 pattern 集不稳定）。这正是 planA 记账里的已知残余"定位 verified 命中但元素无 Pattern"的实锤案例。
- **候选修法（未拍板不动手）**：回放侧对"录制的语义动作源自真实鼠标点击"的步骤加降级链 Invoke缺失→真实鼠标点击元素矩形中心（区别于 DoDefaultAction 空操作问题）；或录制侧对 Edit 点击不上溯 Group 记 Invoke（焦点点击本不需要 Invoke）。

## 【清挂账】20261230 三项：①重解析锚错位+MIDDLE fail-open ②E_FAIL 中文解释 ③0x80131509 改判

- **①锚点修复**：PatternAction_Click 重解析锚点从 `_lastHoverResult`（悬停结果）改为 **Details 元素自身**（`_detailsA11yElement.BoundingRectangle`+`TreeSampler.ReadRuntimeId`，均兜底 try/catch）；Details 读不到且未锁定（Details==悬停）才回落悬停结果。`ResolveLiveDetailsElement(rect, rid)` 改参数化签名。分支日志带 `anchor=details/hover(回落)/none` 源标记。锁定场景（烧杯/截图拾取）不再解析到悬停的无关元素误标 FRESH。
- **①MIDDLE 去静默**：重解析到同一元素但无同名 Pattern 时，状态栏提示「重解析成功但新鲜数据中无 {patternName}（元素 pattern 集已变化），暂用捕获时的引用执行」——与 STALE 同等可见性，不再静默 fail-open。
- **②**：ExplainHResult 补 0x80004005 E_FAIL 中文解释（provider 未说明原因的通用失败，常见于网页控件拒绝/页面未就绪）。
- **③改判定案**：0x80131509 = COR_E_INVALIDOPERATION（provider 抛 .NET InvalidOperationException 经 COM 封送）。证据：E5 对照实验中 FRESH 分支刚重解析的新鲜元素对无滚动条文档 Scroll 返回此码（消息"Operation is not valid due to the current state of the object"）——"缓存引用过期"旧解释被推翻（新鲜引用同样返回）。新提示以"当前状态不允许该操作"为主、引用过期降为次要可能；引用失效的主标记改口 0x80040201。两处旧注释同步改口径。
- **测试记录**：Debug EXIT=0；402/402 绿；publish EXIT=0（10:12 exe，pid 496）。悬停→Actions 的 anchor 标记实机核验被用户侧鼠标活动打断（不抢前台）；锚点机制在未锁定场景行为与原路径等价（同一 rect 源），锁定场景留待用户真实烧杯/截图流程验证（分支行 anchor= 即证据）。

## 【定案+修复】20261230 pixels 步 window_ambiguous 回归——方案A误伤 pixels 唯一性（commit 本次）

- **现象**（用户日志 20261230_101254.log）：'面板回放' pixels 步失败，候选清单里明明有目标窗口（hwnd=2957728「*uamcp 用 ValuePattern 写入这句话。 - Notepad」），却报 `[window_ambiguous] 身份相符的窗口有 53 个`。
- **根因（置信度：高，E3+日志实锤）**：昨天 3b30de0 方案A把 `PixelRouteWin32.FindTopWindowsBySig` 的窗口层判据整体切到 `WindowIdentityPassed`（标题失配放行）。structure 路线成立（下层元素层提供唯一性），但 **pixels 步只有窗口层一层身份**——所有顶层窗口 type/autoId 全一样（Window/空），标题一降级 → 53 个窗口全部 Passed → ambiguous 拒跑。候选清单里有目标窗口没错，错在判据失去区分力。
- **修法**：两级匹配。①标题哈希全等（strict）优先——pixels 窗口层唯一区分段；②strict 无命中（标题真变）才方案A降级（type/autoId 锚+记账），降级命中用 spec 录制标题字符串收窄。两级都多命中仍 ambiguous 拒跑（"多开=不猜"拍板不变）。ReplayClick 与 pixels 触发器两个调用点同函数同修。
- **测试记录**：新增 PixelWindowMatchTests 3 条（真实桌面往返）：strict 精确找回真窗、降级+标题收窄找回真窗、无线索时降级放行仍工作。全量 412/412 绿；publish EXIT=0（10:36 exe，pid 15236）。用户实测路径：重跑 '面板回放'，pixels 步应过（标题未变走 strict；Notepad 改动致 '*' 前缀变化走降级+收窄，日志有记账行）。

## 【拍板落地】20261230 像素步窗口锚失败→退化为绝对坐标盲点（用户拍板：宁盲点不拒跑）

- **背景**：用户录任务栏点击被拒录（capture_invalid）。归因：点击点 (2739,1051) 实测落在**副屏任务栏**（Shell_SecondaryTrayWnd，UIA 窗口层 Name/AutoId 全空，sig=7v）——主屏任务栏（Shell_TrayWnd，UIA Name='任务栏'）有锚能正常录。用户拍板：窗口锚失败→完全退化纯像素位置点击（推翻 20261222"宁缺毋猜"在该场景的适用）。
- **改了什么**：①录制端 MakePixelsRecord：窗口锚门失败不再落空 spec 不可执行记录，改落 `spec:v3|route=pixels-abs|at_abs=x,y`（BuildAbsSpec），ElementName 标"(pixels·绝对坐标·无窗口锚)"；②回放端 PixelRoute.ReplayClick：识别 AbsRouteTag → ReplayAbsClick——SendInput 屏幕绝对坐标盲点，落点下方现状只记日志不拦截；③旧版空 spec 记录（数据里无坐标，无法恢复）保持 capture_invalid 并提示重录；④监控步（截图源）必须认窗，保持 fail-closed 不动。
- **测试记录**：新增 PixelRouteAbsSpecTests 5 例（编解码往返/非法格式/负坐标）→ 409/409 绿；publish EXIT=0（10:35 exe）；实机端到端——录制中真点副屏任务栏 Edge 图标 → 日志 `退化绝对坐标像素步`（10:36:09.883）→ 停止录制 → 全部回放 → `PixelRoute: 绝对坐标盲点 (2739,1051)，落点下方 根窗「」（只记录不拦截）`→ `点击 (2739,1051) OK（绝对坐标，无窗口锚）`→ `Action step OK ... Succeeded`（10:36:25.9）。此前必 capture_invalid 的同场景现已录上并回放成功。
- **风险声明**：绝对坐标步盲点不校验落点（分辨率/任务栏位置变化会点错位置）——用户知情拍板的取舍；步骤名带"无窗口锚"标记可辨识。旧任务里的存量空 spec 像素步需删除该步或重录。
- **附带观测（未定位）**：回放完成后 ~30s 旧实例（25236）静默退出（零 WER、日志干净收尾），uamcp owned 看护自动拉起新实例（15236）——原因未定位，与回放逻辑的因果未证实；再遇抓现场。

## 【修缺陷】20261230 像素步回放窗口定位失败拒跑 → 降级为录制时绝对坐标盲点（用户拍板）

- **现象**：老任务'面板回放'第 2 步（Notepad 窗口内像素点击）回放失败 `[window_ambiguous] 54 个候选`。第 1 步（主任务栏像素步）成功。
- **归因**（E2 日志 20261230_103655.log + E3 代码走读，闭环）：录制时标题=`*uamcp…123 - Notepad`，回放时用户多打了字→标题哈希失配→strict 0 命中→方案A降级（只剩 ControlType 锚）→所有顶层窗 ControlType 都是 Window→54 个全"相符"→兜底收窄用"标题字符串全等"→标题恰好变了→0 命中→拒跑。**问题核心句：降级收窄用"标题全等"当线索，而降级本身只因"标题变了"才触发——线索在它唯一服务的场景里必然失效**（置信度高，日志+代码双证）。
- **方案（用户拍板）**：像素路线失败时退化成纯坐标——把 20261230"宁盲点不拒跑"契约从录制端延伸到回放端。实现：①`PixelRouteChecks.ShouldDegradeToBlind`（仅 window_not_found/window_ambiguous 降级；尺寸偏差/最小化/遮挡仍 fail-closed——环境根本变了或目标已锁定，盲点大概率点错对象）；②`RecordedAbsPoint`=录制 winrect 左上角+录制相对偏移；③抽 `BlindClick` 核心供 abs 步与降级共用；④ambiguous 文案改"按录制时坐标盲点降级"。
- **验证**：PixelRouteAbsSpecTests 增 2 例（降级判据、坐标换算）→414/414 绿；**实机 E2E**（手工构造等价任务'盲点降级验证'，旧任务 json 随被杀实例丢失）：日志链 `方案A降级放行 → 54 候选 → window_ambiguous → 盲点 (577,465)（=377,165+200,300 换算正确）→ 点击 OK → Action step OK → Succeeded`。
- **过程留痕（发版踩坑，重要）**：`dotnet publish -o dist --self-contained false` 只更新散装 dll，**不会重建 dist\UiTreeMonitor.exe 单文件 bundle**（80MB 自包含，优先加载内嵌程序集）——首次 E2E 因此跑的还是旧代码（旧文案实证）。发版必须走 `publish.ps1`（self-contained+single-file）。分级结论：对照 charter 无条目变假话；pixels 回放契约变化已在本条记录，architecture 未单列 pixels 降级细节（契约在代码类型定义，功能级）。
- **风险声明**：降级盲点不跟随窗口移动、不校验落点遮挡（落点下方是什么点什么，日志只记账）——用户知情拍板；Notepad 实测落点被 Edge 覆盖时点击落在 Edge 上=设计内行为。

## 【修缺陷】20261230 UIA 事件通道录制键入步落 spec:v1 死格式——录制即死、回放必败（用户报障）

- **现象**（用户日志 20261230_105643.log）：重录'面板回放'任务的键入步（ValuePattern.SetValue），回放报 `元素未找到: spec 格式过期（v1；v3 起要求 route 路线声明），请重新录制该任务`（MainWindow legacyMsg，L2055）。
- **归因**（E2 日志 + E3 代码走读，闭环）：录制端有两条语义通道——①鼠标钩子通道 RecordingPanel.BuildSpec 产 `spec:v3|route=structure|…`（rid 不写入）；②**UIA 事件通道 EventListenerCore.HandleEvent L551-554 仍产 spec:v1**（autoId/name/type/class/rect/rid 元素自身属性），键入类 ValuePattern.SetValue 步走这条通道 → 录制即死（回放端只认 v3）。双通道契约脱节：鼠标通道升级 v3 时事件通道漏改。**问题核心句：键入步的 spec 由事件通道产出，而该通道停留在 v1 死格式——录制成功只是记账成功，回放必败**（置信度高，旧代码 L553 原文+用户日志四次 v1 失败实证）。
- **修法**：事件通道 ElementPath 生成改走 `BuildReplayableSpec`——(pid, rid) → `SpecResolver.BuildPathSigByPid`（枚举可见顶层窗按 pid → ControlView 树深搜 rid → path+sig+title）→ 复用 `ComposeStructureSpec` 拼 `spec:v3|route=structure`（与鼠标通道同一拼装函数，单源）。(pid,rid) 记忆化挡键入连发（每键一事件）；构建失败（rid 不在可见树）→ 空串+RECORD 日志"事件通道 spec 构建失败…请改用鼠标通道录制"，**绝不落回 v1**。
- **测试记录**：新增 EventListenerSpecTests 3 例（ComposeStructureSpec 解析=v3+route=structure+path/sig 往返；中文字段 Esc 转义且 Parse 还原；不含 rid 段）→ 全量 417/417 绿；publish.ps1 EXIT=0（dist\UiTreeMonitor.exe 11:03:31）。
- **实机 E2E**（新实例 pid 41668，录制 Notepad 真实键入 → 全部回放）：录制日志 `AppendRecord merge[uia Value Changed]: ValuePattern.SetValue(事件通道E2E123)`（键入连发合并正常）；回放日志多次 `ResolveBySpec: path+sig verified（3 层）→ 写后回读：Value='事件通道E2E123' ✓ → Action step OK → 成功`，全程无 "spec 格式过期"。日志：20261230_110338.log。
- **E2E 过程留痕**：uamcp type_text 走 ValuePattern 程序化写入**不过输入钩子**，被录制端输入锚守卫丢弃（`丢弃无输入锚事件…距上次用户输入 3419ms > 1500ms`）——E2E 必须用真实键击（点击落焦+SendKeys），程序化写入验证不了录制。
- **残留与告知**：①用户旧任务（含'面板回放' 10:58 版）里的 v1 键入步是死步，需删除该步重录（新版录制自动产 v3）；重录后回放 SetValue 会把目标内容覆盖为录制值。②BuildReplayableSpec 记忆化仅单槽（最近一个 (pid,rid)）——事件通道同一时刻只挂一个目标窗，够用。③构建失败空步的回放失败提示文案指向"改用鼠标通道录制"，尚未做事件通道重试构建。

## 【新功能】20261230 保存任务→任务管理列表同步刷新 + 右上角"已保存/未保存"状态（用户需求两项）

- **需求**：①录制回放页保存任务后，任务管理列表里已加载的同任务同步刷新（跑最新脚本，不再"移除再重新添加"）；②已保存的脚本被修改后要有可见状态——用户拍板：**右上角独立显示"已保存/未保存"**（初版挂任务名后的方案被叫停改版）。
- **实现**：①`RecordingPanel.TaskSaved` 事件（创建/保存/改名成功发脱离副本+落盘路径）→ MainWindow.OnPanelTaskSaved 按 Id 认亲原位换 entry.Task/Name/SourceFile/StepCount（RecTaskEntry 四属性 init→set）；②Core 加 `RecordingTask.SnapshotForDirtyCheck`（仅 Name+Variables+Steps 内容快照，不含 Id/时间戳）——落盘时存基线 `_savedJson`，RefreshTree 每次重评；③右上角 TxtSaveState（绿=已保存/橙=未保存）；④任务名点击改名补 `_currentTask.Steps = CloneSteps(_steps)`（顺手修缺陷：改名原本写 Steps 原列表，改结构后直接改名会落旧步骤）。
- **语义边界**：开始录制主动脱离已打开任务（`_currentTask=null`，"保存为新任务"语义）——录制不是"修改已存脚本"的路径，未保存状态只由右键编辑/变量表改动触发；运行中的 Runner 持有自己的旧引用不受同步影响，下次启动用新副本。
- **测试记录**：TaskDirtySnapshotTests 4 例（快照稳定性/原位改步骤/改名与变量表/列表级插入）→ 全量 421/421 绿；publish EXIT=0。**留痕：App 层编译错误（RecTaskEntry init-only CS8852）在 Debug dotnet test 全绿后才于 Release publish 暴露——App 不在测试工程引用链里，publish 是唯一全量编译门，App 改动必须 publish 验编译**。
- **实机 E2E**（用户实测 + 日志回执 20261230_160459.log）：双击'测试任务1'（3 步）→ 插入步骤保存 → `RecTask synced from panel: '测试任务1' (4 steps)`（16:05:40）→ 删一步再保存 → `synced (3 steps)`（16:05:44）——列表步骤数随保存实时刷新，用户确认测试 OK。右上角指示器由打开即基线（已保存）→编辑（未保存）→保存（已保存）驱动。
- **分级结论**：对照 charter 无条目变假话；对照 architecture 无契约字段变化（UI 层事件 + Core 只增只读快照函数），L3 本层完成。
