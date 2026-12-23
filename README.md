# Synchrotron

**基于 Windows 共享内存的跨进程、跨语言「伪同步」调用库。**

C# 进程写入指令，对端进程读取并执行，另一端通过约定的回执指令告知完成。
双方只读写同一块共享内存。

```text
游戏端（C#）                      工具端（Node.js / 任意语言）
     │                                        │
     ├── 写 100 条指令 ──► [ 环 0 ] ──► 按序执行
     ├── 写 1 条 Retire ──► [ 环 0 ] ──► 读到 Retire，全部完成
     │                                        │
     └────── 等回执 ◄──────── [ 环 1 ] ◄── 写 1 条 Done
```

---

## 特性

- **无锁** — 读写指针用 `acquire/release` 发布，等待发生在用户态
- **双向独立通道** — 两个对称的环，两端可同时收发
- **零拷贝数据** — 大块记录直接映射共享内存，单块连续读写
- **分侧 Arena** — 每侧只管理自己的数据片与本地空闲洞，对端片只读懒映射
- **按批次自动归还** — 收到对端回执后一次整批回收；只读一侧无需回收逻辑
- **持久片与压缩** — 长期数据用手动持久片；空闲临时片可手动压缩归还系统
- **跨语言** — 非托管形态只暴露 C ABI，不绑定任何语言生态
- **同源码双形态** — 一份 C# 源码同时产出托管库与 C ABI 库

---

## 快速开始

### 依赖

- Windows x64
- .NET 11 SDK

### 最小可用示例

```csharp
using Synchrotron;

// 一端创建
SynStatus st = RingChannel.TryCreate("my-channel", null, out var game);
if (st != SynStatus.Ok || game is null)
    throw new InvalidOperationException($"创建失败: {st}");

// 另一端打开（可跨进程）
st = RingChannel.TryOpen("my-channel", null, out var tool);
if (st != SynStatus.Ok || tool is null)
    throw new InvalidOperationException($"打开失败: {st}");

// game 从自己的写环发，tool 从自己的读环收
game.TryWriteCommand(opcode: 1, payload: [1, 2, 3]);
tool.TryReadCommand(out Command cmd);
```

---

## 核心模型

### 段 → 片

一段共享内存由一个主片与若干按需创建的数据片组成；片是唯一的共享内存容器。

```text
段（一个逻辑名字）
├─ 片 0（主片，名字 = name）        头页 512 B + 环 0 + 环 1 + 可选创建方数据区
├─ 片 1（name.1）                   头页 + 数据区，owner = 创建方或打开方
└─ 片 2（name.2）…
```

| 概念 | 说明 |
| --- | --- |
| 头页 | 512 B，含 magic/版本/环参数/片号与 owner 等；magic 最后写 |
| 环 | 主片固定位置的两个环，各含 128 B 读写指针区 + 缓冲 |
| 数据区 | 块头 8 B（`size` + `generation`）+ 载荷，按 16 B 对齐 |
| 片号 | 主片固定 0；数据片由 `nextRegionIndex` CAS 抢占，单调递增不复用 |

### 单写者与分侧管理

每个数据片只有一个属主（创建该片的进程）；属主在本侧本地内存中用空闲洞表（Best-Fit）管理自己的片，
空闲链不进入共享内存。本侧只写自己的片，对端的片只读映射并按 `RecordRef` 懒加载。

### 两种片

| 类别 | 来源 | 回收参与 | 压缩 | 说明 |
| --- | --- | --- | --- | --- |
| 临时片 | `TryRent` 在 `AutoGrow=true` 时自动加片 | 批次内的记录随 `TryReleaseBatch` 自动回收；释放时新建片只记录不销毁 | 完全空闲时可被 `TryCompact` 销毁 | 默认模式；`AutoGrow` 默认 **false** |
| 持久片 | `TryAddPersistentRegion()` 手动申请 | 不参与批次自动回收：片内块完全手动归还 | 永不销毁 | 类似全局变量；不参与自动加片 |

### 两条对称的环

库层没有「请求环 / 响应环」的概念，只有两个方向相反的环：

| 环 | 写方 | 读方 |
| --- | --- | --- |
| 第一个环 | 创建方 | 打开方 |
| 第二个环 | 打开方 | 创建方 |

写入用 `TryWriteCommand`（本侧写环），读取用 `TryReadCommand` / `TryPeekCommand`（本侧读环），两端写法一致。

### 按批次自动归还

库不解析 opcode、不内置请求-响应配对；回执由调用方约定。双向交互时：

```text
写方：                                  读方：
  TryBeginBatch(out batch)
  TryRent(batch, bytes, out rec, out view)
  填 view.AsWritableSpan() 并写入共享内存
  TryWriteCommand(OpWork, ...)     ──►    TryGetRecord(rec, out view) 读取
  TryWriteCommand(OpRetire, [])    ──►    ...全部处理完...
                                        ◄── TryWriteCommand(OpDone, [])
  收到回执 → TryReleaseBatch(batch)       （整批强制回收，旧引用失效）
```

- 批次内新建的片在 `TryReleaseBatch` 时只记录不销毁，保留复用，等手动 `TryCompact`；
- `TryReleaseBatch` 重复调用返回 `Ok`（幂等）；
- 只读一侧（单向推送）不产生回执，不需要任何回收逻辑；写方可自建周期契约按周期回收，或用持久片 + 手动 `TryReleaseRecord`。

### 压缩与容量

