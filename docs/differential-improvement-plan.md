# GeneralUpdate.Differential 优化与功能扩展方案

> 状态：已实施（10.6.0，M1–M4 全部 + M5 部分；见文末 §9 实施状态）
> 适用版本：GeneralUpdate.Differential 10.5.0
> 关联组件：GeneralUpdate.Core（DiffPipeline / DiffPipelineBuilder / Strategy）
> 硬性约束：**运行时零第三方依赖**（不引用任何第三方 DLL / NuGet 包），代码遵循本方案 §3 设计规范。

## 1. 背景与现状

| 现状 | 说明 |
| --- | --- |
| 差分算法 | `BsdiffDiffer`（BSDIFF40 + 后缀排序）与 `StreamingHdiffDiffer`（64KB 块 FNV-1a 哈希索引，输出仍为 BSDIFF40 兼容格式） |
| 压缩提供者 | `ICompressionProvider`：BZip2(0x00)、Deflate(0x01)、Brotli(0x02) |
| 目标框架 | 仅 `netstandard2.0` |
| 应用方式 | Core 的 `DiffPipeline` 文件级并发调度：Clean 生成 `.patch`，Dirty 用临时文件 + `File.Replace` 原子替换 |
| 校验现状 | Clean 侧校验基线哈希；**Dirty 侧（客户端）应用前后均无哈希校验** |
| 取消现状 | `CancellationToken` 仅在入口检查一次，长任务无法取消 |
| 既有先例 | `Binary/` 目录已内置（vendor）BZip2 纯托管实现——**内置源码是本项目既有架构模式**，是零依赖约束下扩展算法的既定路径 |

## 2. 目标与范围

- **R1 正确性**：修复 Brotli 死代码；补丁具备完整性校验与基线校验，校验失败可回退全量更新
- **R2 压缩生态**：新增 LZMA 提供者（0x03，内置源码）；Brotli 承担"快解压"定位
- **R3 可用性**：取消令牌贯穿 + 真异步 IO；`StreamingHdiffDiffer` 真流式化
- **R4 容器**：多文件 patch bundle 容器格式（GUBUNDLE1）
- **R5 算法质量**：字面量合并、小文件相似度差分、后缀排序加固
- **R6 API**：Stream 重载、单文件进度、性价比阈值

原暂缓清单四项（bundle 容器、字典模式、真异步 IO、LZMA）全部纳入本期范围，见对应 Phase。

## 3. 设计规范（硬性要求）

### 3.1 依赖红线

- **运行时零第三方**：不新增任何 NuGet 包 / DLL 引用，包括原生库。
- **源码内置（vendor）是唯一扩展途径**，且必须同时满足：
  1. 许可证为 Public Domain / MIT / Apache-2.0（在源码文件头保留归属声明与许可文本）；
  2. 集中放在单一目录（如 `Compression/Lzma/`），与本库 `Binary/`（BZip2）模式一致；
  3. 裁剪到最小可用面（只保留编/解码所需类型），不携带示例与工具类。
- 测试工程（`tests/`）不受此约束（现有 xUnit 已是外部包）。

### 3.2 依赖约束下的算法选型结论

| 原计划 | 结论 | 理由 |
| --- | --- | --- |
| Zstandard 提供者 | **移除** | BCL 无 zstd；纯托管 zstd 移植（ZstdSharp 类源码）体量约数万行 unsafe 代码，vendor 维护成本与审计负担不成比例 |
| zstd 字典模式 | **重构**为「小文件相似度差分」（§Phase 5） | BCL 的 Deflate/Brotli 均不暴露自定义字典 API；用同发布内相似文件做差分基线达到同等效果，且完全复用现有差分机制 |
| LZMA 提供者 | **采纳**（0x03） | LZMA SDK 为公有领域协议，纯托管 C# 版可裁剪到约 15 个文件，是零依赖约束下"极致压缩比"的唯一合规选项 |
| 快解压+高压缩比定位 | **由 Brotli 承担** | 0.1 修复后 Brotli 即 BCL 内置的 zstd 替代：解压速度约为 Deflate 4–8 倍、压缩比优于 BZip2 |

