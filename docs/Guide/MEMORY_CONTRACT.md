# Synchrotron 共享内存契约与使用场景（Guide）

> 文档版本：v5.3（2026-12-23）
> 定位：**跨进程 / 跨语言按同一字节布局解释共享内存的契约**，以及常见场景的详细用法。
> 只记录不读本文件就无法正确使用的内容。C# 接口见 [`../Api/API_CSharp.md`](../Api/API_CSharp.md)，首次上手见 [`QUICKSTART.md`](QUICKSTART.md)。

---

## §1 字节布局契约

两侧（不同进程 / 不同语言）必须按同一布局解释共享内存。只使用 C# 公开 API 时可跳过本节；读到 `RecordRef` 原始字节、等待进程读写原始内存、或将来接入 C ABI 时以本节为准。

### 1.1 段与片

一个「段」（一个逻辑名字）由若干「片」（Windows 命名共享内存对象）组成：

```text
段（name）
├─ 片 0（主片，名字 = name）        头页 512 B + 环 0 + 环 1 + 可选创建方数据区
├─ 片 1（name.1）                   头页 512 B + 数据区
└─ 片 2（name.2）…
```

| 项 | 约定 |
| --- | --- |
| 片命名 | 主片 = `name`（片号 0）；数据片 = `name.{片号}`，片号从 `1` 起单调递增，**不复用** |
| 片大小 | 主片 = `512 + 2 × (128 + RingBytes) + MainDataBytes`；数据片 = `RegionBytes` |
| 数据区 | 数据片起点为 `512`；主片起点为 `512 + 2 × (128 + RingBytes)` |
| 属主 | 每个数据片只有一个属主（创建该片的进程）：0 = 创建方，1 = 打开方；属主只写自己的片，对端的片只读 |

### 1.2 头页（512 B）

头页字段（所有整数小端；`magic` 为 0 表示尚未就绪）：

| 偏移 | 大小 | 字段 | 说明 |
| ---: | ---: | --- | --- |
| 0 | 4 | `magic` | `0x434E5953`（ASCII `SYNC` 小端） |
| 4 | 2 | `versionMajor` | `1` |
| 6 | 2 | `versionMinor` | `0` |
| 8 | 4 | `headerBytes` | `512` |
| 12 | 4 | `regionBytes` | 本片总字节数（主片为主片大小，数据片为 `RegionBytes`） |
| 16 | 4 | `regionIndex` | 本片片号；主片固定 `0` |
| 20 | 4 | `owner` | 本片属主；`0` = 创建方，`1` = 打开方 |
| 24 | 4 | `nextRegionIndex` | 下一个数据片号（仅主片有效） |
| 28 | 4 | `openerPid` | 已认领的打开方 PID，`0` 表示尚无（仅主片有效） |
| 32 | 4 | `ringBytes` | 单个环的缓冲字节数（仅主片有效） |
| 36 | 4 | `ring0Offset` | 环 0 相对片基址的偏移，固定 `512`（仅主片有效） |
| 40 | 4 | `ring1Offset` | 环 1 相对片基址的偏移，`512 + 128 + ringBytes`（仅主片有效） |
| 44 | 4 | `dataOffset` | 数据区相对片基址的偏移 |
| 48 | 8 | `maxTotalBytes` | 数据片总字节上限，`0` 不限（仅主片有效，初始化后不变） |
| 56 | 4 | `dataRegionBytes` | 数据片总字节数（仅主片有效） |
| 64 | 8 | `allocatedBytes` | 当前已创建数据片总字节数（仅主片有效） |

- 头页 512 B，偏移 `72` 起保留。
- 数据片头页只使用本片字段（`magic` / 版本 / `headerBytes` / `regionBytes` / `regionIndex` / `owner` / `dataOffset`），其余为 0。

### 1.3 数据区与块

一条记录 = 一个块。

| 偏移（相对块起点） | 大小 | 字段 | 说明 |
| ---: | ---: | --- | --- |
| 0 | 4 | `size` | 载荷字节数（`uint`） |
| 4 | 4 | `generation` | 块代数（`uint`）；`0` 表示空闲，非 `0` 表示占用 |

- 块起点相对片基址 **16 字节对齐**；块占用 `align16(8 + length)` 字节。
- 载荷从块起点 `+ 8` 开始，长度 `length`。
- 单条记录不跨片。单块最大载荷：数据片为 `RegionBytes - 512 - 8`（默认 `261624`）；主片数据区为 `MainDataBytes - 8`（`MainDataBytes == 0` 时无数据区）。

