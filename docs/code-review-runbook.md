# GeneralUpdate.Core 代码审核 Runbook

> **适用对象**：`src/GeneralUpdate.Core`（约 2.4 万行）的 PR 审核、存量代码评审、重构前摸底。
>
> **行号基线**：master@0fa2840a（2026-12-20）。行号会随提交漂移，定位以**符号名**为准。
>
> **用法**：拿到一个变更后，按 §2 流程走；逐条过 §3 对应维度的检查单；任何改动都先过 §4 领域红线；不确定是不是新问题时查 §5 已知问题基线；收尾按 §6 验证。

---

## 1. 审核范围与准备

### 1.1 工程事实（审核前必须知道）

| 项 | 值 | 审核含义 |
|---|---|---|
| 目标框架 | `netstandard2.0;net8.0;net9.0;net10.0;net11.0` | 新 API 不得未经条件编译使用 net8+ 能力；netstandard2.0 靠 Bcl.AsyncInterfaces / System.Text.Json 兼容包 |
| Nullable | `enable` | 新代码可空注解必须完整 |
| AOT / Trim | net8+ 启用 `IsAotCompatible` + trim analyzer | 禁止新增反射序列化；新 DTO 必须注册进 `JsonContext/*JsonContext.cs` 源生成上下文 |
| 发布形态 | NuGet 包（11.0.0），public 即契约 | public API 收紧审核；`InternalsVisibleTo("CoreTest")` 供测试 |
| 关键依赖 | GeneralZip（多格式压缩包）、Microsoft.Data.Sqlite（有序报告 outbox）、SignalR.Client（推送） | 依赖行为变化影响多 TFM，需跨 TFM 验证 |
| CI | Windows 全量测试 + Ubuntu 跨平台测试 + 两个 AOT smoke（`.github/workflows/`） | 时序敏感改动 Windows 本地跑不出来，以 CI 为准 |

### 1.2 架构地图（先懂分层，再审职责）

```text
宿主 App
└─ GeneralUpdateBootstrap (CRTP fluent 基类 AbstractBootstrap，12 个扩展点注册表)
   ├─ AppType 分发 → 角色策略：
   │   ├─ ClientStrategy  (1416 行, 客户端检查/下载/暂存/IPC/ready 通知)
   │   ├─ UpdateStrategy  (676 行, Upgrade 进程: 应用包/guardian 验证/回滚)
   │   └─ OssStrategy     (715 行, OSS 直连, 一个类内含 client+upgrade 双角色)
   │       └─ OsStrategyResolver → Windows/Linux/MacStrategy（薄层，模板方法 BuildPipeline）
   │             └─ PipelineBuilder 执行中间件管道 Hash → Compress → Patch
   ├─ 下载子系统: DownloadPlanBuilder(chain/full 决策) → DefaultDownloadOrchestrator
   │   ├─ IDownloadSource (Http/Oss/Push)  列资产
   │   ├─ IDownloadExecutor (Http/Oss)     单文件传输（共享 StreamDownloadAsync）
   │   └─ DefaultDownloadPipeline         名为管道，实际只有 SHA256 校验一步
   ├─ 更新日志(journal): DurableUpdateAttemptStore（二进制状态机, fence/claim/CAS, 崩溃恢复）
   ├─ 编排器: UpdateScheduler（启动恢复/轮询/安装决策/健康确认窗口）
   ├─ 报告: HttpUpdateReporter → OutboxUpdateReporter(文件 outbox) 或 OrderedUpdateReporter(SQLite outbox)
   ├─ 基础设施: HttpClientProvider(静态单例+SSL 策略+认证)、EventManager(静态单例事件总线)、GeneralTracer
   └─ Diagnostics(opt-in 诊断包) / Ipc(加密文件 IPC) / Security(签名验证、包密码 AES-GCM)
独立于策略层的差分引擎: DiffPipeline(Clean 生成补丁 / Dirty 应用补丁 + gubundle 打包解包)
底座: StorageManager(备份/恢复/目录比对/JSON/临时目录/清理, God class)
```

### 1.3 审核前准备（可复现环境）

```bash
# 与 CI 同配置构建
dotnet build ./src/GeneralUpdate.slnx -c Release

# 单元测试（CoreTest 目录结构与 src 一一对应，审核时先看有没有对应测试）
dotnet test tests/CoreTest/CoreTest.csproj -c Release --no-build

# 单独验证 netstandard2.0（多 TFM 最容易漏）
dotnet build src/GeneralUpdate.Core/GeneralUpdate.Core.csproj -f netstandard2.0

# 提交前格式（CONTRIBUTING.md 要求）
dotnet format
```

