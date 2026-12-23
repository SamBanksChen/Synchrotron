# Synchrotron 使用教程（QUICKSTART）

> 面向首次使用 `Synchrotron.CSharp` 的开发者。接口细节见 [`docs/Api/API_CSharp.md`](../Api/API_CSharp.md)；字节布局契约与场景教程（握手、单写者、回执、超时、退出重建）见 [`MEMORY_CONTRACT.md`](MEMORY_CONTRACT.md)。
> 本例只用**公开 API**，不涉及内部实现。

---

## 1 最小示例：两个实例在同一进程里互发指令

同一进程内创建两个实例（一个创建方、一个打开方）即可验证协议，无需真的开两个进程。

```csharp
using Synchrotron;

string name = "demo." + Guid.NewGuid().ToString("N");
var options = new ChannelOptions       // 默认即可，这里显式写出来
{
    RingBytes = 16384,
    RegionBytes = 262144,
    MainDataBytes = 0,
    MaxTotalBytes = 0,
    AutoGrow = false,
};

// 创建方
if (RingChannel.TryCreate(name, options, out var creator) != SynStatus.Ok)
    throw new InvalidOperationException("创建失败");

// 打开方（认领对端位置）
if (RingChannel.TryOpen(name, options, out var opener) != SynStatus.Ok)
    throw new InvalidOperationException("打开失败");

// 握手：创建方看到 OpenerPid != 0 表示打开方已认领；打开方成功 TryOpen 即对端已存在
Console.WriteLine(creator.OpenerPid != 0);   // True

// 指令：本进程的 TryWriteCommand 写自己的写环，TryReadCommand 读自己的读环，无需传环
byte[] payload = [1, 2, 3];
creator.TryWriteCommand(opcode: 100, payload);

if (opener.TryReadCommand(out Command cmd) == SynStatus.Ok)
    Console.WriteLine($"opcode={cmd.Opcode}, len={cmd.Payload.Length}");

// 反向：打开方写，创建方读
opener.TryWriteCommand(opcode: 200, payload: []);

if (creator.TryReadCommand(out Command reply) == SynStatus.Ok)
    Console.WriteLine($"opcode={reply.Opcode}");

creator.Dispose();
opener.Dispose();
```

要点：

- 两端代码写法相同：`TryWriteCommand` 总是写本进程的写环，`TryReadCommand` / `TryPeekCommand` 总是读本进程的读环。
- 库**不自动回包**。需要「执行完成」语义时，自己约定一个 opcode，例如对端收到后就回写一条 `opcode = Done`。
- 库**不检测对端退出、也不提供重置**；对端退出后由调用方 `Dispose` 并重建段。

---

## 2 批次 + 回执：整批租用与回收

大块数据用「记录」传递：写进本侧数据片，把 `RecordRef` 通过指令告诉对端；收到回执后一次回收整批。

```csharp
const uint OpDoWork = 1;
const uint OpRetire = 2;   // 创建方 -> 打开方：前面都做完后请回执
const uint OpDone   = 3;   // 打开方 -> 创建方：我做完了

// 写方：开一个批次（批次内租用的记录会在 TryReleaseBatch 时整批回收）
if (creator.TryBeginBatch(out RecordBatch batch) != SynStatus.Ok)
    throw new InvalidOperationException("开启批次失败");

byte[] blob = new byte[9000];
SynStatus st = creator.TryRent(batch, blob.Length, out RecordRef record, out RecordView view);
if (st != SynStatus.Ok)
    throw new InvalidOperationException($"租用失败: {st}");   // 默认 AutoGrow=false，无洞时返回 NoPage

blob.AsSpan().CopyTo(view.AsWritableSpan());

// 把 RecordRef 编成 16 字节发给对端：regionIndex(4) offset(4) length(4) generation(4)
byte[] refPayload = new byte[16];
BitConverter.TryWriteBytes(refPayload.AsSpan(0), record.RegionIndex);
BitConverter.TryWriteBytes(refPayload.AsSpan(4), record.Offset);
BitConverter.TryWriteBytes(refPayload.AsSpan(8), record.Length);
BitConverter.TryWriteBytes(refPayload.AsSpan(12), record.Generation);
creator.TryWriteCommand(OpDoWork, refPayload);
creator.TryWriteCommand(OpRetire, ReadOnlySpan<byte>.Empty);
```

对端读取：