### 1.4 环与帧

主片固定包含两个方向相反、结构相同的环：

| 环 | 位置 | 写方 | 读方 |
| --- | --- | --- | --- |
| 环 0 | `[512, 512 + 128 + RingBytes)` | 创建方 | 打开方 |
| 环 1 | `[512 + 128 + RingBytes, 512 + 2 × (128 + RingBytes))` | 打开方 | 创建方 |

每个环开头 128 B 为指针区，随后是 `RingBytes` 字节的环形缓冲：

| 环内偏移 | 大小 | 字段 |
| ---: | ---: | --- |
| 0 | 8 | 写指针（`ulong`，单调递增，不取模） |
| 64 | 8 | 读指针（`ulong`） |
| 128 | `RingBytes` | 环形缓冲 |

帧格式（变长）：

| 偏移 | 大小 | 字段 |
| ---: | ---: | --- |
| 0 | 4 | `payloadLength` |
| 4 | 4 | `opcode` |
| 8 | `payloadLength` | 载荷字节 |
| … | 对齐到 8 | 填充 |

- 整帧 = `align8(8 + payloadLength)`。
- 环尾放不下整帧时写跳过标记：在该位置写 8 B（前 4 B 为环尾剩余字节数，后 4 B 为 `SkipOpcode`），该段剩余空间视为已消费，下一帧从环起点开始；读方自动跳过。
- **`SkipOpcode`（`0xFFFFFFFE`）是库唯一保留的 opcode**，调用方不得使用；其余 opcode 全部由调用方定义。
- 单帧最大载荷 = `RingBytes - 8 - 8`（默认 `16368`）。

### 1.5 常量汇总

| 名称 | 值 |
| --- | ---: |
| `Magic` | `0x434E5953` |
| `VersionMajor` / `VersionMinor` | `1` / `0` |
| `HeaderBytes` | `512` |
| `BlockHeaderBytes` | `8` |
| `BlockAlignment` | `16` |
| `RingControlBytes` | `128` |
| `FrameHeaderBytes` / `FrameAlignment` | `8` / `8` |
| `SkipOpcode` | `0xFFFFFFFE` |
| 对齐粒度（选项归一化） | `64` |

---

## §2 场景教程

### 2.1 握手：谁先启动、谁认领

- 创建方调用 `TryCreate`，打开方调用 `TryOpen`。谁先启动都可以：打开方在段不存在时得到 `NotFound`，轮询重试即可。
- 一段只能被成功打开一次；第二次 `TryOpen` 返回 `BadState`。
- 创建方用 `OpenerPid != 0` 判断打开方已认领（库没有 `IsPeerPresent`）；打开方 `TryOpen` 成功即对端（创建方）已在。
- 写入不要求对端已认领：创建方可以先写指令，打开方稍后打开再读仍能收到。

```csharp
// 创建方等待打开方
var deadline = Environment.TickCount64 + 10000;
while (creator.OpenerPid == 0)
{
    if (Environment.TickCount64 > deadline) throw new TimeoutException();
    Thread.SpinWait(50);
}
```

### 2.2 单写者单读者

- 每个环只有一个写者、一个读者；写者只写自己的写环，读者只读自己的读环。
- 公开 API 不暴露环对象：`TryWriteCommand` 总写本进程写环，`TryPeekCommand` / `TryReadCommand` 总读本进程读环。
- 创建方写环 0、读环 1；打开方写环 1、读环 0。**不要**让多个进程同时写同一方向，也不要自己读自己写的环。

### 2.3 请求-响应与回执（批次）

库不解析 opcode、不内置请求-响应配对。回执由调用方约定 opcode：

```csharp
// 写方
creator.TryBeginBatch(out RecordBatch batch);
creator.TryRent(batch, blob.Length, out RecordRef rec, out RecordView view);
blob.AsSpan().CopyTo(view.AsWritableSpan());
// 把 rec 的 16 字节布局（RegionIndex/Offset/Length/Generation）放进载荷发出
creator.TryWriteCommand(OpWork, refPayload);
creator.TryWriteCommand(OpRetire, ReadOnlySpan<byte>.Empty);
// … 轮询读到 OpDone 后：
creator.TryReleaseBatch(batch);          // 整批回收；之后旧 rec / view 不得再用

// 读方
while (opener.TryReadCommand(out Command cmd) == SynStatus.Ok)
{
    if (cmd.Opcode == OpRetire) { opener.TryWriteCommand(OpDone, ReadOnlySpan<byte>.Empty); break; }
    if (cmd.Opcode == OpWork)
    {
        RecordRef r = DecodeRecordRef(cmd.Payload);   // 16 B 小端
        if (opener.TryGetRecord(r, out RecordView v) == SynStatus.Ok)
            Consume(v.AsSpan());
    }
}
```