---

## 2. 审核流程

### 2.1 步骤

1. **定界**：`git diff --stat` 确定变更涉及的模块，对照 §1.2 地图判断动了哪一层。
2. **跑测试映射**：变更的每个源码目录在 `tests/CoreTest/` 下是否有对应测试目录？没有 → 本身就是一条审核意见。
3. **过领域红线**（§4，逐条硬查，约 10 分钟）。
4. **按维度过检查单**（§3）：改动密集的文件全查；纯搬运/重命名的文件只查红线与规范。
5. **查已知基线**（§5）：发现的问题若已在基线里 → 不作为新发现，但评估"是否恶化"（复制扩散、语义变化）；恶化才提。
6. **验证**（§6）：至少构建 + 对应单测本地过；跨平台/时序敏感的改动声明依赖 CI。
7. **产出记录**：按 §2.3 模板逐条输出。

### 2.2 严重级别定义

| 级别 | 定义 | 处置 |
|---|---|---|
| **P0** | 阻断合入：安全漏洞、数据丢失/误回滚路径、崩溃（AOT/netstandard2.0 编译失败、trim 失败） | 必须修复后重审 |
| **P1** | 必须修复：明确 bug、吞异常改变成功语义、并发/跨进程竞态、热路径 O(n²)、破坏原子写/状态机不变量 | 本次 PR 修 |
| **P2** | 应该修复：性能热点、重复代码新增副本、接口语义误导、职责越界 | 本次修或立刻开 issue 跟进 |
| **P3** | 建议：命名、注释漂移、风格不统一、魔法数字 | 可积累到专门的重构 PR |

### 2.3 审核记录模板

```markdown
### [P1] 简短标题
- 位置: 文件相对路径:行号（符号名）
- 维度: 代码设计 / 性能 / 编码规范 / 设计原则 / 设计模式 / 职责 / 红线
- 问题: 一句话说清"什么场景下会出什么错"
- 建议: 具体到怎么改（放哪个组件/用什么现成模式）
- 验证: 需要跑什么测试或 CI 才能证明改对了
```

---

## 3. 六维检查单

每条检查项都给出库内**正例**（新代码向它看齐）和**反例**（已知债务，新代码不得重蹈）。

### 3.1 代码设计

