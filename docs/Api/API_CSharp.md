# Synchrotron C# 接口（API — C#）

> 文档版本：v6.0（2026-12-23）。
> 定位：**接口文档（使用者看）**，只记录「不读文档就会用错」的公开成员用法。按「类型 → 成员」组织：签名 / 作用 / 参数 / 返回 / 注意 / 示例。
> 命名空间：`Synchrotron`（未写 `using Synchrotron;` 时全部公开类型不可见）。跨进程字节布局与场景教程见 [`../Guide/MEMORY_CONTRACT.md`](../Guide/MEMORY_CONTRACT.md)。

## 模块概述

| 类型 | 作用 |
| --- | --- |
| `RingChannel` | 一段共享内存的本地视图：创建/打开、指令收发、批次租用、记录读写归还、持久片与压缩 |
| `ChannelOptions` | 段参数（创建 / 打开预期） |
| `ChannelRole` | 本进程角色：`Creator` / `Opener` |
| `SynStatus` | 所有成员统一的返回码 |
| `Command` | 一条已读出的指令（opcode + 载荷副本） |
| `RecordRef` | 一条记录的位置与代数（16 B，可直接放进指令载荷） |
| `RecordView` | 记录的非托管零拷贝视图（单块连续） |
| `RecordBatch` | 批次句柄（纯本地，由 `TryBeginBatch` 产生） |

## 共性契约（所有类型共享，后续条目不再重复）

- **不抛异常，用返回值表达结果**：除构造与属性外，可能失败的成员返回 `SynStatus`；失败时 `out` 参数为 `null` 或 `default`。
- **一个实例对应一段中的一个位置**：`RingChannel` 实例由 `TryCreate` 或 `TryOpen` 得到；**非线程安全**，同一实例不要被多线程并发使用。
- **两侧写法相同**：创建方与打开方除创建/打开入口与环方向外 API 完全一致；每侧只管理自己拥有的数据片。
- **库不解析 opcode**：除保留的 `SkipOpcode`（`0xFFFFFFFE`）外，opcode 含义完全由调用方约定；库不做请求-响应配对，也不提供等待循环。
- **库不检测对端退出，也不提供段内重置**：对端退出即重建段。
- **必须释放**：`RingChannel` 实现 `IDisposable`，用完调用 `Dispose()`（或 `using`）；每次会话使用唯一段名。
- **字节布局**：头页、块、环、帧的跨进程/跨语言原始字节约定见 [`MEMORY_CONTRACT.md`](../Guide/MEMORY_CONTRACT.md) §1。

---

## §1 RingChannel

> 命名空间：`Synchrotron` ｜ `public sealed unsafe class RingChannel : IDisposable`
> 设计意图：一段命名共享内存的使用者入口；两侧（创建方 / 打开方）API 完全相同。**非线程安全**，同一实例只在一个线程使用。
>
> 握手判据：创建方轮询 `OpenerPid != 0` 判断打开方已认领；打开方 `TryOpen` 成功即对端已在。
> 环方向：创建方写环 0、读环 1；打开方写环 1、读环 0（公开 API 不暴露环对象，始终操作本进程自己的写环/读环）。

### RingChannel.TryCreate 创建一段命名共享内存

- 签名：`public static SynStatus TryCreate(string name, ChannelOptions? options, out RingChannel? segment)`
- 作用：创建并初始化一段新的命名共享内存；只创建主片，不预创建数据片。
- 参数：
  - `name`：段名，进程间唯一。
  - `options`：段参数；`null` 表示使用默认值。
  - `segment`：成功时的实例；失败为 `null`。
- 返回：
  - `Ok`：成功；`Role == ChannelRole.Creator`、`MappedRegionCount == 1`、`OwnedRegionCount == 0`、`AllocatedBytes == 0`、`OpenerPid == 0`、`Options` 为归一化后的参数。
  - `InvalidArgument`：`name` 为空或全空白；或 `options.IsValid == false`。
  - `BadState`：同名段已存在，或系统拒绝创建。
