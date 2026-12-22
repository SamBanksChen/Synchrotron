# Synchrotron C# 接口（API — C#）

> 文档版本：v3.2（2026-12-14）。
> 定位：**接口文档（使用者看）**，只记录**已实现**的类型与成员：怎么调、参数含义、返回值、坑。
> 覆盖范围：`Synchrotron.CSharp` 托管库的全部公开类型。C ABI 形态尚未导出。

---

## 1 能力边界

| 能做 | 不能做 |
| --- | --- |
| 创建 / 打开命名共享内存段（多片） | 跨片分配（单次分配只在片内连续） |
| 两个环页上的变长指令收发 | 库内置请求-响应配对、屏障、等待循环 |
| 创建方按需分配连续页，可跨片 | 打开方自行分配页（需向创建方申请） |
| 记录写入 / 零拷贝读取 / 跨页拷贝 / 释放 | 页内空洞复用（只支持栈式回收） |
| 对端退出检测，创建方重置整段 | 运行时缩容（只提供加片，不提供公开的解映射 API） |

一句话：**库负责「把字节安全地放进环、安全地取出环」和「页的分配与归属」；什么时候等待、怎么配对，由调用方用 opcode 自行约定。**

---

## 2 概念与布局

### 2.1 三层结构

```text
段（一个名字）
├─ 片 0（主片，名字 = name）
│   ├─ 头页 512 B（64 B 静态字段 + 448 B 页表）
│   └─ 页 0 … 页 55
├─ 片 1（name.1）
└─ 片 2（name.2）…
```

- 每片固定 **56 页**，页大小由 `ChannelOptions.PageBytes` 决定（默认 4096）。
- 片字节数 = `512 + 56 × PageBytes`；页表项偏移 = `64 + i × 8`。
- 页无页头；页起点按 64 字节对齐。

**头页 64 B 静态区字段**（页表从偏移 64 起，56 项 × 8 B）：

| 偏移 | 大小 | 字段 | 说明 |
| ---: | ---: | --- | --- |
| 0 | 4 | `magic` | `0x434E5953`（ASCII `SYNC` 小端） |
| 4 | 2 | `versionMajor` | `1` |
| 6 | 2 | `versionMinor` | `0` |
| 8 | 4 | `headerBytes` | `512` |
| 12 | 4 | `chunkBytes` | `512 + 56 × pageBytes` |
| 16 | 4 | `chunkIndex` | 本片序号 |
| 20 | 4 | `chunkCount` | 已创建片数（仅主片有效） |
| 24 | 4 | `peerChunkCount` | 对端已映射片数（仅主片有效） |
| 28 | 4 | `pageBytes` | 单页字节容量 |
| 32 | 4 | `pageHeaderOffset` | 页表偏移，固定 `64` |
| 36 | 4 | `pageCount` | 每片页数，固定 `56` |
| 40 | 4 | `pageNext` | bump 分配指针（仅创建方写） |
| 44 | 4 | `creatorPid` | 创建方 PID |
| 48 | 4 | `peerPid` | 已认领的对端 PID，`0` 表示尚无 |
| 52 | 4 | `state` | `ChannelState` |
| 56 | 4 | `epoch` | 重置代数 |

C# 侧通过 `ChannelHeader` 读取，对应的属性名为 `RegionBytes` / `RegionIndex` / `RegionCount` / `PeerRegionCount`。

### 2.2 页的类型

| `PageKind` | 含义 |
| --- | --- |
| `Free` | 空闲 |
| `Data` | 数据页，承载记录 |
| `Ring` | 环的首段，占连续 k 页，开头 128 B 是读写指针 |
| `RingTail` | 环的后续页 |

### 2.3 主片固定布局

主片创建时会自动建立两个方向相反的环：

| 环 | 页区间 | 归属（写方） |
| --- | --- | --- |
| 第一个环 | `[0, k)` | 创建方写、打开方读 |
| 第二个环 | `[k, 2k)` | 打开方写、创建方读 |

`RingChannel` 不暴露环的编号，而是按本进程的方向给出：`WriteRing` 是本进程写入的环，`ReadRing` 是本进程读取的环。创建方的 `WriteRing` 是第一个环，打开方的 `WriteRing` 是第二个环。

`k = ChannelOptions.RingPageCount`（默认 4）。数据页从页 `2k` 开始分配。

环开头 128 B 为指针区：偏移 0 是写指针（8 B），偏移 64 是读指针（8 B），偏移 128 起是环形缓冲。

