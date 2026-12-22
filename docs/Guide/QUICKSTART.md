# Synchrotron 使用教程（QUICKSTART）

> 面向首次使用 `Synchrotron.CSharp` 的开发者。接口细节见 [`docs/Api/API_CSharp.md`](../Api/API_CSharp.md)。
> 本例只用**公开 API**，不涉及内部实现。

---

## 1 最小示例：两个实例在同一进程里互发指令

同一进程内创建两个实例（一个创建方、一个打开方）即可验证协议，无需真的开两个进程。

```csharp
using Synchrotron;

string name = "demo." + Guid.NewGuid().ToString("N");
var options = new ChannelOptions       // 默认即可，这里显式写出来
{
    PageBytes = 4096,
    RingPageCount = 4,
    InitialRegionCount = 1,
    MaxRegionCount = 64,
};

// 创建方
if (RingChannel.TryCreate(name, options, out var creator) != SynStatus.Ok)
    throw new InvalidOperationException("创建失败");

// 打开方（认领对端位置）
if (RingChannel.TryOpen(name, options, out var opener) != SynStatus.Ok)
    throw new InvalidOperationException("打开失败");

// 现在两端 IsPeerPresent 都为 true
Console.WriteLine(creator.IsPeerPresent);   // True

// 指令：创建方从 WriteRing 发，打开方从 ReadRing 收
byte[] payload = [1, 2, 3];
creator.TryWriteCommand(creator.WriteRing, opcode: 100, payload);

if (opener.TryReadCommand(opener.ReadRing, out Command cmd) == SynStatus.Ok)
    Console.WriteLine($"opcode={cmd.Opcode}, len={cmd.Payload.Length}");

// 反向：打开方从 WriteRing 发，创建方从 ReadRing 收
opener.TryWriteCommand(opener.WriteRing, opcode: 200, payload: []);
creator.TryReadCommand(creator.ReadRing, out _);

creator.Dispose();
opener.Dispose();
```

要点：

- `WriteRing` 是本进程写入的环，`ReadRing` 是本进程读取的环；两端代码写法相同。
- `IsWriteRing(ring)` 可判断某个环是否为本进程的写方向。
- 库**不自动回包**。需要「执行完成」语义时，自己约定一个 opcode，例如对端收到后就回写一条 `opcode = Done`。

---

## 2 典型的「批量下发 + 一次性回执」

创建方一次写很多指令，最后写一条「请回执」，打开方处理完前序指令后回一条「已完成」。

```csharp
const uint OpDoWork = 1;
const uint OpRetire = 2;   // 创建方 -> 打开方：前面都做完后请回执
const uint OpDone   = 3;   // 打开方 -> 创建方：我做完了

// 创建方
for (int i = 0; i < 100; i++)
{
    var st = creator.TryWriteCommand(creator.WriteRing, OpDoWork, BitConverter.GetBytes(i));
    if (st != SynStatus.Ok) { /* 容量不足：视为设计问题，不要重试 */ break; }
}
creator.TryWriteCommand(creator.WriteRing, OpRetire, []);

// 打开方
while (opener.TryReadCommand(opener.ReadRing, out var cmd) == SynStatus.Ok)
{
    if (cmd.Opcode == OpRetire)
    {
        opener.TryWriteCommand(opener.WriteRing, OpDone, []);
        break;
    }
    // TODO: 执行 cmd
}

// 创建方等待回执（必须检查重置）
var deadline = Environment.TickCount64 + 5000;
while (Environment.TickCount64 < deadline)
{
    if (creator.IsResetPending) { creator.TrySyncEpoch(out _); break; }

    if (creator.TryReadCommand(creator.ReadRing, out var reply) == SynStatus.Ok
        && reply.Opcode == OpDone)
        break;

    Thread.SpinWait(50);
}
```

**为什么必须检查 `IsResetPending`**：段被重置后环会被清空，此时如果只等 `OpDone`，会一直等到超时。

---

## 3 记录：传一段大于单帧的数据

单帧载荷受环容量限制（默认约 16 KB - 16 B）。更大的数据用「记录」：写进数据页，把 `RecordRef` 通过指令告诉对端。

### 3.1 创建方写入

```csharp
byte[] blob = new byte[9000];       // 跨 3 页
creator.TryWriteRecord(blob, out RecordRef record);

// 把 record 的字段编码进一条指令发给对端（字段都是原始类型，可自行序列化）
byte[] refPayload = new byte[sizeof(uint) * 2 + sizeof(int) * 2 + sizeof(uint)];
BitConverter.TryWriteBytes(refPayload.AsSpan(0), record.RegionIndex);
BitConverter.TryWriteBytes(refPayload.AsSpan(4), record.PageIndex);
BitConverter.TryWriteBytes(refPayload.AsSpan(8), record.Offset);
BitConverter.TryWriteBytes(refPayload.AsSpan(12), record.Length);
BitConverter.TryWriteBytes(refPayload.AsSpan(16), record.Generation);
creator.TryWriteCommand(creator.WriteRing, opcode: 10, refPayload);
```

