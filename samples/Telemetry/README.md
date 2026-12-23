# Telemetry 示例：遥测采集服务端 + 监视器

> **状态：本示例基于 v3 页模型，尚未同步 v5。** 下方代码、输出与 API 引用为历史参考，当前接口以 [`docs/Api/API_CSharp.md`](../../docs/Api/API_CSharp.md) 为准。

用 `Synchrotron.CSharp` 的公开 API 写的一对真实进程，演示这条链路（v3）：

建段与握手 → 小命令走环 → 大帧走数据页 → 打开方申请页 → 对端退出与整段重置

两个程序**各自独立启动**，先启动谁都可以：服务端等待客户端认领，客户端遇到段未就绪会重试。

> 所有用法都来自 [`docs/Api/API_CSharp.md`](../../docs/Api/API_CSharp.md)，不依赖任何内部类型。

## 结构

```text
samples/Telemetry/
├─ Telemetry.Protocol/Protocol.cs   # 双方唯一共享的东西：opcode + 载荷编解码（被两个工程链接编译）
├─ Telemetry.Server/                # 创建方：产帧、授予页、响应命令
└─ Telemetry.Client/                # 打开方：收帧、申请页、写配置、关停
```

```mermaid
flowchart LR
    subgraph Server["Telemetry.Server（创建方）"]
        GEN["生成传感器波形<br/>256 × f64 = 2 KB"]
        GEN --> REC["TryWriteRecord<br/>写入数据页"]
        REC --> SEND["TryWriteCommand<br/>FrameReady + RecordRef"]
    end

    subgraph Client["Telemetry.Client（打开方）"]
        READ["TryReadCommand<br/>收 FrameReady"]
        READ --> VIEW["TryGetRecord<br/>零拷贝视图"]
        VIEW --> DRAW["控制台波形 + rms/p2p"]
        DRAW --> ACK["FrameConsumed<br/>消费回执"]
        REQ["RequestBuffer"] --> REG["TryRegisterOwnPages<br/>TryWriteRecord 写配置"]
    end

    SEND -- "环（16 KB）" --> READ
    ACK -- "环" --> REL["TryReleaseRecord<br/>（仅属主）"]
    REQ -- "环" --> GRANT["TryGrantPages<br/>（仅创建方）"]
    GRANT -- "BufferGranted" --> REG
    REG -- "ConfigWritten + RecordRef" --> CONF["TryGetRecord<br/>读取配置"]
```

## 运行

需要先构建（两个工程都引用 `Synchrotron.CSharp`）：

```powershell
dotnet build samples\Telemetry\Telemetry.Server\Telemetry.Server.csproj
dotnet build samples\Telemetry\Telemetry.Client\Telemetry.Client.csproj
```

然后开两个终端，顺序随意：

```powershell
# 终端 1
dotnet run --no-build --project samples\Telemetry\Telemetry.Server\Telemetry.Server.csproj

# 终端 2
dotnet run --no-build --project samples\Telemetry\Telemetry.Client\Telemetry.Client.csproj
```

- 服务端：等待客户端最多 20 秒，随后持续产帧；收到客户端的消费回执后释放对应记录；收到关停后检测对端退出、重置整段并打印新 `epoch`。
- 客户端：自动剧本——收 3 帧后申请 2 页 → 写配置记录 → 收 12 帧后把采样周期调到 60 ms → 收满 30 帧后请求关停；每收一帧都回一条消费回执。
- 整个会话几秒钟，两端都会自己退出。

## 实际输出（节选）

```text
[server] 段已创建 pid=26568，state=Ready，epoch=0
[server] 客户端已连接 pid=25592
[server] 已发第 1 帧（256 点 / 2048 B，记录 0:8+0） 写环余量 16224 B
[server] 已回收 1 条帧记录（最近一条 0:8+0）——记录出池后 pageNext 回退，下一帧会在同一位置重新写入，这是栈式回收的设计行为
[server] 授予客户端 2 页：片 0 / 首页 8（从空闲池取出，登记后归属客户端；创建方不再写入该区间）
[server] 收到客户端配置：通道 4，窗口 16，滤波 1，阈值 120
[server] 已回收 5 条帧记录（最近一条 0:8+0）——记录出池后 pageNext 回退，下一帧会在同一位置重新写入，这是栈式回收的设计行为
[server] 已发第 6 帧（256 点 / 2048 B，记录 0:8+0） 写环余量 16224 B
[server] 客户端把采样周期改为 60 ms
[server] 已回收 30 条帧记录（最近一条 0:8+0）——记录出池后 pageNext 回退，下一帧会在同一位置重新写入，这是栈式回收的设计行为
[server] 收到关停请求，回执后结束会话
[server] 会话结束，共发送 30 帧，回收 30 条记录
[server] 检测到客户端退出，段已重置：epoch=1，state=Ready
```