**环与「请求/响应」无关**：库层是两个对称的匿名环，「谁写」由页归属决定（见 §4.3）。

### 2.4 帧格式（变长）

| 偏移 | 大小 | 字段 |
| ---: | ---: | --- |
| 0 | 4 | `payloadLength` |
| 4 | 4 | `opcode` |
| 8 | `payloadLength` | 载荷字节 |
| … | 对齐到 8 | 填充 |

整帧 = `align8(8 + payloadLength)`。环尾放不下整帧时写一个 8 字节跳过标记（`SkipOpcode`），读方自动跳过。

**`SkipOpcode`（`0xFFFFFFFE`）是库唯一保留的 opcode**，调用方不得使用；其余 opcode 全部由调用方定义。

---

## 3 公开类型一览

| 类型 | 命名空间 | 作用 |
| --- | --- | --- |
| `RingChannel` | `Synchrotron` | 通道对象：创建、打开、握手、指令收发、页分配、记录、重置 |
| `ChannelOptions` | `Synchrotron` | 创建参数 |
| `ChannelHeader` | `Synchrotron` | 头页静态区快照 |
| `Ring` | `Synchrotron` | 一个环的引用（片号 + 首项页 + 容量） |
| `Command` | `Synchrotron` | 一条已读出的指令 |
| `RecordRef` | `Synchrotron` | 一条记录的位置与代数 |
| `RecordView` | `Synchrotron` | 记录的非托管视图（支持跨页） |
| `PageInfo` | `Synchrotron` | 页表项（8 字节） |
| `MemoryLayout` | `Synchrotron` | 布局常量与尺寸计算 |
| `CommandFormat` | `Synchrotron` | 帧格式常量 |
| `SynStatus` / `ChannelState` / `ChannelRole` | `Synchrotron` | 返回码 / 段状态 / 本进程角色 |
| `PageOwner` / `PageKind` | `Synchrotron` | 页归属 / 页用途 |
| `SharedMemory` | `Synchrotron` | 底层命名共享内存封装（一般不用） |

---

## 4 `RingChannel`

一段共享内存通道的本地视图。**非线程安全**：同一实例不应被多线程并发使用。

### 4.1 创建：`TryCreate`

`public static SynStatus TryCreate(string name, ChannelOptions? options, out RingChannel? segment)`

- 创建主片及 `options.InitialRegionCount` 片，建立两个环，写头页。
- `name` 为空/全空白 → `InvalidArgument`；`options.IsValid == false` → `InvalidArgument`。
- 同名段已存在或系统拒绝 → `BadState`。
- 参数先归一律化，头页存归一化后的值（`PageBytes` 向上对齐 64）。
- 不抛异常，失败只通过返回值表达。

### 4.2 打开：`TryOpen`

`public static SynStatus TryOpen(string name, ChannelOptions? expectedOptions, out RingChannel? segment)`

- 打开主片与已创建的所有片，并**认领对端位置**（握手）。
- `expectedOptions` 非 null 时要求其 `PageBytes`（归一化后）与头页一致，否则 `InvalidArgument`。
- 段不存在 → `NotFound`；魔数不符 / 长度不足 → `BadMagic`；主版本不符 → `BadVersion`；主片状态非 `Ready` → `BadState`。
- **有副作用**：成功即把主片 `peerPid` 从 0 改成当前进程 PID。一段只能被成功打开一次，第二次返回 `BadState`。

### 4.3 只读属性

| 成员 | 类型 | 含义 |
| --- | --- | --- |
| `Role` | `ChannelRole` | 本实例由创建还是打开得到 |
| `Options` | `ChannelOptions` | 本机参数 |
| `Alive` | `bool` | 映射是否有效 |
| `MemoryRegionCount` | `int` | 当前已映射的片数 |
| `PageBytes` | `int` | 单页字节容量 |
| `CreatorPid` / `PeerPid` | `uint` | 创建者 / 已认领对端的 PID（`PeerPid == 0` 表示尚无对端） |
| `IsPeerPresent` | `bool` | `PeerPid != 0` |
| `State` / `Epoch` | `ChannelState` / `uint` | 段状态 / 重置代数 |
| `LocalEpoch` / `IsResetPending` | `uint` / `bool` | 本地已同步的代数 / 是否需要 `TrySyncEpoch` |
| `WriteRing` / `ReadRing` | `Ring` | 本进程写入 / 读取的环 |

除 `Role`/`Options`/`PageBytes` 外，属性都是**每次实时读共享内存**。

### 4.4 环判定与容量