| # | 检查项 | 通过标准 | 库内证据 |
|---|---|---|---|
| D1 | 公共 API 面 | 新增 public 类型/成员必须必要；能用 `internal` 就不 public。record 构造参数 > 8 个要警惕 | 反例：`DownloadAsset` 26 参数构造、其中 6 个 `FallbackFull*` 是 plan 层概念挂在资产上（`Download/Models/DownloadAsset.cs:6-32`，由 `DownloadPlanBuilder.cs:250-258` 填充） |
| D2 | 失败语义显式化 | 失败/取消/异常三态必须可区分；**失败不得默认当成功** | 反例：`AllPackagesSucceeded ?? true` 兜底自定义策略（`ClientStrategy.cs:1413`、`UpdateStrategy.cs:170`）；hook 抛异常被 `SafeOnBeforeUpdateAsync` 解释为"用户取消"而非失败（`ClientStrategy.cs:1240-1251`） |
| D3 | 异常边界一致 | 一个子系统内统一选"异常穿透"或"结果化返回"，跨界转换要有注释说明 | 反例（存量已知）：executor 把异常包成失败 `DownloadResult`，orchestrator 再 re-throw 驱动重试（`DefaultDownloadOrchestrator.cs:262-271`） |
| D4 | 全局可变状态 | 禁止新增"可写静态属性/可 Reset 的静态单例"作为配置或状态载体；配置注入优先走 bootstrap 扩展点 | 反例：`StorageManager.BlackMatcher` 静态可写（`StorageManager.cs:78`）、`EventManager.Reset()` 整体替换监听者（`EventManager.cs:55-58`）、`HttpClientProvider.SetSslValidationPolicy`（`HttpClientProvider.cs:79-80`） |
| D5 | 持久化健壮性 | 任何新落盘数据必须：tmp 原子发布（`File.Replace`/`Move`）+ 校验和 + 格式版本号 + 读取端严格校验 + 崩溃后每一步可恢复 | 正例：`DurableUpdateAttemptStore`（原子写 `:745-804`、SHA-256 校验 `:640-649`、v1/v2/v3 版本化 `:16-18`、`.created` 哨兵防 ID 复用 `:61-62`）；反例：`PostInstallPathsManifest.ValidateRelativePath` 只查 `..` 和 `:`，与 Snapshot 清单的严格校验两套标准（`PostInstallPathsManifest.cs:124-130` vs `DurableUpdateSnapshotManifest.cs:322-350`） |
| D6 | 跨进程并发 | 状态转移必须 CAS + fence；文件锁禁用命名 Mutex（Unix 上是进程内的），用独占 `FileStream` + 超时 | 正例：`ClaimInstalling` Ready→Installing 独占认领（`DurableUpdateAttemptStore.cs:295-309`）、`MarkCommitted` 拒绝有活动恢复 claim 的提交（`:350-356`）、`.journal.lock` 实现（`:584-611`） |
| D7 | 弱类型边界 | 跨组件传数据的容器禁止"字符串键 + 类型不匹配静默返回 default" | 反例：`PipelineContext` ConcurrentDictionary<string, object?>，`Get<T>` 不匹配返回 default（`Pipeline/PipelineContext.cs:73, 94-101`）；新增键必须集中定义并强类型化 |
| D8 | 误导性 API | 成员"看起来有值实际恒空"、同名方法语义相反，都不允许新增 | 反例：`MultiDownloadStatisticsEventArgs.Remaining/Speed` 恒为占位值（`DownloadProgressReporter.cs:63-67`）；`HttpUpdateReporter.ReportAsync` 吞异常 vs `SendAsync` 抛异常，调用方须自行分辨（`IUpdateReporter.cs:200-227`） |
| D9 | 兼容包袱隔离 | legacy 双通道逻辑集中、标注废弃、不向新代码扩散 | 反例（存量）：`HttpAuthProviderFactory` enum + legacy 字符串双通道（`IHttpAuthProvider.cs:345-387`）；`ProcessContract` 与 `UpdateContext` 字段名刻意错位（`ProcessContract.cs:61-64`、`ConfigurationMapper.cs:191-193`） |

### 3.2 性能

| # | 检查项 | 通过标准 | 库内证据 |
|---|---|---|---|
| P1 | 热路径复杂度 | 下载循环、逐文件循环、目录枚举中的新逻辑必须是 O(n)（字典化）；出现嵌套全量扫描直接 P1 | 反例：`DirtyAsync` 每个 oldFile 对全部 patchFiles `Where().ToList()` → O(n×m)（`DiffPipeline.cs:418-421`）；`DefaultCleanMatcher.Match` 每文件 `FirstOrDefault` → O(n²)（`DefaultCleanMatcher.cs:48-50`） |
| P2 | 分配与缓冲 | 流复制缓冲 ≥ 64KB 或用 ArrayPool；hex 转换用 `Convert.ToHexString`；每 chunk 不得新分配缓冲 | 反例：8192 字节缓冲偏小（`HttpDownloadExecutor.cs:259`）；逐 byte StringBuilder 转 hex（`HashAlgorithmBase.cs:17-22`）；每文件 `new Sha256HashAlgorithm()`（`StorageManager.cs:816`） |
| P3 | 内存上限 | 新增"整体载入内存"的逻辑必须带大小阈值参数且默认收紧，超限降级 | 正例：BSDIFF 用 `MaxInputFileSize` 阈值兜底（`DiffPipeline.cs:944-959`）；诊断包 19MB 上提为常量（`DiagnosticBundleBuilder.cs:26-33`）；反例：诊断 zip 整体进内存（`DiagnosticUploader.cs:128`，量级可接受但要有意识） |
| P4 | 假异步与线程占用 | `Task.Run` 包装同步 IO 是库内可接受惯例，但每任务独占 watchdog 线程/轮询任务不允许；轮询等待用单 `Task.Delay` 循环 | 反例：每个并发下载一个 watchdog `Task.Run` 轮询（`HttpDownloadExecutor.cs:273-292`） |
| P5 | 忙等与超时 | 锁等待/进程等待的轮询必须有超时上限；间隔常量化 | 正例：`.journal.lock` 5 秒超时 + 10ms 轮询（`DurableUpdateAttemptStore.cs:594-611`）；反例：间隔是字面量未提常量 |
| P6 | HttpClient 纪律 | 一律 `HttpClientProvider.Shared`，**禁止 `new HttpClient`**（防 socket 耗尽）；5 分钟兜底超时保留 | 正例：全库无裸 new，静态单例 `disposeHandler:false`（`HttpClientProvider.cs:35-61`） |
| P7 | 重复 IO | 同一路径的元数据（大小/属性/reparse 校验）一次获取复用；禁止为算大小全量枚举磁盘 | 反例：`ToBackupInfos` 递归 `GetFiles(AllDirectories).Sum(Length)`（`StorageManager.cs:956`）；`Backup` createOnly 分支对同一路径 `EnsureNoReparsePoints*` 重复调用 6 次（`:549-574`） |
| P8 | LINQ 惰性求值 | 并发 fan-out 依赖 `Select(async ...)` 惰性启动时必须注释说明，防止后人加 `.ToList()` 提前物化破坏并发 | 正例：`plan.Assets.Select(async ...)` + 注释（`DefaultDownloadOrchestrator.cs:211`） |