- 示例：

  ```csharp
  if (RingChannel.TryCreate("my-channel", null, out RingChannel? creator) != SynStatus.Ok)
      throw new InvalidOperationException("创建失败");
  ```

### RingChannel.TryOpen 打开既有段并认领对端位置

- 签名：`public static SynStatus TryOpen(string name, ChannelOptions? expectedOptions, out RingChannel? segment)`
- 作用：打开已存在的段并认领对端位置（握手；把段的已打开方归属设为当前进程）；不预先映射数据片，数据片在首次 `TryGetRecord` 时按需映射。
- 参数：
  - `name`：段名。
  - `expectedOptions`：本地预期参数；`null` 表示不比对、直接打开。非 `null` 时归一化后比较 `RingBytes` 与 `RegionBytes`（不比较 `MainDataBytes`、`MaxTotalBytes`、`AutoGrow`）。
  - `segment`：成功时的实例；失败为 `null`。
- 返回：
  - `Ok`：成功；`Role == ChannelRole.Opener`、`MappedRegionCount == 1`、`OwnedRegionCount == 0`。
  - `InvalidArgument`：`name` 为空或全空白；`expectedOptions` 的 `RingBytes`/`RegionBytes` 与段不符；或段信息与预期布局不符。
  - `NotFound`：段不存在，或段尚未就绪（创建方尚未完成初始化）。
  - `BadMagic`：目标不是本库的段。
  - `BadVersion`：段的主版本与本地不符。
  - `BadState`：该段已有打开方认领（一段只能被成功打开一次）。
- 注意：成功时 `Options` 由段信息还原（`RingBytes`、`RegionBytes`、`MainDataBytes`、`MaxTotalBytes`），**`AutoGrow` 恒为 `false`**——打开方当前无法通过公开 API 开启自动加片。
- 示例：

  ```csharp
  if (RingChannel.TryOpen(name, null, out RingChannel? opener) != SynStatus.Ok)
      throw new InvalidOperationException("打开失败");
  ```

### RingChannel.Dispose 释放本地映射

- 签名：`public void Dispose()`
- 作用：解除本实例持有的全部本地共享内存映射；可与 `using` 配合。
- 注意：释放后 `Alive == false`；此后本实例的指令收发、批次、记录、持久片、压缩操作一律返回 `BadState`。已取得的 `RecordView` 不得再使用。

### RingChannel.Role 本实例的角色

- 签名：`public ChannelRole Role { get; }`
- 作用：`TryCreate` 得到 `ChannelRole.Creator`；`TryOpen` 得到 `ChannelRole.Opener`。

### RingChannel.Options 本机参数

- 签名：`public ChannelOptions Options { get; }`
- 作用：创建方为归一化后的创建参数；打开方为由段信息还原的参数（`AutoGrow` 恒为 `false`）。

### RingChannel.Alive 映射是否有效

- 签名：`public bool Alive { get; }`
- 作用：未 `Dispose` 时为 `true`；`Dispose()` 后为 `false`。

### RingChannel.MappedRegionCount 已映射片数

- 签名：`public int MappedRegionCount { get; }`
- 作用：当前已映射的片数（含主片与已映射的对端数据片）。创建/打开成功后为 `1`；首次成功 `TryGetRecord` 映射对端数据片后加 1。

### RingChannel.RingBytes 每环缓冲字节数

- 签名：`public int RingBytes { get; }`
- 作用：单个环的环形缓冲字节数（不含 128 B 指针区），默认 16384；创建时写入段，双方一致。

### RingChannel.OpenerPid 已认领的打开方 PID

- 签名：`public uint OpenerPid { get; }`
- 作用：`0` 表示尚无打开方认领；打开方成功 `TryOpen` 后为打开方 PID（打开方自身视图中也是自己 PID）。
- 注意：库没有 `IsPeerPresent`；创建方用 `OpenerPid != 0` 判断对端已出现。