| 方法 | 说明 |
| --- | --- |
| `bool IsWriteRing(in Ring ring)` | 本进程是否为该环的写方 |
| `int Capacity(in Ring ring)` | 环缓冲容量 = `k × PageBytes - 128` |
| `int MaxPayloadBytes(in Ring ring)` | 单帧载荷上限 = `容量 - 8 - 8` |
| `int FreeBytes(in Ring ring)` | 环内剩余可写字节 |
| `int PendingBytes(in Ring ring)` | 尚未被读走的字节 |

### 4.5 写指令：`TryWriteCommand`

`public SynStatus TryWriteCommand(in Ring ring, uint opcode, ReadOnlySpan<byte> payload)`

| 返回值 | 条件 |
| --- | --- |
| `Ok` | 已发布 |
| `Full` | 环内剩余空间装不下整帧（含跳圈所需空间） |
| `PayloadTooLarge` | 载荷超过 `MaxPayloadBytes` |
| `InvalidArgument` | 不是本进程的写方向；或 `opcode == SkipOpcode` |
| `Reset` | 段已被重置，需先 `TrySyncEpoch` |
| `BadState` | 段已释放 |
| `NoRegion` | 环所在片未映射（正常不会发生） |

**`Full` 是设计错误信号，不是「稍后重试」**：它只意味着对端跟不上或已卡死，或容量规划不足。

载荷**原样拷贝**，返回后可立即复用缓冲区。写入即发布，无需二次通知。

### 4.6 读指令

| 方法 | 说明 |
| --- | --- |
| `TryPeekCommand(ring, out uint opcode, out int payloadLength)` | 预览下一条，不推进读指针 |
| `TryReadCommand(ring, out Command command)` | 读出下一条并推进；载荷为独立副本 |
| `TryReadCommand(ring, Span<byte> destination, out uint opcode, out int payloadLength)` | 零分配变体；缓冲区不足返回 `PayloadTooLarge` 且**不推进** |

返回 `Ok` / `Empty` / `PayloadTooLarge` / `Reset` / `BadState`。读到跳过标记时自动跳过。

### 4.7 页分配

| 方法 | 谁可调用 | 说明 |
| --- | --- | --- |
| `TryGrantPages(int count, PageKind kind, PageOwner owner, out uint regionIndex, out uint firstPage)` | **仅创建方** | 分配连续 `count` 页并写入页表项（用途、归属、连续页数）；自动跨片寻找空间；打开方调用返回 `InvalidArgument` |
| `TryFreePages(uint regionIndex, uint firstPage, int count)` | **仅创建方** | 回收**整段**连续页：清除页表项；可代打开方回收；`count` 必须等于分配或授予时的页数；打开方调用返回 `InvalidArgument` |
| `TryRegisterOwnPages(uint regionIndex, uint firstPage, int count)` | 授予页的属主（通常是打开方） | **纯本地登记**：校验页表项已标记为本进程所有且 `count` 等于首项记录的连续页数，再把区间加入本地列表，供 `TryWriteRecord` 使用；不写共享内存 |
| `TryUnregisterOwnPages(uint regionIndex, uint firstPage)` | 已登记的属主（通常是打开方） | **纯本地移除登记**：不写共享内存；未登记返回 `InvalidArgument` |
| `TryGetPageInfo(uint regionIndex, uint pageIndex, out PageOwner owner, out PageKind kind, out int spanPages)` | 双方只读 | 查询某页归属、用途与首段页数 |

返回：`Ok` / `NoPage` / `InvalidArgument` / `NoRegion` / `Reset` / `BadState`。

**页表的写者**：整张页表只有一个写者——创建方。分配（`TryGrantPages`）、回收（`TryFreePages`）与重置全部由创建方完成，`pageNext` 也只有创建方写。打开方对页表**只读**，因此共享内存里不需要分配器，也不需要页表项级的原子协调。

**打开方要释放页**：打开方不能写页表，释放必须由调用方协议请创建方代办：

```text
打开方 -> 创建方：<FreeReq>   载荷 = (uint regionIndex, uint firstPage, uint count)
创建方：TryFreePages(regionIndex, firstPage, count)   // 校验 count 等于授予页数后清页表项
创建方 -> 打开方：<FreeAck>
打开方：TryUnregisterOwnPages(regionIndex, firstPage)  // 放弃本地登记
```

`FreeReq` / `FreeAck` 的 opcode 与载荷编码由调用方定义，库不内置。打开方的 `TryReleaseRecord` 在区间存活数归零时会**自动放手**（等价于 `TryUnregisterOwnPages`），但不会写页表；页表项仍归 `Opener`，直到创建方代办回收。