### 3.3 编码规范

| # | 检查项 | 通过标准 | 库内证据 |
|---|---|---|---|
| C1 | 命名 | 常量 PascalCase；拼写正确；同类符号风格一致 | 反例：`Onlineflag`/`ReceiveMessageflag`（`UpgradeHubService.cs:18-19`）；`Patchs` 拼错（`AbstractStrategy.cs:52`）；`GetAllfiles` 私有小写与公有 `GetAllFiles` 并存（`StorageManager.cs:419`）；`_configinfo` vs `_configInfo`（`AbstractStrategy.cs:73` vs `ClientStrategy.cs:68`） |
| C2 | 异步规范 | 库代码 `ConfigureAwait(false)` 必须带（现状不一致，新代码必须带）；CancellationToken 贯穿全链（含 `Task.Delay`）；sync-over-async 仅限 `ProcessExit` 等无同步上下文场景且注释说明 | 正例：`HttpDownloadExecutor` token 全链贯穿（linked CTS `:129`、watchdog `:271`、延迟 `DefaultRetryPolicy.cs:104`）；`ClientStrategy.cs:1055` 的 `GetAwaiter().GetResult()` 是刻意 offload 有注释；全库无 `.Result`/`.Wait()` |
| C3 | 异常规范 | 禁止 `throw new Exception` 基类；catch 必须留痕（Warn/Error 带上下文）；空 catch 必须有注释；吞异常三要素：try 范围最小、留日志、不改变成功/失败语义 | 反例：`throw new Exception(...)`（`GeneralZipCompressionStrategy.cs:138,200`）；无日志空 catch（`DiffPipeline.cs:582`）；有据可查的吞异常正例：删除竞态吞 `FileNotFoundException`（`StorageManager.cs:363`） |
| C4 | 可空性 | 新代码注解完整；触碰旧文件时顺手修复所在类型的 CS8618，不要求全文件翻新 | 反例：`UpdateContext`/`UpdateConfiguration` 大量非空属性无初始化（`UpdateContext.cs:102,108,114,132`）；`ReadFileNode(string path, string rootPath = null)` 未标注（`StorageManager.cs:802`） |
| C5 | 常量化 | 魔法数字/字符串提命名常量或配置项 | 正例：`MaxHeadFailures=5`（`OrderedUpdateReporter.cs:30`）、`maxChainBeforeFallback=8`（`DownloadPlanBuilder.cs:123`）；反例：8192 缓冲、250ms 进度间隔、100ms 锁轮询、30s 轮询下限散落各处 |
| C6 | 注释漂移 | 改行为必须同步改 XML doc；长流程 remarks（编号步骤清单）在重构后必须重审 | 反例：注释声称 ProcessContract 走"命令行参数"，实际已是加密文件 IPC（`IStrategy.cs:75`、`ClientStrategy.cs:1080` vs `GeneralUpdateBootstrap.cs:466-472`）；注释声称 `HttpDownloadExecutor` 被 OssStrategy 直接使用，实际走 orchestrator（`HttpDownloadExecutor.cs:44-46`） |
| C7 | 风格统一 | 新代码 file-scoped namespace；不新增 `#region`；提交前 `dotnet format`；新增日志统一走 `GeneralTracer`（禁止自造前缀约定之外的输出通道） | 反例（存量）：block/file-scoped 混用（`IMiddleware.cs:3-5` vs `PipelineContext.cs:4`）；16 处 region；`[OssClient]` 自造前缀 |
| C8 | 多 TFM / AOT | netstandard2.0 编译单独验证；AOT/trim 警告不得新增；反射序列化禁止，新 DTO 必须挂 JsonContext 源生成 | 正例：netstandard2.0 无 `Path.GetRelativePath` 的 `#if` 分支（`DiffPipeline.cs:685-708`）；`UpgradeHubService` 向 TypeInfoResolverChain 插入源生成上下文（`UpgradeHubService.cs:37-40`） |
| C9 | 重试判定 | 禁止用异常**消息字符串**匹配判定可重试性（服务器消息本地化即失效） | 反例：`"timeout"/"connection"` 消息匹配（`DefaultRetryPolicy.cs:156-160`、`VersionService.cs:380-382`） |