### RingChannel.MaxTotalBytes 数据片总字节上限

- 签名：`public ulong MaxTotalBytes { get; }`
- 作用：段的数据片总字节上限（`0` 表示不限），初始化后不变。
- 注意：只计数据片（临时 + 持久），不含主片；加片前检查 `AllocatedBytes + RegionBytes <= MaxTotalBytes`（`MaxTotalBytes != 0` 时），超出返回 `Full` 且不加片。

### RingChannel.AllocatedBytes 当前已创建数据片总字节数

- 签名：`public ulong AllocatedBytes { get; }`
- 作用：当前已创建的数据片总字节数（临时 + 持久，不含主片）。加片时增加 `RegionBytes`；`TryCompact` 销毁空闲临时片后减去对应片字节数。

### RingChannel.OwnedRegionCount 本进程拥有的数据片数

- 签名：`public int OwnedRegionCount { get; }`
- 作用：本进程拥有的数据片数（不含主片与主片数据区）。创建/打开后为 `0`；加临时片或持久片加 1；`TryCompact` 销毁后减。

### RingChannel.WriteFreeBytes 写环剩余可写字节数

- 签名：`public int WriteFreeBytes { get; }`
- 作用：本进程写环当前剩余可写字节数（`RingBytes - 待读帧字节数`），不小于 0。

### RingChannel.WritePendingBytes 写环待读字节数

- 签名：`public int WritePendingBytes { get; }`
- 作用：本进程写环中尚未被读走的字节数（按整帧 `align8(8 + payloadLength)` 计）。

### RingChannel.ReadPendingBytes 读环待读字节数

- 签名：`public int ReadPendingBytes { get; }`
- 作用：本进程读环中尚未被读走的字节数。

### RingChannel.MaxPayloadBytes 单帧载荷上限

- 签名：`public int MaxPayloadBytes { get; }`
- 作用：单帧最大载荷 = `RingBytes - 8 - 8`（帧头 8 B + 预留跳过标记 8 B）；默认 16368；不足时为 0。

### RingChannel.TryWriteCommand 写入一条指令

- 签名：`public SynStatus TryWriteCommand(uint opcode, ReadOnlySpan<byte> payload)`
- 作用：向本进程写环写入一帧变长指令；载荷原样拷贝，写入即发布，无需二次通知。空载荷合法（整帧 8 B）。
- 返回：
  - `Ok`：已发布。
  - `Full`：环内剩余空间装不下整帧；若环尾放不下整帧，需同时装下「尾部剩余空间（跳过标记）+ 整帧」，两者之和超过总空闲时返回 `Full`。
  - `PayloadTooLarge`：`payload.Length > MaxPayloadBytes`。
  - `InvalidArgument`：`opcode == SkipOpcode`（`0xFFFFFFFE`）。
  - `BadState`：段已释放。
- 注意：
  - `Full` **不是背压信号**，只表示容量规划不足或对端跟不上；不要写成「重试直到成功」。
  - 写入不要求对端已认领，对端晚些读取仍可收到。
  - 除 `SkipOpcode` 外 opcode 由调用方约定。

### RingChannel.TryPeekCommand 预览下一条指令

- 签名：`public SynStatus TryPeekCommand(out uint opcode, out int payloadLength)`
- 作用：预览本进程读环的下一条指令，**不推进读指针**；返回其 `opcode` 与载荷字节数。
- 返回：`Ok`；`Empty`（读环无待读指令）；`BadState`（段已释放，或环内帧/跳过标记损坏）。
- 注意：读到跳过标记时自动跳过并继续寻找下一帧。

### RingChannel.TryReadCommand 读取下一条指令（返回副本）