最终格式字节分配：`0x00` BZip2（legacy 默认）、`0x01` Deflate、`0x02` Brotli、`0x03` LZMA、`0x04+` 预留（含未来若 vendor zstd）。

**目标框架矩阵**（与 Core 完全对齐：`netstandard2.0;net8.0;net9.0;net10.0;net11.0`）：

| 提供者 | ns2.0 | net8.0 / 9.0 / 10.0 / 11.0 | 依据 |
| --- | --- | --- | --- |
| BZip2 (0x00) | ✅ | ✅ | vendor 源码，无 BCL 依赖 |
| Deflate (0x01) | ✅ | ✅ | BCL `DeflateStream` 全 TFM 可用 |
| Brotli (0x02) | ❌（应用 0x02 补丁抛 `PatchFormatException`，报错注明需 net8+ 客户端） | ✅ | BCL `BrotliStream`，`#if NET6_0_OR_GREATER` 天然分层 |
| LZMA (0x03) | ✅ | ✅ | vendor 源码，无 BCL 依赖——**零依赖约束的额外收益：新算法全 TFM 可用** |

### 3.3 架构与模式

沿用并显式化现有模式，新增代码不引入第五种：

| 模式 | 落点 |
| --- | --- |
| Strategy | `ICompressionProvider` / `IBinaryDiffer` 的全部实现（新增 LZMA、Footer 感知均以策略注入，不在算法类里 if-else 膨胀） |
| Builder | Core `DiffPipelineBuilder`（新增 `WithMinSavings` / `WithBundleOutput` / `WithFullFileFallback` 均为增量方法） |
| Null Object | 进度回调缺省为 `NullProgress`，调用方无 null 分支 |
| Facade | Bundle 的 `BundleWriter` / `BundleReader` 封装容器布局，外部不接触字节序细节 |
| 格式契约类 | **新增** `BsdiffFormat` 静态类：头部读写、`WriteInt64`/`ReadInt64`（sign-magnitude）、FormatVersion 常量、Footer 读写全部收拢——现状 `BsdiffDiffer` 与 `StreamingHdiffDiffer` 各有一份 `WriteInt64` 属重复胶水，必须消除；differ 类只保留算法本体 |

### 3.4 反胶水规则

- 公共类型单一职责：一个新 public 类型只回答一个问题（如 `PatchFooter` 只管 Footer 编解码，`PatchFormatDetector` 只管格式识别）。
- 内部助手一律 `internal sealed` / `static class`，禁止 public 工具大杂烩。
- 禁止层层适配：不允许"包装类里只有一行转发"的实现（现有 `StreamingHdiffDiffer.Dirty → new BsdiffDiffer().Dirty` 的每次实例化改为复用注入实例）。
- 异常即契约：新增三种公开异常类型承载可编程的降级决策，不用 bool/返回值传递失败原因。

### 3.5 性能规则

- **热路径零分配**：缓冲全部复用；net8.0+ 目标用 BCL 内置 `ArrayPool<byte>.Shared`、`GC.AllocateUninitializedArray`、`SearchValues`；ns2.0 提供约 30 行的 internal 轻量对象池（bucket 数固定，无第三方包）。
- **Span 化**：哈希（FNV-1a）、比较、拷贝路径在 net8.0+ 走 `ReadOnlySpan<byte>`，ns2.0 走 `Buffer.BlockCopy` 分支。
- **TFM 分层约定**：公共 API 各 TFM **签名完全一致**，差异只允许存在于 internal 实现层；实现方式沿用 Core 现行做法——csproj 条件编译文件（`<Compile Remove ... Condition>`）或单文件内 `#if` 分支，一个逻辑类型不拆成两个公共类型。
- **单次前向写**：所有输出流一次性顺序写完再回填头部，杜绝反复 Seek。
- **内存预算标注**：每个公开 API 在 XML 注释声明峰值内存量级。
- **基准守护**：建立 fixture 语料（不同大小 × 编辑模式），CI 对 patch 体积与耗时双指标设回归阈值。