### 3.4 设计原则

| # | 原则 | 审核问题 | 库内证据 |
|---|---|---|---|
| R1 | SRP | 这个类/方法能用一句话说清职责吗？数一下它干了几件事 | 反例：`StorageManager` 9 类职责（比对/JSON/临时目录/备份/删除/遍历/哈希/恢复/保留，`StorageManager.cs` 全文）；`ClientStrategy.ExecuteStandardWorkflowAsync` ~426 行 9 件事（`ClientStrategy.cs:432-857`）；`OssStrategy` 一个类内 role switch 切 client/upgrade 双角色（`OssStrategy.cs:163-169`） |
| R2 | OCP | 新格式/新来源/新平台接入时要改 switch 吗？扩展点应该走 bootstrap 注册表 | 正例：`AbstractBootstrap` 12 个扩展点（`AbstractBootstrap.cs:148-269`）；反例：bootstrap `LaunchAsync` 硬 new 三个策略（`GeneralUpdateBootstrap.cs:122-126`）、`CompressProvider` 15 分支全返回同一构造且**私有工厂无注入点**，注释却宣称可插拔（`CompressProvider.cs:40-58` vs `ICompressionStrategy.cs:10-33`） |
| R3 | DIP | 组件依赖通过构造注入还是从运行时容器"抠"？ | 反例：`PipelineBuilder` 只能无参构造中间件，`PatchMiddleware` 被迫从 context 抠 `DiffPipeline` 实例（`PatchMiddleware.cs:66-69`） |
| R4 | ISP / YAGNI | 接口按当前需求定，不为想象中的未来扩；名实必须相符 | 反例：`DefaultDownloadPipeline` 只有哈希一步、工厂只收 hash 一个参数，接口文档却宣称解压/解密管道（`IDownloadSource.cs:43-47`、`DefaultDownloadOrchestrator.cs:62`） |
| R5 | DRY | 同一逻辑出现第三处必须提取（rule of three）；提取时先统一两套实现的语义差异 | 反例：Safe 包装 ×3（`ClientStrategy.cs:1240-1403` / `UpdateStrategy.cs:592-646` / `OssStrategy.cs:629-710`）、`AcquireLockAsync` ×2（`PersistentUpdateReporter.cs:128-145` / `OrderedUpdateReporter.cs:230-247`）、重试分类 ×2（`DefaultRetryPolicy.IsRetryable` vs `VersionService.ShouldRetry`）、`TryDelete` ×3、`PathEquals` ×3、`Semver` 预发布比较 ×2（`Semver.cs:206-230` vs `:351-375`） |
| R6 | 最少惊讶 | API 行为与签名直觉一致；默认值安全（失败不能默认成功） | 同 D2/D8；反例：`_reportType` 用 int 1/2 不用枚举（`UpdateStrategy.cs:56`、`ClientStrategy.cs:86`） |
| R7 | 分层单向依赖 | 上层不得引用更上层的常量/成员；跨层交互走接口或回调 | 反例：Strategy 引用 `UpdateScheduler.LauncherExitWait`（`UpdateStrategy.cs:477`）；`UpdateScheduler` 深挖 ClientStrategy 4 个 internal 成员（`UpdateScheduler.cs:76,223` 等） |

### 3.5 设计模式

库内已确立的模式（**新代码必须沿用，不自创第四种写法**）：

