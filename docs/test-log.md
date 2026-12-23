# 测试记录

每条四样：测的哪条完成标准 / 跑的命令 / 回执关键行 / 失败项与处理结论。（2026-12-23 起建立；此前基线见 git log，不补造历史。）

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