### 3.2 打开方读取

```csharp
if (opener.TryReadCommand(opener.ReadRing, out var cmd) == SynStatus.Ok && cmd.Opcode == 10)
{
    var s = cmd.Payload.AsSpan();
    var r = new RecordRef(
        BitConverter.ToUInt32(s[0..]),
        BitConverter.ToUInt32(s[4..]),
        BitConverter.ToInt32(s[8..]),
        BitConverter.ToInt32(s[12..]),
        BitConverter.ToUInt32(s[16..]));

    if (opener.TryGetRecord(r, out var view) == SynStatus.Ok)
    {
        // 跨页记录不能用 AsSpan()，用 ToArray()/CopyTo()
        byte[] data = view.ToArray();
        // 或零拷贝逐段访问：
        for (int i = 0; i < view.ChunkCount; i++)
        {
            var seg = view.GetChunk(i);
            // 使用 seg
        }
    }
}
```

### 3.3 回收

记录所有者用完（或确认对端读完后）释放：

```csharp
creator.TryReleaseRecord(record);   // 该区间所有记录都释放后，整段页回到空闲
```

> 库**不检测对端是否读完**。提前释放会让对端读到失效数据，这是调用方契约责任。
>
> 回收行为与身份有关：创建方的 `TryReleaseRecord` / `TryFreePages` 会清除页表项，区间恰好位于分配水位线顶端时还回退 `pageNext`，同一位置可再次分配；打开方**不能写页表**，它的 `TryReleaseRecord` 只移除本地登记（不再向该区间写记录），页表项仍归它所有，直到由调用方协议发 `<FreeReq>` 请创建方代办回收（API §4.7）。

---

## 4 打开方如何取得自己的数据页

库只允许**创建方**分配页。打开方需要写记录时，流程由调用方约定：

```text
打开方 -> 创建方：<AllocReq>  载荷 = (uint count)
创建方：TryGrantPages(count, Data, PageOwner.Opener, out region, out first)
创建方 -> 打开方：<AllocGrant> 载荷 = (uint regionIndex, uint firstPage, uint count)
打开方：TryRegisterOwnPages(regionIndex, firstPage, count)
打开方：之后即可 TryWriteRecord(...)
```

`AllocReq` / `AllocGrant` 的 opcode 与载荷编码都由**调用方定义**，库不内置。

授予的区间应当**长期复用**：`TryWriteRecord` 会在同一区间内继续追加记录，不必每写一条就重新申请。需要归还时由打开方发 `<FreeReq>`（载荷 = `regionIndex/firstPage/count`），创建方调 `TryFreePages` 代清页表项并回 `<FreeAck>`，打开方再 `TryUnregisterOwnPages` 放弃本地登记（`TryReleaseRecord` 在存活数归零时会自动放手）。

---

## 5 对端退出与重建

```csharp
// 周期性调用（例如每帧一次）
creator.TryPollPeer(out bool peerExited);
if (peerExited)
{
    // 创建方：重置已完成，PeerPid 已归零，可等待新对端打开
    // 打开方：创建方已消失，应 Dispose 并重建
}
```

重置后两端都要重新同步：

```csharp
if (segment.IsResetPending)
    segment.TrySyncEpoch(out bool reset);
```

---

## 6 扩容

```csharp
// 创建方加一片
creator.TryAddMemoryRegion();

// 打开方轮询发现并打开
opener.TryOpenPendingRegions();

// 之后创建方的 TryGrantPages 会自动在片间寻找空间
```

创建方在对端确认新片已映射前不应写入该片；判据是主片头页的 `peerRegionCount`（`ChannelHeader.PeerRegionCount`，可通过 `Snapshot()` 读取）。

---

## 7 参数选择建议

| 场景 | 建议 |
| --- | --- |
| 指令小、数量多 | 减小 `PageBytes`（如 1024），或增大 `RingPageCount` |
| 大块数据多 | 增大 `PageBytes`（如 16384） |
| 长期运行、数据累积 | 增大 `InitialRegionCount`，或按需 `TryAddMemoryRegion` |
| 两端处理速度相近 | 单环足够，不需要回执 |

默认参数：`PageBytes = 4096`、`RingPageCount = 4`（每环约 16 KB）、`InitialRegionCount = 1`（片约 224 KB，数据池 192 KB）。