| 模式 | 落点 | 审核要点 |
|---|---|---|
| CRTP fluent 基类 | `AbstractBootstrap<TBootstrap, TStrategy>`（`AbstractBootstrap.cs:33-35`） | 新扩展点走注册表三字典（`_extensions`/`_extensionFactories`/`_instances`），不加第四个字典 |
| 两层策略（角色 × OS） | 角色策略（Client/Update/Oss）编排流程；OS 策略（Windows/Linux/Mac）执行平台管道 | 平台差异只进 OS 策略子类；`OsStrategyResolver` 是唯一解析点（`OsStrategyResolver.cs:22-35`），别处不得 `IsOSPlatform` 分叉 |
| 模板方法 | `AbstractStrategy.BuildPipeline` 抽象，子类组装 Hash→Compress→Patch（`WindowsStrategy.cs:67-77`） | 新增安装阶段做中间件，不改模板骨架 |
| 中间件管道 | `IMiddleware.InvokeAsync(PipelineContext)` + `PipelineBuilder`（FIFO 执行、异常映射 FailureCategory） | 新中间件失败必须抛异常终止（接口约定 `IMiddleware.cs:37-54`）；依赖注入问题见 R3 |
| 装饰器链（报告 outbox） | Http → Outbox(文件) / Ordered(SQLite)，组装点 `GeneralUpdateBootstrap.cs:649-667` | 新报告能力做装饰器，不开旁路 reporter |
| CAS 状态机 | `DurableUpdateAttemptStore` 的 Phase + fence + claim | 新 Phase 必须回答三问：终态可达吗？崩溃后 `RecoverOnStartupAsync` 有分支吗？fence 校验加了吗？ |
| 简单工厂 | `OsStrategyResolver`、`CompressProvider`、`HttpAuthProviderFactory` | 教训：工厂必须留注入点，否则是空壳策略（见 R2） |

另注意两个**名不副实**的存量命名（审核新代码时避免跟风）：`PipelineBuilder.Build()` 实际是执行管道（`PipelineBuilder.cs:117`）；`DiffPipeline` 名为管道实为差分引擎；`DefaultDownloadPipeline` 仅一步。新类型命名与行为必须一致。

### 3.6 职责

职责归属速查（改错位置 = 职责越界，直接 P2）：

| 改什么 | 应该在哪 | 不应该在哪 |
|---|---|---|
| chain/full 包选择、版本过滤排序 | `DownloadPlanBuilder`（`DownloadPlanBuilder.cs:119-271`） | 不应泄漏进 executor/strategy；plan 层概念（`FallbackFull*`）不进 asset 模型 |
| 并发编排、重试、完整性验证 | `DefaultDownloadOrchestrator` | 审核关注点：orchestrator 已混入路径安全校验（`:229-242`）、签名验证（`:290-291`）、损坏清理、旧事件桥接——新增横切能力优先做独立组件/policy，不往 orchestrator 堆 |
| 传输细节（Range/续传/watchdog） | `HttpDownloadExecutor`（共享 `StreamDownloadAsync` 供 Oss 复用） | source 不做传输；executor 不做重试决策（重试在 policy/编排层） |
| 崩溃恢复、安装认领、健康窗口 | `StartupHealth/DurableUpdateAttemptStore` + `UpdateScheduler.RecoverOnStartupAsync` | 业务策略只调 CAS 方法，不解析 journal 文件格式 |
| 平台差异（启动 App、权限、管道组装） | `Windows/Linux/MacStrategy` | 角色策略不得 `IsOSPlatform` 分叉 |
| 备份/恢复/目录操作 | `StorageManager`（存量 God class，新方法不要再加进来） | 新文件操作优先新组件（如 `UpdateStateDirectory` 的先例） |
| 诊断收集与上传 | `Diagnostics/*` | 收集失败永不影响更新主流程（`DiagnosticUploader.cs:88-99` 是硬约束） |
| 行为开关、时间间隔、并发数等**功能性参数** | `SetOption(Option.X, value)`，新参数在 `Option` 静态注册表登记 `Option<T>` 属性（`Configuration/Option.cs:115-145`），读端 `GetOption` 未设置时回退默认值（`AbstractBootstrap.cs:69,92`） | **SetOption 仅承载功能性标量参数**（是否开启、时间间隔、重试次数、并发度等，参考现有 17 个 Option 的形态）；组件替换/扩展点注册不得走 Option，必须用各自的 fluent 方法（`Strategy<T>()`/`Hooks<T>()`/`DownloadSource<T>()`/`UpdateReporter`/`DownloadPolicy` 等）；组件实例、回调、复杂对象一律不进 Option |

---