```text
[client] 已连接 pid=25592，服务端 pid=26568，epoch=0
[client] 帧 001 ▂▄▅▇▇██▇▇▆▅▃▂▄▅▆▇██▇▇▆▄▃▂▄▅▆▇███▇▆▅▃▂▄▅▆▇███▇▆▅▃ rms=0.58 p2p=1.67
[client] 帧 002 ███▇▇▅▄▂▃▅▆▇███▇▇▆▄▂▃▄▆▇▇██▇▇▆▄▂▃▅▆▇▇██▇▇▆▄▂▃▄▆▇ rms=0.59 p2p=1.70
[client] 帧 003 ▆▅▃▂▃▅▆▇███▇▆▅▄▂▃▅▆▇███▇▆▅▄▂▃▅▆▇███▇▆▅▄▂▃▅▆▇███▇ rms=0.60 p2p=1.73
[client] 向服务端申请 2 页数据页
[client] 服务端授予 2 页：片 0 / 首页 8
[client] 配置记录已写入本进程的页（0:8+0），等待服务端确认
[client] 服务端已接收配置
[client] 已释放配置记录占用的页
[client] 请求把采样周期改为 60 ms
[client] 已请求服务端关停
[client] 服务端确认关停（回执 1）
```

（完整波形行从略。）

## 协议（双方各自维护，库不解释）

| opcode | 方向 | 载荷 |
| --- | --- | --- |
| `1 FrameReady` | S→C | 20 B `RecordRef` |
| `2 SetPeriod` | C→S | 4 B 毫秒 |
| `3 RequestBuffer` | C→S | 4 B 页数 |
| `4 BufferGranted` | S→C | 12 B：片号 + 首页号 + 页数 |
| `5 ConfigWritten` | C→S | 20 B `RecordRef` |
| `6 Shutdown` | C→S | 空 |
| `7 FrameConsumed` | C→S | 20 B `RecordRef`：这一帧已读完，属主可回收 |
| `0xFFFFFFFF Reply` | 双向 | 8 B `int64` |

## 每段代码对应的 API 章节

| 用法 | 位置 | API |
| --- | --- | --- |
| 建段 / 打开段（失败重试） | `Telemetry.Server/Main`、`Telemetry.Client/OpenWithRetry` | §4.1、§4.2 |
| 等待对端认领（握手） | `Telemetry.Server/WaitForPeer` | §4.3 `IsPeerPresent` |
| 双向环收发 | 两端 `RunSession` | §4.5、§4.6 |
| 写帧 / 零拷贝读帧 | `Server/RunSession`、`Client/RenderFrame` | §4.8、§8 |
| 打开方申请页 | `Client/RequestBuffer` → `Server/TryGrantPages` → `Client/TryRegisterOwnPages` | §4.7 |
| 记录回收（两侧各一次） | 服务端收到 `FrameConsumed` 后释放帧记录；客户端收到配置回执后释放自己的配置记录 | §4.8 `TryReleaseRecord` |
| 重置代数同步 | 两端 `SyncEpochIfNeeded` | §4.9 |
| 对端退出检测 | `TryPollPeer` | §4.9 |
| 优雅关停 | `Opcodes.Shutdown` + `Reply` | §2.4 |

## 几个刻意的做法

1. **`Full` 不重试**：环满说明容量规划或对端有问题，打印后结束（API §9 第 1 条）。
2. **打开方不直接分配页**：必须先申请、由创建方 `TryGrantPages` 授予，再 `TryRegisterOwnPages` 登记。
3. **等待循环里检查 `IsResetPending`**：否则段被重置后会永远等不到回执。
4. **跨页记录不用 `AsSpan()`**：示例先判断 `IsContiguous`，不连续时退回 `ToArray()`。
5. **两端不互相依赖**：不共享 PID、不要求启动顺序、不共用启动脚本，任一侧单独运行都能给出明确结果（等对端超时 / 打开超时）。
6. **记录的生命周期是显式的**：库不检测对端是否读完（QUICKSTART §3.3）。所以示例让客户端每读完一帧就回 `FrameConsumed`，服务端收到回执后才 `TryReleaseRecord`；客户端自己的配置记录也在得到服务端确认后才释放。
7. **同一页会被反复复用**：创建方释放帧记录后若恰好是分配水位线顶端，`pageNext` 会回退，下一帧又在同一页同一偏移写入——这是栈式回收的设计行为，不是两边同时写同一页。
8. **打开方授予区间的释放**：按 API §4.7，打开方释放只标记 `Free`、不回退 `pageNext`，该区间在本代内不再分配。当前实现尚未加这条角色判断（见根目录 `KNOWN_ISSUES.md` 第 1 项），所以上面的日志里能看到打开方释放配置记录后，创建方又分配了 `0:8`；修复后创建方会从授予区间的上方继续分配。