---

## Phase 0：正确性修复（P1，M1）

### 0.1 修复 Brotli 死代码 + 多目标框架

**问题**：csproj 仅编 `netstandard2.0`，`BrotliCompressionProvider` 与 `BsdiffDiffer.Dirty` 中识别 0x02 的分支包在 `#if NET6_0_OR_GREATER` 内——该符号在 netstandard2.0 编译下永不定义。发布包中不存在 Brotli 提供者，0x02 补丁既不能生成也不能应用。

**方案**：与 Core 目标框架完全对齐，增加 net8.0 / 9.0 / 10.0 / 11.0（保留 netstandard2.0）：

```xml
<TargetFrameworks>netstandard2.0;net8.0;net9.0;net10.0;net11.0;</TargetFrameworks>
<IsAotCompatible Condition="'$(TargetFramework)' != 'netstandard2.0'">true</IsAotCompatible>
<EnableTrimAnalyzer Condition="'$(TargetFramework)' != 'netstandard2.0'">true</EnableTrimAnalyzer>
```

- **现有 `#if NET6_0_OR_GREATER` 无需修改**：net8.0+ 编译下该符号自动定义，Brotli 分支真实编入；ns2.0 资产维持无 Brotli 现状
- 引用解析变化：Core 的 net8.0+ 目标从「兼容引用 ns2.0 资产」变为「精确匹配同名 TFM 资产」，现代目标全部拿到带 Brotli 的新资产
- AOT/Trim 分析器随 net8.0+ 目标启用（对齐 Core），M2 的 LZMA vendor 源码从落地第一天就处于 AOT 约束下，问题前置暴露
- ns2.0 消费者应用 0x02 补丁 → `PatchFormatException` 带明确指引（可用性矩阵见 §3.2）
- 验证：CI 逐 TFM 构建矩阵（5 目标）+ `DifferentialTest`（net10.0 运行）Brotli round-trip；跨 TFM 保证「**应用输出**逐字节一致」——补丁字节本身不跨 TFM 强求一致（BCL 压缩实现差异，见 §4）

### 0.2 补丁完整性校验（尾部 Footer，老客户端兼容）

**问题**：`DiffPipeline.ApplyPatch` 对本地旧文件直接 `DirtyAsync` 后即 `File.Replace`。基线不一致或补丁损坏时，会**静默产出损坏的二进制**并替换原文件。

**设计**：固定长度尾部 Footer，不改动 BSDIFF 头部：

```
[BSDIFF 头(32/33B) | ctrl 块 | diff 块 | extra 块 | Footer(72B)]

  0    8   magic "GUPATCH\x01"（8 字节，含版本字节）
  8   32   基线文件 SHA256（生成时的 oldFile）
  40  32   目标文件 SHA256（newFile）
```

**兼容性**：现有 `Dirty` 主循环 `while (newPosition < newSize)` 读到 extra 块结束即停，分块定位只依赖头部长度——**永远不会读尾部字节**，老客户端应用带 Footer 补丁行为不变。

**实现**：

- `PatchFooter`（internal sealed）：编解码 + `TryRead(Stream)`（从末尾回退 72 字节探测 magic）
- 生成侧 `Clean`：写完三块后追加 Footer；SHA256 在文件已在内存时顺带计算，零额外 IO
- 应用侧 `Dirty`（`StreamingHdiffDiffer` 已委托至此，单一改动点）：
  1. `TryRead` 失败 → legacy 补丁，跳过校验（存量补丁行为不变）
  2. 应用前校验基线哈希 → 不匹配抛 `PatchBaseMismatchException`
  3. 应用后校验输出哈希 → 不匹配抛 `PatchVerificationException` 并删除输出文件
- `StreamingHdiffDiffer.Dirty` 每调用 `new BsdiffDiffer(_compressionProvider)` 的临时实例改为构造时注入并缓存（§3.4）