- 释放只把洞还回本地、片保留复用；
- `TryCompact()` 手动销毁本侧完全空闲的临时片（主片与持久片不参与），双方都可调用；
- `MaxTotalBytes` 是总容量上限，初始化后不变；`AllocatedBytes` 记录当前已创建数据片总字节数，压缩只扣占用、不改上限；
- 数据片单块不跨片，最大载荷 = 片字节数 − 头页 − 块头。

### 库不定义同步

屏障、回执、请求-响应配对**全部由调用方用 opcode 约定**。库只保证「写入顺序 = 读出顺序」，
什么时候等、等多久、失败怎么重试由调用方按语言和场景决定。

---

## 容量与尺寸（默认）

| 项 | 值 |
| --- | ---: |
| 环缓冲 | 16 384 B / 方向（`RingBytes` 默认） |
| 数据片 | 256 KB（含 512 B 头页，`RegionBytes` 默认） |
| 主片 | 约 33 KB（头页 + 两环，`MainDataBytes` 默认 0） |
| 数据片单块最大载荷 | 256 KB − 512 − 8 |
| 总容量上限 | `MaxTotalBytes` 默认 0（不限） |

---

## 错误处理

库不阻塞、不重试，用状态码表达结果：

| 状态码 | 含义 | 处置 |
| --- | --- | --- |
| `Full` | 环内空间不足；或加片超过 `MaxTotalBytes` | 设计问题 / 容量上限 |
| `PayloadTooLarge` | 载荷超单帧上限、超单块容量，或目标缓冲区不足 | 拆小 / 增大 `RingBytes` 或 `RegionBytes` |
| `NoPage` | 未开启 `AutoGrow` 且无洞，或加片动作失败 | 释放记录 / 开启自动加片 / 手动持久片 / 重建段 |
| `NoRegion` | 引用的片尚未映射、不存在或未就绪 | 稍后重试 |
| `BadState` | 段状态非法：已释放、打开方已被认领、块头校验失败、批次句柄无效或已释放 | 丢弃引用；必要时重建段 |
| `Empty` | 读侧暂无指令 | 退避后重试 |
| `InvalidArgument` | 参数非法：名字为空、选项非法、opcode 为保留值、引用参数非法、越权归还、打开参数不符 | 修正调用 |
| `NotFound` / `BadMagic` / `BadVersion` | 打开失败：段不存在或未就绪 / 魔数不符 / 版本不符 | 先建段或重试 / 放弃 / 升级调用方 |

`Full` **不是背压信号**：按「写—等—读」正常使用不会触发；一旦触发说明程序有设计问题。

---

## 仓库结构

```text
PROJ-Synchrotron/
├─ src/                    核心源码（托管库与 C ABI 库共用）
│  ├─ FiveEYEs/Collections SlotLinkedList 等个人库设施（复制；非 MIT，见「许可」）
│  ├─ Helpers/             Helper 插槽预留接口（未实现）
│  └─ Internal/            底层布局、片映射与 SharedArena（内部使用）
├─ Synchrotron.CSharp/     托管库工程
├─ Synchrotron.Native/     C ABI 工程（NativeAOT 共享库）
├─ include/synchrotron.h   C ABI 头文件
├─ Synchrotron.Tests/      单元测试与跨进程测试（xUnit v3，v5）
├─ Synchrotron.TestHost/   跨进程测试宿主（v5）
├─ samples/CInterop/       C ↔ C# 跨语言示例
└─ docs/
   ├─ Api/API_CSharp.md           C# 接口文档（v6）
   ├─ Guide/QUICKSTART.md         快速上手（v5）
   ├─ Guide/MEMORY_CONTRACT.md    字节布局契约与场景教程
   └─ Design/                     设计文档（维护者看，不随开源发布）
```

两个工程不存放实现代码，通过 `Compile Include` 共用 `src/` 下的源码，差异只在编译符号（`SYNCHROTRON_CABI`）。
使用者面只需 `using Synchrotron;`：公开面为 `RingChannel`、`ChannelOptions`、`ChannelRole`、`SynStatus`、`RecordRef`、`RecordView`、`RecordBatch`、`Command`；底层细节在 `Synchrotron.Internal`（internal）。

---

## 边界

- **仅 Windows x64**，使用 Windows 命名共享内存
- **不跨机器**，不是网络 RPC
- **每个环单写者单读者**，不支持多进程同时写同一环
- **库不提供等待循环**，轮询与超时由调用方实现
- **C ABI 导出为 NativeAOT 共享库**：构建需 Visual Studio 的「使用 C++ 的桌面开发」工作负载
- **不做共享 GC**：回收时机由调用方通过回执批次或周期契约决定

---

## 路线图

| 阶段 | 状态 |
| --- | --- |
| 托管库核心（C# 端到端） | ✅ 已完成（v5 批次 Arena） |
| C ABI 非托管库 | ✅ 已完成（NativeAOT，32 个导出函数） |
| Node.js 实测（仓库外） | ⬜ 待开始 |

---

## 许可

本仓库采用 **MIT** 许可。

例外：`src/FiveEYEs/Collections/` 下的两个文件从个人私有库复制，**不适用 MIT 许可**，保留全部权利；
文件头标有 `SPDX-License-Identifier: LicenseRef-Proprietary`：

- `FES_CollectionsExtension.cs`
- `FES_SlotLinkedList.cs`

它们仅供本仓库内部使用，不属于公开文件；允许随本项目和其 fork / 衍生版一起使用、修改与再分发；禁止未经书面许可把它们抽取到 Synchrotron 之外的项目中独立使用。
如果 fork 者完全移除这两个文件并用自有实现替换，则不再受此限制。