```csharp
while (opener.TryReadCommand(out Command cmd) == SynStatus.Ok)
{
    if (cmd.Opcode == OpRetire)
    {
        opener.TryWriteCommand(OpDone, ReadOnlySpan<byte>.Empty);
        break;
    }

    if (cmd.Opcode == OpDoWork)
    {
        ReadOnlySpan<byte> s = cmd.Payload;
        RecordRef r = new(
            BitConverter.ToUInt32(s[0..4]),
            BitConverter.ToInt32(s[4..8]),
            BitConverter.ToInt32(s[8..12]),
            BitConverter.ToUInt32(s[12..16]));

        if (opener.TryGetRecord(r, out RecordView readView) == SynStatus.Ok)
        {
            // 记录单块连续，AsSpan() 总是整条；跨进程按 RegionIndex 懒映射所在片
            ReadOnlySpan<byte> data = readView.AsSpan();
        }
    }
}
```

写方收到 `OpDone` 后一次回收：

```csharp
creator.TryReleaseBatch(batch);   // 整批强制回收；重复调用返回 Ok（幂等）；旧 RecordRef 随即失效
```

> 要点：
>
> - `TryReleaseBatch` 只把块标空闲、洞回表；批次内新建的片**只记录不销毁**，保留复用，等手动 `TryCompact`。
> - 库**不检测对端是否读完**。收到回执再释放是调用方契约责任；释放后继续使用旧 `RecordRef` / `RecordView` 由调用方负责。
> - `TryRent(batch, ...)` 只从**临时片**分配；无洞且 `AutoGrow == false` 返回 `NoPage`。需要自动加片请在创建时设置 `AutoGrow = true`（默认 `false`）。

---

## 3 持久片与手动归还

需要长期保留的数据，用手动申请的**持久片**：不参与批次自动回收，也不参与压缩。

```csharp
SynStatus st = creator.TryAddPersistentRegion();     // 手动申请一片持久数据片
if (st != SynStatus.Ok)
    throw new InvalidOperationException($"申请持久片失败: {st}");

st = creator.TryRent(4096, out RecordRef record, out RecordView view);   // 无批次重载
if (st != SynStatus.Ok)
    throw new InvalidOperationException($"租用失败: {st}");

config.AsSpan().CopyTo(view.AsWritableSpan());
// ...长期使用...
creator.TryReleaseRecord(record);                    // 持久片内的块必须逐块手动归还
```

- 无批次 `TryRent` 在所有本侧拥有的片（临时 + 持久 + 创建方主片数据区）中找洞，不记入任何批次。
- 打开方也可以 `TryAddPersistentRegion()`；这是打开方当前取得数据片空间的主要方式（`TryOpen` 得到的 `AutoGrow` 为 `false`）。
- 持久片永不参与 `TryCompact()` 销毁。

---

## 4 压缩与容量

```csharp
creator.TryCompact();   // 销毁本侧完全空闲的临时数据片（主片与持久片不参与）
Console.WriteLine($"已用字节: {creator.AllocatedBytes} / 上限: {creator.MaxTotalBytes}");
```

- 释放只把洞还回本侧洞表、片保留复用；只有手动 `TryCompact()` 才真正销毁完全空闲的**临时**数据片并把 `AllocatedBytes` 扣回。
- `MaxTotalBytes`（`0` 表示不限）是数据片总字节上限，初始化后不变；加片超过上限返回 `Full`。
- 压缩销毁的片号不会被复用；旧引用不得再用。
- 压缩后可再次按正常流程加片；开启 `AutoGrow` 的创建方会在下次无洞时自动加临时片。

---

## 5 对端退出与重建

```csharp
// 对端退出或会话结束后，调用方自行关闭实例并重建段
creator.Dispose();
// 等所有旧映射句柄释放后（必要时换一个段名），重新 TryCreate / TryOpen
```

- 创建方等待打开方认领：轮询 `creator.OpenerPid != 0`。
- 一段只能被成功打开一次；第二次 `TryOpen` 返回 `BadState`。
- 同名段仍被其他句柄持有时 `TryCreate` 返回 `BadState`。

---

## 6 参数选择建议

| 场景 | 建议 |
| --- | --- |
| 指令多、频率高 | 增大 `RingBytes`（每个环的缓冲字节数，默认 16384） |
| 大块数据多 | 增大 `RegionBytes`（数据片总字节数，默认 262144），或把大块拆成多条记录 |
| 长期运行、需常驻数据 | `TryAddPersistentRegion()` + 无批次 `TryRent`，手动归还 |
| 自动扩容交给库 | 创建时设 `AutoGrow = true`（默认 `false`），并配置 `MaxTotalBytes` 上限 |
| 两端处理速度相近、单向推送 | 仍可用批次按自建周期回收（如上一周期结束时 `TryReleaseBatch`） |

默认参数：`RingBytes = 16384`（单帧最大载荷 16368 B）、`RegionBytes = 262144`（数据片单块最大载荷 261624 B）、`MainDataBytes = 0`（主片 33536 B）、`MaxTotalBytes = 0`（不限）、`AutoGrow = false`。