**打开方登记页的前提**：创建方先 `TryGrantPages(..., PageOwner.Opener, ...)`，页表项已是 `owner = Opener`；打开方收到授予信息后再 `TryRegisterOwnPages`，且 `count` 必须与授予页数一致。未登记就调用 `TryWriteRecord` 返回 `NoPage`。

**栈式回收与角色差异**：

| 调用方 | 结果 |
| --- | --- |
| 创建方，且该段恰好是分配水位线顶端 | 清除页表项并回退 `pageNext`，空间可再次分配 |
| 创建方，回收中间段 | 只标记 `Free`，`pageNext` 不回退，该空间不会被后续 bump 分配复用 |
| 打开方 | 不能回收，只能放手（`TryUnregisterOwnPages` 或 `TryReleaseRecord` 自动）；页表项仍归属自己，直到创建方代办回收 |

所以创建方回收时应尽量与分配顺序相反（LIFO）。打开方仍建议一次申请足够的页并长期复用：每次「申请—放手」都要多一轮 `<FreeReq>` 往返。

### 4.8 记录

| 方法 | 说明 |
| --- | --- |
| `TryWriteRecord(ReadOnlySpan<byte> data, out RecordRef record)` | 写入一条记录，自动使用本进程拥有的页 |
| `TryGetRecord(in RecordRef record, out RecordView view)` | 取零拷贝视图 |
| `TryCopyRecord(in RecordRef record, Span<byte> destination)` | 拷贝到调用方缓冲区 |
| `TryCopyRecord(in RecordRef record, out byte[] payload)` | 拷贝成新数组 |
| `TryReleaseRecord(in RecordRef record)` | 释放记录；所属区间存活数归零时按角色处理（见下） |

`TryWriteRecord` 的分配策略：

1. 先在本进程已有页区间中找能放下的位置；
2. 找不到时，**创建方**自动 `TryGrantPages`；**打开方**必须有已登记的页，否则返回 `NoPage`；
3. 记录可跨同一区间的连续页。

返回值：`Ok` / `NoPage` / `InvalidArgument`（数据为空）/ `Reset` / `BadState` / `NoRegion`。

`TryGetRecord` 返回 `BadState` 表示首页代数不匹配（已回收）。

`TryReleaseRecord` 在所属区间存活数归零时按角色分叉：

- **创建方**：返回 `TryFreePages` 的结果，整段页表项被清除；该段在栈顶时回退 `pageNext`。释放后对端 `TryGetRecord` 返回 `BadState`。
- **打开方**：只移除本地登记（等价于 `TryUnregisterOwnPages`），返回 `Ok`，**不写共享页表**。记录的页表项仍然有效，对端仍可读；真正回收由调用方协议发 `<FreeReq>` 请创建方代办（§4.7）。

打开方若忘记放手也不会写坏数据：`TryWriteRecord` 使用区间前会校验首项仍归属本进程，不符则丢弃该登记。

### 4.9 对端监控与重置

| 方法 | 说明 |
| --- | --- |
| `TryPollPeer(out bool peerExited)` | 单次探测对端是否退出，不阻塞 |
| `TrySyncEpoch(out bool reset)` | 把本地状态同步到当前重置代数 |
| `TryAddMemoryRegion()` | 创建方新增一片并发布 |
| `TryOpenPendingRegions()` | 打开方发现并映射创建方新增的片 |

- 创建方检测到打开方退出后**执行重置**：所有片页表清空、`pageNext = 0`、环指针清零、`epoch + 1`、`peerPid = 0`、重建两个环、回到 `Ready`。
- 打开方无权重置，只报告 `peerExited = true`。
- 无法判断时（如权限不足）不视为退出。
- **等待循环中必须周期性检查 `IsResetPending`**，否则重置后会永远等不到回执。
- 扩容后创建方不应在对端确认前写入新片；判据是主片 `peerRegionCount`（`ChannelHeader.PeerRegionCount`）。

### 4.10 快照

`public ChannelHeader Snapshot()`：读取主片头页 512 字节的一致性副本，含 `RegionCount`、`RegionIndex`、`PageBytes`、`PageNext`、`PeerRegionCount`、`Epoch` 等。

---

## 5 `ChannelOptions`