## 4. 领域红线（任何改动必查，违反 = P0/P1）

自动更新器的特殊性：跑在用户机器上、跨进程、崩溃后要能自愈。以下条目逐条硬查：

1. **路径安全三道防线不得绕过**：`DownloadPathSafety` 清洗服务器下发的文件名（`DownloadPathSafety.cs:20-34`）→ orchestrator 写盘前校验（`DefaultDownloadOrchestrator.cs:229-242`）→ 快照/manifest 层路径规范化 + reparse point 校验（`DurableUpdateSnapshotManifest.cs:330-350,139-157`）。新增任何"服务器/远端给的路径直接落盘"的代码 = P0。
2. **原子写模式不得降级**：落盘一律 tmp + `File.Replace`/`Move`（+ 必要时 `.created` 哨兵防复用），直接写目标路径 = P1。
3. **journal 状态机不变量**：状态转移必须持锁 CAS + fence 校验；`MarkCommitted` 必须拒绝有活动恢复 claim 的尝试；新增 Phase 必须在 `UpdateScheduler.RecoverOnStartupAsync`（`UpdateScheduler.cs:146-212`）补恢复分支，否则崩溃后卡死。
4. **回滚顺序**：回滚必须先停掉不健康的新版本进程，再 `ClaimRecovery` 抢 fence，再 `SnapshotRestorer.RestoreExact`，再 `MarkRolledBack` + 清理（`UpdateStrategy.cs:380-450` 是基准顺序）。
5. **吞异常不得改变成功语义**：hook/报告/诊断的"safe 包装"只允许吞异常**继续流程**，不允许把异常翻译成"取消"或"成功"（`SafeOnBeforeUpdateAsync` 把 hook 异常当用户取消是历史教训）。判断升级成功不能只看"没抛异常"，要看关键动作（如 `OnAfterUpdateAsync`）是否执行过。
6. **IPC 加密只是混淆**：`IpcEncryption` 硬编码 key/IV（`Environments.cs:16-20`），任何注释/文档/新代码不得宣称它是保密边界；真正的隔离靠短生命周期 + 进程边界。
7. **进程链清理竞态**：按名字扫描进程链（启动器/主程序/Upgrade）时，必须**先扫启动器再扫主程序**，且一次空扫描不可信（Linux 上 `GetProcessesByName` 遍历 /proc 有窗口期）。
8. **三兼容**：netstandard2.0 编译过、AOT smoke 过、trim 警告不新增。三者任何一个破 = P0。
9. **诊断隐私红线**：机器名不上报、trace 中 URL 查询串（签名 token）脱敏为 `?REDACTED`、上传 opt-in、失败不影响主流程（`DiagnosticBundleBuilder.cs:22-23,213-227`）。改 Diagnostics 必须逐条复核。
10. **下载来源信任边界**：宿主负责限制可信下载地址；新增自动跟随重定向、向请求注入凭据的逻辑时，必须确认不会把认证头/租户头泄露到不可信 URL。

---

## 5. 已知问题基线（存量债务地图）

审核时**不要**把以下问题当新发现重复报告；要评估的是"本次变更是否让它们恶化"（新增副本、扩大影响面、语义变化）。基线自身也随重构更新，修掉一项就删一行。