**公开异常契约**：`PatchFormatException`（格式损坏）、`PatchBaseMismatchException`（基线不匹配）、`PatchVerificationException`（输出校验失败）。

**Core 侧回退集成**：

```csharp
/// <summary>补丁校验失败时下载全量文件的回调；参数为目标文件相对路径，返回本地文件路径。</summary>
public Func<string, CancellationToken, Task<string>>? FullFileFallback { get; set; }
```

`ApplyPatch` 捕获两类校验异常：有委托 → 记录事件、全量替换；无委托 → 异常上抛由上层决策。数据源由调用方提供（OSS/推送已有 URL），Core 不新增下载依赖。

### 0.3 头部识别加固

以 Footer magic 为锚：带 Footer 的补丁格式字节永远按扩展头语义解析，消除"第 32 字节 ∈ {0x00,0x01,0x02}"启发式的歧义；无 Footer 存量补丁维持现启发式。识别逻辑收拢进 `PatchFormatDetector`（§3.4）。

---

## Phase 1：LZMA 压缩提供者（P1，M2）

### 1.1 源码内置（vendor）

- 来源：LZMA SDK（Igor Pavlov，**公有领域**），取纯托管 C# 版，裁剪为 `Compression/Lzma/` 单目录（约 15 文件：RangeCoder、LzOutWindow、Decoder/Encoder、CRC 等）
- 每个文件头保留归属声明；不动其算法结构，仅改命名空间为 `GeneralUpdate.Differential.Compression.Lzma`，清理可见性（类型 internal，仅 Provider 公开）

### 1.2 提供者实现

```csharp
public sealed class LzmaCompressionProvider : ICompressionProvider
{
    public byte FormatVersion => 0x03;

    /// <summary>LZMA 属性字节（lc/lp/pb/dictSize 打包），默认 0x5D 系标准档。</summary>
    public LzmaProperties Properties { get; init; } = LzmaProperties.Default;

    public Stream CreateCompressStream(Stream output, CancellationToken ct = default)
        => new LzmaEncoderStream(output, Properties, leaveOpen: true);

    public Stream CreateDecompressStream(Stream input, CancellationToken ct = default)
        => new LzmaDecoderStream(input, leaveOpen: true);
}
```

- `LzmaEncoderStream`/`LzmaDecoderStream`（internal sealed）：把 SDK 回调式 API 适配为 `Stream` 语义——这是**唯一允许的适配层**，一次写清，不层层包装
- 属性字节写进压缩流头部 5 字节（LZMA 惯例），解码端自描述
- `BsdiffDiffer.Dirty` 的格式 switch 增加 `0x03`（switch 表达式 + `PatchFormatDetector` 输出提供者，不散落 if-else）
- **AOT/Trim 验证**：Core 已开 `IsAotCompatible`，vendor 源码随库一起跑 native-aot 冒烟（沿用 `docs/native-aot.md` 流程）

**定位与默认值**：LZMA = 带宽优先（压缩比极致、解压约数十 MB/s），Brotli = 均衡快解压，BZip2 = legacy。库默认仍 BZip2，切换是调用方显式决策。

**验收**：压缩比基准——fixture 语料上 LZMA 补丁体积应 < BZip2 补丁体积的 90%（未达即调整 Properties 默认档位）；解压吞吐 ≥ 20MB/s（net10.0）。

---

## Phase 2：可靠性与性能（P2，M3）

### 2.1 取消贯穿 + 真异步 IO（原暂缓项「真异步」并入）

- 公共 API 保持 `Task` 返回（接口稳定），内部实现 `ReadAsync/WriteAsync` 直通，删除 `Task.Run` 包装（差分是 CPU+IO 混合，假 async 反而多一次调度）
- CT 传播规则：调度层 `Task.Run(action, ct)` 取消任务排队；执行层每个控制循环/每 N MB 检查 `ct.ThrowIfCancellationRequested()`；压缩流层面按提供者能力传递（Deflate/Brotli 的 async 重载带 CT，BZip2/LZMA vendor 源码在循环内检查）
- `IBinaryDiffer` 接口签名不变（参数已含 ct），方法体内不再"只查一次"
- 验收：100MB 级文件 diff/patch 中途取消 → 1 秒内抛 `OperationCanceledException`；无任务泄漏（临时文件清理挂钩取消路径）