| 属性 | 默认 | 约束 |
| --- | ---: | --- |
| `PageBytes` | 4096 | ≥ 512；归一化时向上对齐 64；≤ `MemoryLayout.MaxPageBytes` |
| `RingPageCount` | 4 | ≥ 1；`2 × RingPageCount < 56`（至少留 1 页数据） |
| `InitialRegionCount` | 1 | ≥ 1 且 ≤ `MaxRegionCount` |
| `MaxRegionCount` | 64 | ≥ 1 |

`IsValid` 只检查取值范围；`Normalize()` 返回对齐后的新实例。

**默认配置尺寸**：片 = `512 + 56 × 4096 ≈ 224.5 KB`；每环 = `4 × 4096 - 128 = 16256 B ≈ 16 KB`；主片数据池 = `56 - 8 = 48 页 = 192 KB`。

---

## 6 状态码

| 状态码 | 触发 | 调用方处置 |
| --- | --- | --- |
| `Ok` | 成功 | — |
| `Empty` | 读侧无待读指令 | 退避重试 |
| `Full` | 环内空间不足 | **视为设计错误**：检查容量或对端状态 |
| `PayloadTooLarge` | 载荷超上限，或目标缓冲区不足 | 拆分消息或增大容量 |
| `NoPage` | 本进程无可用页 | 创建方加片；打开方请求创建方分配 |
| `NoRegion` | 引用的片本进程尚未映射 | 先 `TryOpenPendingRegions` |
| `Reset` | 段已重置，尚未 `TrySyncEpoch` | 先 `TrySyncEpoch` |
| `InvalidArgument` | 名字为空、参数非法、越权操作（如打开方分配或回收页） | 修正调用 |
| `BadState` | 段已释放、状态非 `Ready`、代数不匹配 | 放弃或重建 |
| `NotFound` / `BadMagic` / `BadVersion` | 打开失败 | 先建段 / 升级调用方 |
| `PeerGone` | 保留取值，**不作为返回值** | 对端退出看 `TryPollPeer` 的 `out bool` |
| `NoContiguousPages` | 保留取值，当前分配模型不返回 | — |

---

## 7 `PageInfo`

一个页表项，固定 8 字节。通过 `TryGetPageInfo` 间接读取，或直接映射共享内存时可自行解释。

| 成员 | 类型 | 含义 |
| --- | --- | --- |
| `GenerationOffset` | `const int = 4` | `generation` 字段在项内的字节偏移 |
| `Kind` | `PageKind` | 页用途 |
| `Owner` | `PageOwner` | 页归属方 |
| `Flags` | `ushort` | 首段记录的连续页数（`Data`/`Ring` 的首项有效） |
| `Generation` | `uint` | 数据页占用代数；0 表示从未占用 |
| `IsFree` | `bool` | 是否空闲 |
| `IsHead` | `bool` | 是否可作为一次分配的起点（`Data` 或 `Ring`） |

页表布局：`kind`(1) + `owner`(1) + `flags`(2) + `generation`(4)。

---

## 8 `RecordView`

| 成员 | 说明 |
| --- | --- |
| `Length` / `FirstPage` / `FirstOffset` / `Generation` / `PageBytes` | 记录位置信息 |
| `Alive` | 实时读首页代数；属主释放后为 `false` |
| `IsContiguous` / `ChunkCount` | 是否单页 / 跨越的页数 |
| `TryGetChunk(int index, out byte* pointer, out int length)` | 取第 index 段 |
| `GetChunk(int index)` | 取第 index 段的 `ReadOnlySpan<byte>` |
| `AsSpan()` | 整条记录的 `Span<byte>`；**跨页时抛 `InvalidOperationException`** |
| `CopyTo(Span<byte>)` / `ToArray()` | 跨页安全拷贝；记录已释放时抛 `ObjectDisposedException` |

---

## 9 常见坑

1. **把 `Full` 当背压**：本库的 `Full` 只表示设计有问题，不要写成「重试直到成功」。
2. **打开方自己分配页**：`TryGrantPages` 只有创建方能调；打开方要页得先向创建方申请，再 `TryRegisterOwnPages`。
3. **等待回执不检查重置**：段被重置后环被清空，等待方必须看 `IsResetPending`。
4. **释放顺序**：栈式回收要求创建方尽量 LIFO；回收中间段会留下永久空洞。打开方不能回收页（页表只有一个写者），只能放手，回收须由调用方协议请创建方代办。
5. **记录跨页时用 `AsSpan()`**：会抛异常，应改用 `CopyTo`/`ToArray`/`GetChunk`。
6. **视图生命周期**：视图持有裸指针；段 `Dispose` 后不要再用视图。
7. **同一实例多线程**：`RingChannel` 非线程安全，每个实例只在一个线程用。