- 签名：`public SynStatus TryReadCommand(out Command command)`
- 作用：读出本进程读环的下一条指令并推进读指针；`command.Payload` 为载荷的独立副本，可安全保留。
- 返回：`Ok`；`Empty`；`BadState`（段已释放，或环内帧/跳过标记损坏）。
- 注意：自动跳过环尾跳过标记。

### RingChannel.TryReadCommand 读取下一条指令到调用方缓冲区

- 签名：`public SynStatus TryReadCommand(Span<byte> destination, out uint opcode, out int payloadLength)`
- 作用：零分配变体：把下一条指令的载荷拷到 `destination`，返回 `opcode` 与 `payloadLength`，并推进读指针。
- 返回：`Ok`；`Empty`；`PayloadTooLarge`（`destination` 长度小于下一条载荷，且**读指针不推进**）；`BadState`。
- 注意：缓冲区不足时不消费该条指令，换更大缓冲区可再次读取同一条。

### RingChannel.TryBeginBatch 开启一个批次

- 签名：`public SynStatus TryBeginBatch(out RecordBatch batch)`
- 作用：开启一个新的本地批次，返回非空句柄（`batch.IsEmpty == false`）。批次是纯本地结构，不进入共享内存；同一实例可并存多个批次，各自独立释放。
- 返回：`Ok`；`BadState`（段已释放）。

### RingChannel.TryRent 在批次内租用记录

- 签名：`public SynStatus TryRent(in RecordBatch batch, int payloadBytes, out RecordRef record, out RecordView view)`
- 作用：在批次内租用 `payloadBytes` 字节的记录，返回记录引用与可写视图；记录自动记入该批次，随 `TryReleaseBatch` 整批回收。
- 参数：`batch` 批次句柄；`payloadBytes` 载荷字节数（必须 `> 0`）；`record` / `view` 成功时的结果。
- 返回：
  - `Ok`：成功；`record.Length == payloadBytes`、`record.Offset` 16 字节对齐、`record.Generation != 0`、`record.RegionIndex >= 1`；`view.Length == payloadBytes` 且 `view.Record == record`。
  - `InvalidArgument`：`payloadBytes <= 0`。
  - `PayloadTooLarge`：超过单块最大载荷（`max(RegionBytes - 512 - 8, MainDataBytes - 8)`；默认 `MainDataBytes = 0` 时为 `RegionBytes - 520`）。
  - `NoPage`：无可用空间且 `AutoGrow == false`，或加片失败。
  - `Full`：自动加片会超过 `MaxTotalBytes`。
  - `BadState`：段已释放；批次句柄为空、未知或已释放。
- 注意：
  - **只在临时片中分配**，不会选中持久片或主片数据区（即使它们有空闲空间）；持久片请用无批次重载。
  - `AutoGrow == true` 时无洞会自动新增临时片；批次内因此新建的片会记入批次，但释放时**只记录不销毁**。
  - 写入内容用 `view.AsWritableSpan()`。

### RingChannel.TryReleaseBatch 整批回收

- 签名：`public SynStatus TryReleaseBatch(in RecordBatch batch)`
- 作用：收到对端回执后调用，回收该批次内仍然有效的全部记录；已归还、已失效或已被复用的引用会被跳过，不影响新块。批次内新建的临时片**只记录不销毁**，保留复用。
- 返回：`Ok`（重复调用同一批次也返回 `Ok`，**幂等**，不改变任何状态）；`BadState`（段已释放；批次句柄为空、未知或属于其他实例）。
- 注意：
  - 释放后旧 `RecordRef` 失效：`TryGetRecord` / `TryReleaseRecord` 返回 `BadState`；已释放批次再传给 `TryRent` 返回 `BadState`。
  - 已取得的 `RecordView` 是裸指针视图，批次释放后不得再使用。
  - 多批次相互独立：释放 A 不影响 B 的记录。
  - 新建临时片不销毁；需要把空闲片还给系统时按需再调用 `TryCompact()`。

### RingChannel.TryRent 手动租用记录（无批次）