### 2.2 `StreamingHdiffDiffer` 真流式化

**问题**：`MaxWindowSize` 超限后 `ReadFileWithBudget` 直接抛异常，大文件不可用。

**方案**：哈希索引只驻留内存（hash → old-file offset 列表，1GB / 16KB 步长 ≈ 6.5 万条目，约几 MB），旧文件本体不加载，候选命中 `FileStream.Seek` 按需读；新文件带重叠分块流式扫描。`MaxWindowSize` 语义变为「索引/缓冲预算」。

- ≤ 预算仍走全内存快速路径（保留现性能），超预算走流式路径——两路径共用 `ComputeDiff` 核心，仅数据供给抽象不同（`ReadOnlySpan` vs `Stream` 读段），不产生平行算法实现
- 文档纠偏：移除「HDiffPatch 算法」不实描述；类更名 `BlockHashDiffer`，旧名保留 `[Obsolete]` 别名一个版本周期

### 2.3 `BsdiffDiffer.Clean` 内存削减

- `db`/`eb` 大数组改直写 `MemoryStream`（`StreamingHdiffDiffer` 已有此模式，回移），峰值约降 2×newSize
- `ReadExactly(Stream, int)` 每次分配改为调用方复用缓冲
- 旧/新文件本体 + 后缀数组（≈17×old）待 M6 libsais 评估后再动

### 2.4 字面量合并

`ComputeDiff` 无匹配时按 64 字节切块（每块 24B 控制记录，不可压缩数据控制流膨胀约 37.5%）→ 连续无匹配字节累积为单一控制元组（4MB 上限分块），`lastEmitted` 逻辑不变。改动局限 else 分支。

---

## Phase 3：多文件 Patch Bundle 容器（P2，M4，原暂缓项）

### 3.1 容器格式 GUBUNDLE1（自研，零依赖）

**ZipArchive 被明确否决**：双重压缩层（entry 再压一层无意义——patch 自身已是压缩流）、中央目录反向定位、无逐条目哈希。自研 TLV 容器约 200 行，与 Footer 哲学一致：

```
[Header 16B][EntryTable N×(路径+元数据)][Data 区（各 patch 原样拼接）][Footer 32B]

Header:   magic "GUBNDL\x01" | u16 版本 | u16 flags | u32 条目数
Entry:    相对路径（u16 长度前缀 UTF-8，≤260B）| u64 patch 偏移 | u64 patch 长度
          | 32B patch 字节 SHA256 | 32B 目标文件 SHA256 | u8 flags
Footer:   整包（Header+EntryTable+Data）SHA256，供下载完整性校验
```

- Data 区**不二次压缩**（patch 已压缩），条目按 Clean 顺序前向写一次成型
- `BundleWriter`（Facade）：`await AddAsync(relativePath, patchStream)` → `WriteTo(Stream)`；流式构建，条目表先进内存（数量级 ≤ 数千条目，内存可忽略）
- `BundleReader`（Facade）：`IEnumerable<BundleEntry>` 前向枚举 + `OpenEntryStream(entry)` 定区读取；Footer 校验入口

### 3.2 Core 集成

- `DiffPipelineBuilder.WithBundleOutput(bool)`：开启后 Clean 产物为单个 `.gubundle` 而非 N 个 `.patch` + 散文件；未知文件直接进 Data 区原样存放（entry flags 标记 `Raw`）
- Dirty 侧：`BundleReader` 枚举驱动，逐条目走现有 `ApplyPatch`（含 Footer 校验 + 全量回退），整包 SHA256 先校验再应用
- **manifest 兼容**：bundle 模式为 opt-in，服务端不开启则流程与现状逐字节一致；开启属于服务端工具链决策，Core 侧 `VersionEntry` 增加可选字段，老客户端忽略

