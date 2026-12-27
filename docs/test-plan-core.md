# GeneralUpdate.Core 全功能测试方案

> 状态：执行中（2026-12-27 制定；批次 0–3 已落地）。

## 执行进度

| 批次 | 状态 | 产出 |
|---|---|---|
| 0 基础设施 | ✅ 完成 | LocalHttpServer、InstallTree/ArchiveBuilder/UpdaterDeployment、probe `client-launch` 角色与 `GU_PROBE_ROLE`/`GU_APP_ROLE` 机制、本文档 |
| 1 P0 假实现+零覆盖 | ✅ 完成 | 7 个测试文件约 95 用例（VersionServiceHttp/TransientError/Transfer/SafeHook/Discoverer/PathSafety/UpdateReady）；VersionServiceRetryTests 改为直测真实实现 |
| 2 P0 策略执行流 | ✅ 完成 | AbstractStrategyExecution（版本循环/chain→full 回退/逐版本回滚）、ClientStrategyScenarios（四场景/空计划/失败版本标记）、OssConfiguration 序列化 |
| 3 E2E 自动化 | ✅ 完成 | ClientLifecycleE2ETests 6 场景（完整链路/InstallNow/退出即装/自检失败回滚/同版本空转/超时回滚），41s 全绿，进 CI 无需外部服务 |
| 4 上报/诊断/序列化 | ✅ 核心完成 | JsonContext 冒烟 8/8（AOT 面）、HashMiddleware 边界（无 Hash 跳过/文件缺失）；Outbox 并发沿用既有 E2E 覆盖 |
| 5 平台与健壮性 | ✅ 核心完成 | CoreNet48SmokeTest（netstandard2.0/net48 API 面 4/4）、flaky 5 项处置（3 幽灵删除 + 2 恢复） |
| 6 CI 与覆盖率 | ✅ 完成 | 覆盖率分步收集 + 基线 58.2%/46.0% + flaky 过滤器清理 |

**E2E 过程中发现并修复的 3 个产品缺陷**（均以失败测试驱动定位）：