- 签名：`public SynStatus TryRent(int payloadBytes, out RecordRef record, out RecordView view)`
- 作用：在本侧拥有的所有片（临时片 + 持久片 + 主片数据区，若有）中租用一块记录；不记入任何批次，不参与批次回收，归还完全由 `TryReleaseRecord` 决定。
- 返回：
  - `Ok`：成功，返回引用与可写视图（同批次重载）。
  - `InvalidArgument`：`payloadBytes <= 0`。
  - `PayloadTooLarge`：超过单块最大载荷。
  - `NoPage`：无可用空间且 `AutoGrow == false`，或加片失败。
  - `Full`：自动加片会超过 `MaxTotalBytes`。
  - `BadState`：段已释放。
- 注意：`AutoGrow == true` 时无洞会自动新增临时片（受 `MaxTotalBytes` 限制），新增片不属于任何批次。持久片内的块用本重载租用并逐块 `TryReleaseRecord` 归还。

### RingChannel.TryGetRecord 读取一条记录

- 签名：`public SynStatus TryGetRecord(in RecordRef record, out RecordView view)`
- 作用：按引用定位记录；若 `record.RegionIndex` 尚未映射，会按需映射该数据片（对端片或本侧片）；返回连续只读视图（单块、零拷贝）。
- 返回：
  - `Ok`：成功；`view.Length == record.Length`、`view.Record == record`、`view.Pointer` 指向载荷起点、`view.AsSpan()` 为整条载荷。
  - `NoRegion`：引用的片尚未映射、不存在或尚未就绪。
  - `InvalidArgument`：引用参数非法（`Length <= 0`、`Offset < 0`、`Offset % 16 != 0`），或块超出所在片范围。
  - `BadState`：记录已失效（已归还、已复用、代数或长度不符），或段已释放。
  - `BadMagic` / `BadVersion`：映射的数据片与段布局不符。
- 注意：`default(RecordRef)` 的 `Length == 0` → `InvalidArgument`；伪造片号 → `NoRegion`；伪造代数、长度或指向载荷内部 → `BadState`。

### RingChannel.TryReleaseRecord 手动归还一条记录

- 签名：`public SynStatus TryReleaseRecord(in RecordRef record)`
- 作用：归还本进程拥有的块（**只有块的属主可以归还**）。
- 返回：
  - `Ok`：已归还；之后该 `RecordRef` 的 `TryGetRecord`（本侧或对端）返回 `BadState`。
  - `InvalidArgument`：引用所在片不属于本实例；引用参数非法；块超出片范围。
  - `BadState`：重复归还（记录已失效：已归还、已复用、长度不符），或段已释放。
- 注意：对端持有的 `RecordRef` 调用本成员返回 `InvalidArgument`；已归还的块再归还返回 `BadState`。

### RingChannel.TryAddPersistentRegion 申请一片持久片

- 签名：`public SynStatus TryAddPersistentRegion()`
- 作用：手动申请一片新的持久数据片（属主为本进程）。
- 返回：`Ok`（`OwnedRegionCount` 加 1、`AllocatedBytes` 加 `RegionBytes`）；`Full`（加片会超过 `MaxTotalBytes`，不创建）；`BadState`（段已释放，或片创建失败，失败时 `AllocatedBytes` 不变）。
- 注意：不依赖 `AutoGrow`；持久片不参与自动加片、不参与批次回收、永不被 `TryCompact` 销毁；其块必须用无批次 `TryRent(int, ...)` 租用并逐块 `TryReleaseRecord` 归还。打开方同样可以调用。

### RingChannel.TryCompact 手动压缩