### 3.3 验收

单文件模式与 bundle 模式对同一 fixture 产出**最终应用目录逐字节一致**（等价性回归）；bundle 整包哈希翻转 → `PatchFormatException` 且不触碰任何目标文件。

---

## Phase 4：API 与生态（P2，M5）

| 项 | 内容 |
| --- | --- |
| Stream 重载 | `CleanAsync(Stream, Stream, Stream, ct)` / `DirtyAsync(Stream, Stream, Stream, ct)`；破坏性变更规避：新增 `IBinaryDiffer2 : IBinaryDiffer`，路径版本由扩展方法实现（extension methods on IBinaryDiffer），老实现不受影响 |
| 单文件进度 | 可选 `IProgress<DifferProgress>`（Null Object 缺省，§3.3）：已处理字节/总量/阶段枚举；进度采样点在扫描循环，粒度约 1%，采样本身零分配（struct 参数） |
| 性价比阈值 | `WithMinSavings(double percent)`：patch 体积 ≥ 原文件 ×(1−percent) 时跳过差分，manifest 登记全量文件 |
| Footer 元数据查询 | `PatchMetadata.ReadFooter(string)`：工具链查询哈希/格式字节，用于归档校验 |
| 文档纠偏 | README：FormatVersion-TFM 矩阵、各提供者定位对比表、vendor 目录清单与许可证归属 |

---

## Phase 5：小文件相似度差分（P2/P3，M5 可选，原「字典模式」重构项）

**动机**：同发布内高度相似的无基线文件（多语言资源 DLL、同依赖不同版本）目前只能全量走 extra。zstd 字典在本约束下不可行，改用**同发布内自参照差分**：

- Clean 阶段对无基线文件建立轻量指纹（复用块哈希：采样 N 个 chunk hash 作 sketch，内存 O(1)）
- 相似度 = 与其他候选文件 sketch 交集数，超过阈值 → 以该候选为 `oldFile` 走现有 `CleanAsync`，manifest 该条目登记 `PatchBaseFile` 字段
- Dirty 侧：先还原/定位基线文件（同 bundle 内其他条目或已装文件），再走常规 `ApplyPatch`；Footer 的基线哈希校验天然覆盖"基线文件必须是那份文件"

**为何优雅**：Differential 库**零改动**（就是换个 oldFile），改动集中在 Core manifest 与 Clean 调度；复用 Footer 校验与回退链路，无新格式、无新依赖。

**风险控制**：默认关闭（`WithSimilarityDiff` 显式开启）；sketch 阈值与候选规模上限可配，防止 O(N²) 指纹比对（候选按 sketch 分桶，均摊近线性）。

---

## Phase 6：算法深水区（P3，M6 按需立项）

| 项 | 说明 |
| --- | --- |
| 后缀排序加固 | `SuffixSort.Split` 递归改显式栈（半天，建议无条件随 M3 做）；libsais 级替换需 vendor 大量 unsafe 源码，与零依赖红线冲突，**仅在出现硬性能诉求时评估** |
| 滚动哈希 / CDC | Rabin-Karp 变长分块索引，插入/删除错位鲁棒性数量级提升；预估 1–2 周，仅当 2.4 后仍有对齐失败率诉求时立项 |
| >2GB 文件 | 游标 `int` → `long`（BSDIFF 控制字段本就 int64），有大文件诉求时立项 |

---

## 4. 测试计划