1. `DurableUpdateAttemptStore.PathsEqual` / `DurableUpdateSnapshotManifest.PathEquals`：`Path.GetFullPath` 不剥尾分隔符，BaseDirectory 风格路径（`C:pp\`）与记录值（`C:pp`）比较不等 → 无契约升级器的快照绑定校验被拒（"bound to another attempt"）。修复：比较前统一 `TrimEnd(分隔符)`。
2. `GeneralUpdateBootstrap.ApplyRuntimeOptions`：`StartupHealthTimeout` 被无条件覆盖为 Option 默认值，IPC 契约携带的 `StartupHealthTimeoutSeconds` 永远失效。修复：仅在 `<= 0` 时才应用 Option（契约值优先）。
3. `UpdateStrategy.RollBackAsync`：guardian 超时回滚使用执行前的旧 record（`PostInstallPathsHash` 未写入），`RemoveIntroducedFiles` 直接返回 → 新版本引入的文件（如 added.txt）回滚后残留。修复：回滚前从 journal 刷新 record。

**已知限制（记录，不阻塞）**：升级器与主程序同目录部署时，回滚恢复会撞升级器自身的运行时文件锁（真实产品需类似 7-Zip 的"自复制到临时目录再执行"策略）；post-install 清单会把 updater 子目录的部署文件记为"新版本引入"（删除尝试被锁仅 Warn）。本文档是 Core 库测试体系的单一事实来源：功能全景×覆盖矩阵、分层策略、缺口映射与各批次用例清单。每批次落地后回填状态。

## 1. 目标与范围

- **范围**：`src/GeneralUpdate.Core`（约 296 个源文件中 Core 占比最大的模块）。Differential / Drivelution / Extension 各有独立测试项目（DifferentialTest 244 用例、DrivelutionTest ~322、ExtensionTest ~394），不在本方案内。
- **目标**：
  1. 消除"假实现测试"——现有 `VersionServiceRetryTests` 手工镜像重试逻辑，改真实现不会失败；
  2. 补齐 16 个零覆盖模块与 9 个结构性弱覆盖（§3）；
  3. Client 角色全流程 E2E 自动化进 CI（现状只有依赖外部服务器的手动工具）；
  4. 建立覆盖率基线，量化"覆盖所有功能"。

## 2. 现状盘点（2026-12-27）

- CoreTest：约 1050 个 `[Fact]/[Theory]`（1201/1201 执行通过），目录镜像 src 命名空间，xunit + Moq + 临时目录真实 IO，`InternalsVisibleTo CoreTest`。
- E2E 资产：`tests/StartupHealthProbe`（多角色子进程探针）、`tests/CoreTest/StartupHealth/DurableUpdateAttemptStoreTests.cs`（真 HTTP + 真子进程的自动化 E2E 先例）、`tests/ClientTest`/`UpgradeTest`（手动，依赖外部 GeneralSpacestation 服务器）、AotSmoke/PushAotSmoke（AOT 冒烟）。
- CI：ci.yml（win+ubuntu 矩阵，Windows 排除 5 个 known-flaky）、startup-health-aot.yml、push-aot.yml、report-integration-regression.yml。无覆盖率收集。

## 3. 缺口清单（探索结论，批次映射见 §5）

### 3.1 零覆盖模块（全仓库测试 0 引用）

| 模块 | 路径（`src/GeneralUpdate.Core/` 下） | 批次 |
|---|---|---|
| SafeHook | `Strategy/SafeHook.cs` | 1 |
| AppMetadataDiscoverer | `Configuration/AppMetadataDiscoverer.cs` | 1 |
| DownloadPathSafety | `Download/DownloadPathSafety.cs` | 1 |
| TransientError（真实实现） | `Utilities/TransientError.cs` | 1 |
| UpdateReady 事件路径（InstallNow 决策） | `Event/UpdateReadyEventArgs.cs` + `Strategy/ClientStrategy.cs` `RaiseReadyAsync` | 1 / 3 |
| DiagnosticCapture | `Diagnostics/DiagnosticCapture.cs` | 4 |
| EventLogCollector（Windows） | `Diagnostics/EventLogCollector.cs` | 4 |
| DiffProgressReporter | `Pipeline/DiffProgressReporter.cs` | 4 |
| FileCleanup | `FileSystem/FileCleanup.cs` | 4 |
| WindowsOutputDebugListener | `Tracer/WindowsOutputDebugListener.cs` | 5 |
| HashAlgorithmBase | `HashAlgorithms/HashAlgorithmBase.cs` | 4 |
| ICancellableWorkflow | `Strategy/ICancellableWorkflow.cs` | 5 |
| OssConfiguration + JsonContext | `Configuration/OssConfiguration.cs` | 2 |
| VersionIdentity | `Configuration/VersionIdentity.cs` | 4 |
| HubConfig | `Configuration/HubConfig.cs` | 5 |
| DiffProgress (Core) | `Models/DiffProgress.cs` | 4 |

### 3.2 结构性弱覆盖

| # | 缺口 | 说明 | 批次 |
|---|---|---|---|
| 1 | `Network/VersionService.cs` | 重试逻辑在测试里是手工镜像（`VersionServiceRetryTests.cs`），改真实现测试不失败 | 1 |
| 2 | `HttpDownloadExecutor` 成功传输路径 | Range/206/416/断点续传/超时无本地 HTTP 验证 | 1 |
| 3 | OS 策略执行流 | `AbstractStrategy` 版本循环、chain→full 执行期回退、备份/回滚序列无直接流程测试 | 2 |
| 4 | Client 角色全流程 | 只有手动 E2E（需外部服务器），CI 只覆盖 Upgrade 角色 | 3 |
| 5 | 四场景决策（None/UpgradeOnly/MainOnly/Both） | 组件级流程未测 | 2 |
| 6 | JsonContext×11 | AOT/trim 序列化盲区 | 4 |
| 7 | Outbox/ReportQueueLock 并发写 | 多进程写队列未测 | 4 |
| 8 | CI 永久排除的 5 个 flaky 用例 | 含 `DefaultRetryPolicy_ExponentialBackoff`（重试退避本身无 CI 覆盖） | 5 |
| 9 | netstandard2.0 目标 | 无针对该 TFM 的测试工程 | 5 |

## 4. 分层策略

| 层 | 手法 | 适用 | 隔离约定 |
|---|---|---|---|
| L1 纯单元 | 无 IO、InlineData 参数矩阵 | 决策逻辑、DTO、Semver、PlanBuilder、SafeHook、PathSafety | 静态全局敏感用例进 `NonParallel_*` Collection |
| L2 组件测试 | 临时目录真实 IO + 注入 fake（`IDownloadSource`/`IUpdateReporter`/`IProcessContractProvider`） | 策略执行流、快照恢复、outbox、中间件 | 每用例独立 InstallPath（IPC scope/状态目录按 InstallPath 派生） |
| L3 本地 HTTP | `tests/CoreTest/TestServers/LocalHttpServer.cs`（HttpListener，脚本化响应 + 请求录制 + 延迟/断连注入） | VersionService、下载执行器、上报协议、诊断 multipart 上传 | 随机端口；请求计数断言 |
| L4 子进程 E2E | StartupHealthProbe 多角色探针 + 加密 IPC + journal + `LocalHttpServer` | Client 全链路、升级器、回滚、单飞、退出即装 | TEMP 环境变量隔离 IPC；GU_PROBE_ROLE 环境变量驱动 apphost 无参角色 |
| L5 平台/AOT | CI 矩阵（win+ubuntu）、AotSmoke、netstandard2.0 冒烟、验收脚本 | 平台分支、AOT/trim、权限场景 | OS 门控（运行时探测，不用硬编码 Skip） |

### 4.1 测试基础设施（批次 0 已落地）

- `tests/CoreTest/TestServers/LocalHttpServer.cs`：脚本队列 / `Responder` 回调（Range 切片、416、multipart）、请求录制、`NextRequestAsync`/`WaitForRequestCountAsync` 同步原语、断连/延迟注入。
- `tests/CoreTest/Shared/InstallTreeFixture.cs`：`InstallTree`（安装树 + IPC 根 + manifest 写入）、`TempDirectory`。
- `tests/CoreTest/Shared/ArchiveBuilder.cs`：运行时 zip 构建、SHA-256、安装树种子。
- `tests/StartupHealthProbe/Program.cs`：`client-launch <updateUrl> <installPath> <signalPath> [mode]`（mode：`ready`/`installnow`/`confirm`/`selfcheck-fail`/`poll:<秒>`）+ `GU_PROBE_ROLE` 环境变量角色（apphost 无参启动时驱动 Upgrade 流程）。

## 5. 批次计划

### 批次 0：基础设施 + 方案文档（已完成）
§4.1 全部条目 + 本文档。

### 批次 1：P0——消除假实现 + 零覆盖核心逻辑
| 测试文件 | 覆盖点 |
|---|---|
| `tests/CoreTest/Network/VersionServiceHttpTests.cs` | 真实 `Validate`：重试分类（408/429/5xx 重试、400 不重试）、次数上限、超时、DTO 解析、Auth 注入；改写 `VersionServiceRetryTests` 指向真实实现 |
| `tests/CoreTest/Utilities/TransientErrorTests.cs` | 异常类型 × 状态码分类矩阵（TaskCanceled/Timeout/IOException/InvalidData/HttpRequestException 有无状态码/netstandard 关键字回退） |
| `tests/CoreTest/Download/HttpDownloadExecutorTransferTests.cs` | 全量下载字节一致、Range 续传（断连后续传断言 Range 头）、416+长度匹配判完整、416 长度不匹配删前缀、校验失败路径、超时→TimeoutException 分类、取消传播、进度事件 |
| `tests/CoreTest/Strategy/SafeHookTests.cs` | RunBoolAsync 抛异常→false+异常事件；RunAsync 抛异常→继续+异常事件；正常透传 |
| `tests/CoreTest/Configuration/AppMetadataDiscovererTests.cs` | manifest 回填优先级（版本/MainAppName 覆盖默认值）、仅填空语义、损坏 JSON、文件缺失、InstallPath 空回退 BaseDirectory |
| `tests/CoreTest/Download/DownloadPathSafetyTests.cs` | 反斜杠全平台拒绝、`..` 穿越、分隔符、非法字符、合法名、ToSafeFileName 降级 |
| `tests/CoreTest/Strategy/UpdateReadyDecisionTests.cs` | RaiseReady 事件 InstallNow=true/false → 立即装/退出装决策、ClaimInstalling CAS 失败回退退出装、ArmExitFallback 注册时序（fallback 先于事件派发） |

### 批次 2：P0——OS 策略执行流
| 测试文件 | 覆盖点 |
|---|---|
| `tests/CoreTest/Strategy/AbstractStrategyExecutionTests.cs` | 真实 zip 逐版本应用、每版本失败 TryRollback 继续下一版本、chain 失败自动落 full 回退包、fallback 后跳过被覆盖 chain 并记 Success、结束后逐 RecordId 上报 + 删 zip + 清 patchRoot |
| `tests/CoreTest/Strategy/OsStrategyInstallTests.cs` | BuildPipeline 组成（Hash→Compress→Patch 条件注册）、备份→解压→清理序列、StartAppAsync 平台差异（Windows 无预检/Mac File.Exists）、解析失败路径 |
| `tests/CoreTest/Strategy/ClientStrategyScenariosTests.cs` | 四场景（None/UpgradeOnly/MainOnly/Both）、空计划中止（404 事件）、IPC 先于 MarkReady、SuppressPackageSuccessReports、CheckFail 消费 UpgradeFail 标记、journal 禁用回退立即装 |
| `tests/CoreTest/Strategy/OssStrategyTests.cs`（扩展） | versions.json 解析（OssConfiguration）、版本比较、下载部署序列 |

### 批次 3：P1——全自动本地 HTTP E2E（`tests/CoreTest/Integration/ClientLifecycleE2ETests.cs`）
1. 完整成功链路：本地服务器三端点（Validate/下载/上报）→ probe `client-launch` → IPC 契约 → 升级器（apphost + `GU_PROBE_ROLE=attempt-apply`）应用 → 新版本 `client-launch confirm` → Committed、版本写回、产物清理、成功上报。
2. InstallNow 即装：`installnow` 模式 → 同进程拉升级器。
3. 退出即装：默认 ready 模式 → probe 退出 → ProcessExit 钩子启动升级器。
4. 自检失败回滚：`selfcheck-fail` → 回滚移交更新器 → 快照恢复 + UpgradeFail 标记 + 失败上报。
5. Verifying 超时回滚移交：短 deadline 预置 → 重启 client-launch → RollBackViaUpdaterAsync。
6. 空更新中止：同版本 → 不发射 IPC、无 journal 记录。
7. 静默轮询：`poll:` 模式 → 服务器收到多轮 Validate（30s 下限，CI 计入耗时预算）。

### 批次 4：P1——上报/诊断/序列化
- Outbox/ReportQueueLock 多进程并发写、重放 at-least-once、OrderedUpdateReporter SQLite 单终态、Conflict 幂等。
- JsonContext×11 序列化冒烟（含 reflection disabled 断言）。
- Diagnostics：DiagnosticCapture 触发点、BundleBuilder 内容与脱敏、ArtifactUploadClient multipart（LocalHttpServer 接收）、EventLogCollector（Windows 门控）。
- 中间件边界：HashMiddleware 无期望 Hash 跳过校验（吞行为断言）、CompressMiddleware 密码错误、PatchMiddleware 元数据缺失 fail-loudly。
- 补零覆盖：DiffProgressReporter、FileCleanup、HashAlgorithmBase、VersionIdentity。

### 批次 5：P2——平台与健壮性
- `tests/CoreNet48SmokeTest/`（netstandard2.0 兼容冒烟，仿 ExtensionNet48SmokeTest）。
- flaky 5 项根因修复并从 ci.yml 过滤器移除（修测试不修产品；无法稳定的进 NonParallel Collection 并注明）。
- CompressProvider 格式矩阵（15 格式、zip/7z 加密、只读格式、防穿越）。
- UpdateScheduler 恢复扩展：Downloading 遗留清理、损坏 journal 跳过、恢复周期补报。
- EventManager 并发、GracefulExit、WindowsOutputDebugListener、HubConfig、ICancellableWorkflow。

### 批次 6：CI 与覆盖率（已完成）
- ci.yml Windows job：功能测试（完整）与覆盖率收集（`--collect:"XPlat Code Coverage"` + ReportGenerator HTML/TextSummary 工件上传，保留 14 天）分步执行——覆盖率插桩会拖慢方法调用，时序敏感的跨进程 E2E 与单飞测试只在功能步骤运行、在覆盖率步骤排除。
- Linux job 全量跑 CoreTest（含 E2E）+ DifferentialTest + DrivelutionTest。
- flaky 5 项处理：3 个过滤器（ConfiginfoBuilderTests、SharedMemoryProvider_RoundTrip、AutoProvider_ThrowsWhenAllFail）匹配的测试已不存在（幽灵过滤器），已删除；2 个真实项（CleanBackup_KeepsOnlyRecentVersions、DefaultRetryPolicy_ExponentialBackoff）本地 3 轮全绿，已从过滤器恢复，注释注明"若 CI 再 flake 恢复过滤"。

**覆盖率基线（2026-12-27，全解决方案，CoreTest 1313+ 用例）**：
- 行覆盖：58.2%（11050 / 18983）
- 分支覆盖：46.0%（3227 / 7014）

建议后续门禁：行覆盖不低于基线 −2pt（56%），由维护者评审后启用。

## 6. 已知风险与约定

- **静态全局状态**：`HttpClientProvider.Shared/ExtraHeaders/DefaultAuthProvider`、`EventManager` 单例（用完 `Clear()`）、`GeneralTracer`（写 BaseDirectory/Logs）、`StorageManager.BlackMatcher`——相关用例进 NonParallel Collection 并在 finally 清理。
- **升级器进程的 IPC 路径**：发送方 `CreateForInstall(installPath)` 与接收方 `GetDefaultFilePath()`（BaseDirectory 向上找 manifest → scoped 命中）在 E2E 安装树布局（updater/ 子目录 + 顶层 manifest）下自然对齐。
- **吞异常位置清单**（断言时注意事件缺失 vs trace 日志）：所有 `SafeReport*Async`、清理类操作、`HashMiddleware` 无 Hash 跳过、MacStrategy 缺 app 静默。
- **重试退避测试耗时**：指数退避 1s/2s 为真实时间——CI 用例预算内可接受，避免 mock 时钟引入脆弱性。