- 签名：`public SynStatus TryCompact()`
- 作用：销毁本侧**完全空闲**的临时数据片（没有任何存活记录），并把对应字节数从 `AllocatedBytes` 扣除。
- 返回：`Ok`（没有可销毁的片也返回 `Ok`）；`BadState`（段已释放）。
- 注意：
  - 主片与持久片永不参与压缩；仍有存活记录的临时片保留。
  - 只处理本侧自己的片，不解除对端片的映射；销毁的片号不复用。
  - 压缩后旧 `RecordRef` 的 `TryGetRecord` 返回 `NoRegion` 或 `BadState`（不保证 `Ok`），调用方不得继续使用。
  - 压缩后可重新加片；`AutoGrow` 开启时下次无洞自动加临时片。

---

## §2 ChannelOptions

> 命名空间：`Synchrotron` ｜ `public sealed class ChannelOptions`
> 设计意图：段参数（创建 / 打开预期）。创建时归一化后写入段；打开时可作为预期参数比对。数据片总字节数 `RegionBytes` 包含片开头的 512 B 头页（布局见 [`MEMORY_CONTRACT.md`](../Guide/MEMORY_CONTRACT.md) §1.1）。

### ChannelOptions.RingBytes 每环缓冲字节数

- 签名：`public int RingBytes { get; set; }`
- 默认：`16384`。
- 约束：`64 ≤ RingBytes ≤ 67 108 864`；`Normalize()` 时向上对齐到 64。

### ChannelOptions.RegionBytes 数据片总字节数

- 签名：`public int RegionBytes { get; set; }`
- 默认：`262 144`。
- 约束：`536 ≤ RegionBytes ≤ 1 073 741 824`；归一化向上对齐 64。

### ChannelOptions.MainDataBytes 主片创建方数据区

- 签名：`public int MainDataBytes { get; set; }`
- 默认：`0`（主片无数据区）。
- 约束：`0 ≤ MainDataBytes ≤ 1 073 741 824`；归一化向上对齐 64。
- 注意：该数据区归创建方，行为与持久片一致：不参与自动加片、批次回收与压缩销毁。

### ChannelOptions.MaxTotalBytes 数据片总字节上限

- 签名：`public ulong MaxTotalBytes { get; set; }`
- 默认：`0`（不限）。
- 注意：初始化后不变；`IsValid` 不检查此值。只计数据片，不含主片。

### ChannelOptions.AutoGrow 是否自动加临时片

- 签名：`public bool AutoGrow { get; set; }`
- 默认：`false`。
- 注意：只影响本侧是否在无可用空间时自动新增临时片；不影响 `TryAddPersistentRegion()`，也不解除 `MaxTotalBytes` 限制。**不写入段**，是本地行为选项；打开方通过 `TryOpen` 得到的 `Options.AutoGrow` 恒为 `false`。

### ChannelOptions.IsValid 参数是否在允许范围内

- 签名：`public bool IsValid { get; }`
- 作用：检查 `RingBytes`、`RegionBytes`、`MainDataBytes` 是否在允许范围（不检查 `MaxTotalBytes`，不做对齐）。`TryCreate` 在归一化前校验它。

### ChannelOptions.Normalize 归一化参数

- 签名：`public ChannelOptions Normalize()`
- 作用：返回新实例：`RingBytes`、`RegionBytes`、`MainDataBytes` 向上对齐到 64；`MaxTotalBytes`、`AutoGrow` 原样保留；不修改调用方实例，不校验取值范围（调用前应确保 `IsValid`）。
- 示例：`new ChannelOptions { RegionBytes = 10000 }.Normalize().RegionBytes == 10048`

---

## §3 SynStatus

> 命名空间：`Synchrotron` ｜ 返回值状态码；`0` 为成功，非 `0` 为失败原因。

### SynStatus.Ok 成功

- 数值：`0`。
- 说明：操作完成。

### SynStatus.Empty 读环暂无待读指令

- 数值：`1`。
- 处置：退避后重试。

### SynStatus.Full 空间不足 / 触达容量上限

- 数值：`2`。
- 触发：环内剩余空间装不下整帧；或加片会超过 `MaxTotalBytes`。
- 注意：**视为设计错误 / 容量上限**，不是背压信号。