| 类别 | 用例 |
| --- | --- |
| Round-trip 矩阵 | TFM（ns2.0 / net8.0 / net10.0 实跑，net9 / net11 由 CI 构建矩阵覆盖）× 提供者（BZip2/Deflate/Brotli/LZMA）× 文件规模（0B/1B/1KB/1MB/64MB）× 编辑模式（头/中/尾插入、删除、乱序、全同、全随机）；跨 TFM 断言**应用输出**逐字节一致 |
| 确定性 | 同输入 → 逐字节相同补丁（同 TFM 内；跨 TFM 不强求，因 BCL 压缩流实现差异） |
| Footer 兼容 | 带 Footer 补丁 × 老版 `Dirty` 截断读取 → 输出正确；legacy 补丁 × 新 `Dirty` → 行为不变 |
| 校验与回退 | 基线篡改 → `PatchBaseMismatchException` → 回退委托被调；尾字节翻转 → `PatchVerificationException`；无委托 → 上抛 |
| 损坏模糊测试 | 补丁/整包随机位翻转 → 不崩溃、不挂死、异常 ∈ 三类契约异常 |
| 取消与异步 | 中途取消 1 秒内抛出；异步实现与同步语义等价（同一 fixture 输出逐字节一致） |
| Bundle 等价性 | 单文件模式 vs bundle 模式最终目录逐字节一致；整包哈希校验失败 → 零文件被触碰 |
| 相似度差分 | 构造同源双文件（改 5% 字节）→ 命中相似差分且应用结果与直接拷贝一致；阈值下不误触发 |
| 内存/性能 | 64MB Clean 峰值内存断言预算；fixture 语料 patch 体积/耗时双指标 CI 回归门 |
| LZMA | Properties 参数化 round-trip；native-aot 冒烟（沿用 `docs/native-aot.md`） |

## 5. 兼容性与发布策略

- **版本序列**：`10.6.0`（M1：Brotli 修复 + Footer + 异常契约）→ `10.7.0`（M2：LZMA 0x03）→ `10.8.0`（M3：异步/流式/字面量合并）→ `11.0.0`（M4：bundle，容器格式属对外格式承诺，主版本号宣示）→ M5 随小版本
- **格式门控**：0x03 需 ≥10.7.0 客户端；bundle 需 ≥11.0.0；新补丁的头部格式字节带 footer 标志位（`0x80|format`），<10.6.0 客户端只识别 `0x00`–`0x02`，遇到新补丁会以“不支持的压缩格式”**明确拒绝**，不会错位应用
- **默认值不变**：默认提供者仍 BZip2；bundle/相似度差分均 opt-in；存量补丁、存量 manifest 全程可用
- **发布清单**：csproj Version/ReleaseNotes；README FormatVersion-TFM 矩阵（含 ns2.0 无 Brotli 的门控说明）；vendor 目录许可证归属表；CI 五目标（ns2.0/net8/net9/net10/net11）构建矩阵作为发布前置检查

## 6. 风险与缓解

| 风险 | 等级 | 缓解 |
| --- | --- | --- |
| LZMA vendor 源码裁剪引入移植缺陷 | 中 | 只裁不改算法；round-trip 全矩阵 + 与官方 SDK 产物交叉验证（同输入压缩结果逐字节一致） |
| Footer 被中间链路（OSS 校验、CDN）截断 | 低 | magic 探测失败即按 legacy 补丁处理；服务端发布后增加 Footer 存在性校验 |
| 流式路径高碰撞数据上 Seek 劣化 | 中 | 保留全内存快速路径；基准守护两路径分流阈值 |
| bundle 成为对外格式承诺，演进受限 | 中 | Header 携带版本与 flags 字段，Entry 定长区预留扩展位；容器解析集中 Facade 单点 |
| 异步化后 netstandard2.0 上 CT 语义不完整（老 BCL 忽略流 CT） | 低 | CT 在自研循环层强制检查，不依赖压缩流自身语义 |
| 相似度差分误配基线 | 低 | Footer 基线哈希硬校验兜底——配错必抛 `PatchBaseMismatchException` 并回退全量 |
| 多 TFM 行为分叉（补丁字节跨 TFM 差异被误判为 bug；ns2.0/net8+ 走不同分支） | 低 | 格式契约类集中字节序/头部逻辑；跨 TFM 以「应用输出一致」为准绳并写入测试；CI 五目标构建矩阵防漏编 |