要点：

- `TryRent(batch, ...)` 只在**临时片**中分配；默认 `AutoGrow == false`，没有洞时返回 `NoPage`。需要自动加片请创建时设置 `AutoGrow = true`。
- 批次内新建的临时片在 `TryReleaseBatch` 后**只记录不销毁**：片保留复用，需要归还系统时再 `TryCompact()`。
- `TryReleaseBatch` 幂等，重复调用返回 `Ok`。
- 读方（只读一侧）不需要任何回收逻辑。

### 2.4 单向推送（无回执）

对端只读不写、没有回执时：

- 写方按自建周期（帧数 / 时间 / 业务轮次）在周期边界调用 `TryReleaseBatch`，回收上一周期；
- 跨周期要保留的数据用持久片（§2.5）并手动归还。

### 2.5 持久片：长期数据

- `TryAddPersistentRegion()` 手动申请一片持久数据片；不受 `AutoGrow` 影响，但受 `MaxTotalBytes` 约束。
- 持久片内的块**不参与批次回收**，必须用无批次 `TryRent(int, ...)` 租用并逐块 `TryReleaseRecord` 归还。
- 持久片**永不被 `TryCompact` 销毁**；`TryRent(batch, ...)` 不会从持久片分配。
- 打开方同样可以申请持久片；这是打开方取得数据片空间的主要方式（`TryOpen` 得到的 `AutoGrow` 恒为 `false`）。

### 2.6 压缩与容量

- `TryReleaseBatch` / `TryReleaseRecord` 只把空间还回本侧、片保留复用。
- `TryCompact()` 销毁本侧**完全空闲**的临时数据片并扣减 `AllocatedBytes`；主片与持久片不参与；销毁的片号不复用；不处理对端片的映射。
- `MaxTotalBytes`（`0` 不限）是数据片总字节上限，初始化后不变；加片超过上限返回 `Full` 且不加片。
- 压缩后可重新加片；`AutoGrow = true` 的创建方在下次无洞时自动加临时片。

### 2.7 等待与超时

- 库不提供等待循环；轮询与超时由调用方实现。
- 读环无指令时 `TryReadCommand` / `TryPeekCommand` 返回 `Empty`，退避（`SpinWait` / 短延时）后重试。
- `Full` **不是背压信号**：环内空间不足或加片触顶都说明设计有问题或容量规划不足，不要写成「重试直到成功」。

### 2.8 对端退出与重建

- 库**不检测对端退出**，也**不提供段内重置 / 代数同步**。
- 对端退出后，调用方自行 `Dispose` 现有实例并重建：重新 `TryCreate` / `TryOpen`。
- 同名重建前必须释放所有旧映射句柄，否则 `TryCreate` 返回 `BadState`（必要时换一个段名）。

### 2.9 跨语言（C ABI）注意

- 仅 Windows x64，使用命名共享内存；字节序为小端。
- `RecordRef` 在指令载荷中的序列化布局固定为 16 B：`RegionIndex`(4) + `Offset`(4) + `Length`(4) + `Generation`(4)，全部小端。
- opcode 由双方约定，`SkipOpcode`（`0xFFFFFFFE`）保留。
- 布局常量以 §1.5 为准；C 头文件在 `include/synchrotron.h` 独立定义这些常量与结构体。
- C 结构体与托管类型同布局、边界零转换：`syn_record_ref` 16 B、`syn_record_view` 32 B
  （`pointer`(8) + `record`(16) + `length`(4) + 4 B 填充）、`syn_options` 24 B。
- C 侧调用导出函数；句柄是不透明 `void*`，不要解引用。完整示例见 `samples/CInterop/`。

---

## 维护记录

| 版本 | 日期 | 说明 |
| --- | --- | --- |
| v5.3 | 2026-12-23 | 从 `API_CSharp.md` 迁出字节布局契约，并补充单写者、回执、持久片、压缩、等待超时、对端退出重建等场景教程 |