### SynStatus.BadMagic 段魔数不符

- 数值：`3`。
- 触发：目标对象不是本库的段。

### SynStatus.BadVersion 版本不符

- 数值：`4`。
- 触发：段的主版本与本地不符。处置：升级调用方。

### SynStatus.PayloadTooLarge 载荷过大

- 数值：`5`。
- 触发：载荷超过单帧上限、超过单块最大载荷，或目标缓冲区不足。

### SynStatus.InvalidArgument 参数非法

- 数值：`6`。
- 触发：名字为空、选项非法、`opcode == SkipOpcode`、引用参数非法（长度 ≤ 0 / 负偏移 / 未 16 对齐 / 越界）、越权归还、打开参数与段不符。

### SynStatus.NoPage 无可用空间

- 数值：`7`。
- 触发：无可用空间且未开启 `AutoGrow`，或加片失败。处置：释放记录 / 开启 `AutoGrow` / 手动 `TryAddPersistentRegion`。

### SynStatus.BadState 状态非法

- 数值：`8`。
- 触发：段已释放、打开方已被认领、记录已失效、批次句柄无效或已释放。

### SynStatus.NotFound 段不存在或未就绪

- 数值：`9`。
- 触发：`TryOpen` 时段不存在，或段尚未就绪。处置：先建段或稍后重试。

### SynStatus.NoRegion 引用的片未映射

- 数值：`10`。
- 触发：`TryGetRecord` 引用的片尚未映射、不存在或尚未就绪。

---

## §4 Command

> 命名空间：`Synchrotron` ｜ `public readonly struct Command`
> 一条已读出的指令。

### Command.构造函数 构造一条指令

- 签名：`public Command(uint opcode, byte[] payload)`

### Command.Opcode 操作码

- 签名：`public uint Opcode { get; }`

### Command.Payload 载荷字节

- 签名：`public byte[] Payload { get; }`
- 注意：`TryReadCommand(out Command)` 给出的载荷是独立副本。

---

## §5 RecordRef

> 命名空间：`Synchrotron` ｜ `public readonly struct RecordRef : IEquatable<RecordRef>`
> 一条记录的位置与代数；只含原始类型字段，可直接序列化放进指令载荷。

### RecordRef.构造函数 构造记录引用

- 签名：`public RecordRef(uint regionIndex, int offset, int length, uint generation)`

### RecordRef.RegionIndex 所在片号

- 签名：`public uint RegionIndex { get; }`
- 说明：数据片号从 1 起；主片为 0。

### RecordRef.Offset 块起点相对片基址的偏移

- 签名：`public int Offset { get; }`
- 说明：16 字节对齐。

### RecordRef.Length 载荷字节数

- 签名：`public int Length { get; }`

### RecordRef.Generation 块代数

- 签名：`public uint Generation { get; }`
- 说明：`0` 表示空闲或未初始化。

### RecordRef.IsEmpty 是否为空引用

- 签名：`public bool IsEmpty { get; }`
- 说明：`Generation == 0`；`default(RecordRef).IsEmpty == true`。

- 序列化布局（放进指令载荷时）：`RegionIndex`(4) + `Offset`(4) + `Length`(4) + `Generation`(4) = 16 B，全部小端。
- 支持 `==` / `!=` / `Equals` / `GetHashCode` / `ToString`。

---

## §6 RecordView

> 命名空间：`Synchrotron` ｜ `public readonly unsafe struct RecordView : IEquatable<RecordView>`
> 一条记录的零拷贝视图；单块连续。

### RecordView.Pointer 载荷起点

- 签名：`public byte* Pointer { get; }`

### RecordView.Length 载荷字节数

- 签名：`public int Length { get; }`

### RecordView.Record 关联引用

- 签名：`public RecordRef Record { get; }`

### RecordView.AsSpan 只读载荷跨度