## 7. 里程碑与工作量

```
M1（2–3 天，P1）0.1 多目标+Brotli → 0.2 Footer+异常契约 → 0.3 格式锚定
M2（3–4 天，P1）LZMA vendor 裁剪 → Stream 适配层 → Provider+switch → 交叉验证+AOT 冒烟
M3（5–7 天，P2）2.1 取消+异步 → 2.4 字面量合并 → 2.3 内存削减 → 2.2 真流式（含 Split 显式栈）
M4（约 1 周，P2）3.1 容器读写 Facade → 3.2 Core 集成 → 3.3 等价性回归
M5（3–5 天，P2/P3）Phase 4 API → Phase 5 相似度差分（可选）→ 文档纠偏
M6（按需）CDC / >2GB / libsais 评估
```

依赖关系：M1 是 Footer/异常契约地基，M2–M5 全部复用；M4 依赖 M1（bundle 条目即带 Footer 补丁）；Phase 5 依赖 M1 + M4（基线定位需 bundle/manifest 配合）。


## 9. 实施状态（10.6.0 已发布于 PR）

| 项 | 状态 |
| --- | --- |
| 0.1 多目标 + Brotli 修复 | ✅ ns2.0 + net8/9/10/11，Brotli 二进制级验证 |
| 0.2 Footer 完整性校验 + 三类异常 | ✅ 含老客户端前向兼容验证 |
| 0.2 Core `FullFileFallback` | ✅ 集成测试覆盖 |
| 0.3 Footer magic 锚定 | ✅ |
| 1.1/1.2 LZMA vendor + 增量解码 + Provider (0x03) | ✅ Python liblzma 双向交叉验证 |
| 2.1 取消贯穿 + 异步 apply + 取消清理 | ✅ <1s 验收 |
| 2.2 真流式化 | ◐ 更名 BlockHashDiffer + 契约化报错已落地；磁盘-backed 匹配按 Phase 6 路线 |
| 2.3 磁盘累积器（64MB 阈值内存优先）+ Split 显式栈（池化） | ✅ >64MB 路径实测 |
| 2.4 字面量合并 | ✅ 控制流膨胀 37.5% → 0.17% |
| **额外修复** | **seek 语义统一到上游标准**（原 StreamingHdiff 生成端存在错位缺陷）；legacy 补丁以 Footer 判别走原时序，v10.5.0 补丁兼容性经 master 真实生成夹具验证 |
| 3.x GUBUNDLE1 容器 | ✅ 库层读写 + Core `WithBundleOutput`/`ProduceBundle` + Dirty 透明解包，端到端与散装流程逐字节等价 |
| 4.x `WithMinSavings` / `PatchMetadata.ReadFooter` / 文档纠偏 | ✅（Stream 重载/单文件进度未做） |

### 发布契约（生产部署必须遵守）

1. **版本配套**：patch 的 seek 语义与 Footer 自 10.6.0 起变更——**服务端打包与客户端库必须同版本上线**。旧客户端（<10.6.0）因头部标志位（`0x80`）无法识别新补丁，会明确报错而不是错位应用，升级期间应对旧版本客户端下发全量包；新客户端应用旧补丁走 legacy 时序（兼容，但建议重新生成）。头部声明了 footer 而尾部缺失或损坏的补丁按 `PatchFormatException` 处理（可触发全量回退），不会降级为 legacy 语义。
2. **格式门控**：0x02(Brotli) 需 net8+ 客户端资产；0x03(LZMA) 需 ≥10.6.0 客户端；bundle 需 ≥10.6.0 两端。按客户端版本清单门控是否下发差分，否则下发全量。
3. **默认值**：库默认 BZip2、loose 布局、无 fallback、无 MinSavings——全部新能力 opt-in。
4. **待补验证**：AOT 动态发布冒烟（本机缺 C++ 工具链，命令：`dotnet publish tests/AotSmoke -c Release -r win-x64`）；DifferentialTest 已多目标 net8.0+net10.0 双运行时。