| 文件/区域 | 已知问题 | 级别 | 处理策略 |
|---|---|---|---|
| `ClientStrategy.cs` | God class 1416 行；`ExecuteStandardWorkflowAsync` ~426 行 | P2 | 专项重构，不阻塞日常 PR |
| `AbstractStrategy.ExecuteAsync` | ~225 行版本循环，chain→full 双层 try/catch 嵌套深（`:158-382`） | P2 | 同上 |
| `OssStrategy.cs` | 双角色合一（role switch） | P2 | 拆 ExecuteClient/ExecuteUpgrade 两个类 |
| `StorageManager.cs` | God class 9 类职责；静态类混实例状态（`_fileCount`/`ComparisonResult`，注释自认非并发安全 `:34-36`）；两个同名 `CopyDirectory` 语义不同 | P2 | 拆 BackupService / DirectoryComparer / JsonFile / TempDirectoryCleaner |
| 旧 FileTree 比对 | BST 按插入序 Id 配对，枚举序不同即错配（`DiffPipeline.cs:815-817` 注释自证）；`DefaultCleanMatcher` O(n²) | P1（有正确性风险） | 迁移到 FileTreeCore 方案后删除旧路径 |
| Safe 包装 ×3 复制 | hook 异常被当"取消"、只记 `ex.Message` 丢栈 | P1 | 提取统一的 hook 调度器，区分取消/失败 |
| Reporting 三层并行 | Persistent(文件) 与 Ordered(SQLite) 两套 outbox 并存，文件锁代码逐行重复 | P2 | 收敛为一套 outbox |
| 重试分类双份 | `DefaultRetryPolicy.IsRetryable` vs `VersionService.ShouldRetry`（含消息字符串匹配） | P2 | 合并为一处 |
| `CompressProvider` | 空壳策略：15 分支同一构造、私有工厂无注入点 | P3 | 开放工厂或删掉接口注释里的插拔承诺 |
| `PipelineContext` | 字符串键弱类型容器 | P3 | 集中键定义 + 强类型访问器 |
| `Environments.cs:16-20` | IPC 硬编码 key/IV（自认 not crypto-grade） | 接受 | 维持"仅混淆"定位，见红线 6 |
| `UpgradeHubService.StartAsync` | 首连失败直接抛、60s 后放弃重连无框架级重启；`AddListenerReceive/Online` 无 `_disposed` 守卫而 Reconnected/Closed 有（`:44-60`） | P2 | 行为统一 + 交给宿主 Closed 回调的约定写进 XML doc |
| `GeneralTracer` 三份拷贝 | Core/Drivelution/Extension 各一份 | P3 | 收敛为共享包 |
| `EventManager` | 并发 `AddListener` 的 `Delegate.Combine` 非原子可能丢订阅（`:75-77`）；派发同步执行且吞 handler 异常 | P2 | 改锁/CAS；文档写明同步派发语义 |
| `UpdateContext` | ~30 属性共享可变配置袋，各层读写 | P2 | 长期拆分；短期不再加字段 |
| `HttpDownloadExecutor.cs:259` | 8KB 缓冲偏小、无 ArrayPool | P3 | 性能专项 |
| `HashAlgorithmBase` | 逐 byte StringBuilder 转 hex | P3 | 换 `Convert.ToHexString` |

---

## 6. 验证手段

| 改动类型 | 本地必跑 | 依赖 CI |
|---|---|---|
| 任何 C# 改动 | `dotnet build ./src/GeneralUpdate.slnx -c Release` + 对应 CoreTest 子目录 | Windows/Ubuntu 双平台测试 |
| 触碰 Configuration/Download/Strategy | 上者 + `dotnet test tests/CoreTest/CoreTest.csproj -c Release --no-build` | 同上 |
| 触碰 DiffPipeline/Differential | + `dotnet test tests/DifferentialTest -c Release --no-build` | 同上 |
| 触碰 JSON 序列化/反射相关 | + `-f netstandard2.0` 单独构建 + AOT smoke 本地复现 | `push-aot.yml`、`startup-health-aot.yml` |
| 触碰 journal/恢复/guardian（时序敏感） | 本地只验证正常路径 | **以 Ubuntu CI 为准**；偶发失败用 re-run 复核，别急改代码 |
| 触碰 IPC/双进程协作 | 本地跑 `tests/ClientTest` + `tests/UpgradeTest` 双进程场景 | `report-integration-regression.yml` |
| 纯重构 | 构建 + 全量 CoreTest，产物零行为变化（trace 输出顺序允许差异） | 双平台 |

CI 里的排除项（`ci.yml` 中 Windows filter 排除的 5 个测试）是已知不稳定测试，本地复现失败先对照排除清单，再判断是不是自己引入的。

---

## 附：一分钟速查（贴在 PR 模板里）

- [ ] 红线 §4 逐条过了吗？（路径安全 / 原子写 / journal 不变量 / 回滚顺序 / 吞异常语义 / 三兼容 / 诊断隐私）
- [ ] 每个 src 目录改动都有对应 CoreTest 吗？
- [ ] 新 public API 能 internal 吗？DTO 挂 JsonContext 了吗？
- [ ] 失败会默认当成功吗？hook 异常会被翻译成"取消"吗？
- [ ] 新增静态可写状态 / `new HttpClient` / `throw new Exception` / 消息字符串匹配重试 / 空 catch 无日志了吗？
- [ ] 复制的逻辑是第三处了吗？已知基线（§5）恶化了吗？
- [ ] ConfigureAwait(false)、CancellationToken、常量化、注释与行为一致了吗？