- 签名：`public ReadOnlySpan<byte> AsSpan()`

### RecordView.AsWritableSpan 可写载荷跨度

- 签名：`public Span<byte> AsWritableSpan()`
- 注意：只应对 `TryRent` 返回的视图用于填充。

- 视图直接指向共享内存，不持有生命周期信息：批次释放、记录归还、压缩或 `Dispose` 后继续使用属于调用方责任。
- 支持 `==` / `!=` / `Equals`（指针、长度与引用均相同视为相等）。

---

## §7 RecordBatch

> 命名空间：`Synchrotron` ｜ `public readonly struct RecordBatch : IEquatable<RecordBatch>`
> 批次句柄：纯本地，只在本实例内有效；`0` 表示无效。

### RecordBatch.构造函数 构造批次句柄

- 签名：`public RecordBatch(uint id)`

### RecordBatch.Id 批次编号

- 签名：`public uint Id { get; }`

### RecordBatch.IsEmpty 是否为空句柄

- 签名：`public bool IsEmpty { get; }`
- 说明：`Id == 0`。

- 支持 `==` / `!=` / `Equals`（按 `Id` 比较）。

---

## §8 ChannelRole

> 命名空间：`Synchrotron`

### ChannelRole.Creator 创建方

- 数值：`0`。
- 说明：`TryCreate` 得到；创建段；拥有自己创建的数据片。

### ChannelRole.Opener 打开方

- 数值：`1`。
- 说明：`TryOpen` 得到；映射段并认领对端位置；拥有自己创建的数据片。

---

## 常见组合用法

```csharp
using Synchrotron;

// 建段与打开（可跨进程；谁先启动都可以）
RingChannel.TryCreate("my-channel", null, out RingChannel? creator);
RingChannel.TryOpen("my-channel", null, out RingChannel? opener);

// 指令
creator!.TryWriteCommand(opcode: 1, payload: [1, 2, 3]);
opener!.TryReadCommand(out Command cmd);

// 批次租用 + 回执后整批回收
creator.TryBeginBatch(out RecordBatch batch);
creator.TryRent(batch, blob.Length, out RecordRef rec, out RecordView view);
blob.AsSpan().CopyTo(view.AsWritableSpan());

byte[] refBytes = new byte[16];
BitConverter.TryWriteBytes(refBytes.AsSpan(0), rec.RegionIndex);
BitConverter.TryWriteBytes(refBytes.AsSpan(4), rec.Offset);
BitConverter.TryWriteBytes(refBytes.AsSpan(8), rec.Length);
BitConverter.TryWriteBytes(refBytes.AsSpan(12), rec.Generation);
creator.TryWriteCommand(opcode: 10, refBytes);
// … 对端收到回执后：
creator.TryReleaseBatch(batch);

// 持久片：手动申请、无批次租用、手动归还
creator.TryAddPersistentRegion();
creator.TryRent(4096, out RecordRef persistent, out RecordView persistentView);
creator.TryReleaseRecord(persistent);
creator.TryCompact();          // 只销毁本侧完全空闲的临时片
```

更多场景（握手、单写者、回执、周期回收、等待超时、对端退出重建）见 [`../Guide/MEMORY_CONTRACT.md`](../Guide/MEMORY_CONTRACT.md) §2。

---

## 维护记录

| 版本 | 日期 | 说明 |
| --- | --- | --- |
| v5.2 | 2026-12-23 | 同步 v5 批次 Arena（`TryBeginBatch` / `TryRent` / `TryReleaseBatch` / `TryAddPersistentRegion` / `TryCompact`）与新 `SynStatus` |
| v6.0 | 2026-12-23 | 改为「类型 → 成员」条目组织（签名 / 作用 / 参数 / 返回 / 注意 / 示例），移除内部实现描述；字节布局契约与场景教程迁至 `docs/Guide/MEMORY_CONTRACT.md` |
