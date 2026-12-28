# SignalScope 示例：双通道波形源 ↔ 显示端（C# 与 C）

用同一条协议让**信号源（创建方）**与**显示端（打开方）**通过命名共享内存实时传波形，并演示 v5 批次 Arena 的主要能力：批次多记录租用与整批回收、打开方持久片写入、手动归还、压缩、`MaxTotalBytes` 顶到 `Full`。

- C# 版：`SignalScope.Source`（创建方）+ `SignalScope.View`（打开方）
- C 版：`SignalScope.C` 同时实现 `--role source` 与 `--role view`，可任选角色与 C# 端互跑
- 两侧协议相同，先启动谁都可以

## 结构

```text
samples/SignalScope/
├─ SignalScope.Protocol/Protocol.cs   opcode 表 + 载荷编解码（被两个 C# 工程链接）
├─ SignalScope.Source/                C# 创建方：产帧、批次回收、容量探针与压缩
├─ SignalScope.View/                  C# 打开方：读帧画波形、持久片写测量记录
├─ SignalScope.C/                     C 版（source / view 两角色）+ synchrotron.h
├─ build.ps1                          构建 C# 两端与 C 版（产物在 artifacts/）
├─ run.ps1                            跑四场会话：C#↔C#、C#↔C、C↔C#、C↔C
└─ artifacts/                         构建产物与日志（已被 .gitignore 忽略）
```

## 环境要求

- Windows x64、.NET 11 SDK
- gcc（MinGW-w64）：优先取 `PATH`，否则按盘符探测 `<盘符>:\~Environment\mingw64\bin`
- C 版链接仓库根 `bin\Synchrotron.Native.lib`，运行需要 `bin\Synchrotron.Native.dll`（由 `Synchrotron.Native` 的 NativeAOT 发布产出；本脚本不重新发布 AOT，避免依赖 MSVC）

## 构建与运行

```powershell
# 1) 构建（C# 两端 + gcc 链接 C 版）
pwsh -NoProfile -File samples\SignalScope\build.ps1

# 2) 四场自动会话（约 20 秒）
pwsh -NoProfile -File samples\SignalScope\run.ps1
```

也可以手动起两个终端，先启动哪个都行（段名要一致）：

```powershell
# 终端 1：C# 信号源（创建方）
samples\SignalScope\artifacts\source\SignalScope.Source.exe --name synchrotron.signalscope.demo

# 终端 2：C# 显示端（打开方）
samples\SignalScope\artifacts\view\SignalScope.View.exe --name synchrotron.signalscope.demo

# 或 C 版（任选角色）
samples\SignalScope\artifacts\c\SignalScope.C.exe --role view   --name synchrotron.signalscope.demo
samples\SignalScope\artifacts\c\SignalScope.C.exe --role source --name synchrotron.signalscope.demo
```

每次会话使用唯一段名（`run.ps1` 自动加随机后缀）；结束后两端自行退出。

## 协议（SignalScope v1，全部小端）

| opcode | 名称 | 方向 | 载荷 |
| ---: | --- | --- | --- |
| 1 | `FrameReady` | Source→View | 4 B 帧序号 int32 + 2×16 B `RecordRef`（通道 A、B）= 36 B |
| 2 | `FrameConsumed` | View→Source | 4 B 帧序号 |
| 3 | `SetGain` | View→Source | 4 B 增益百分比 int32（10..400） |
| 4 | `MeasurementReady` | View→Source | 16 B `RecordRef`（View 持久片里的测量记录） |
| 5 | `Shutdown` | View→Source | 空 |
| 0xFFFFFFFF | `Reply` | Source→View | 8 B int64（回执） |

数据格式：

- **帧记录**：每条通道 `128 × float32`（小端）= 512 B；每帧在**一个批次**内租 2 条记录。通道 A 正弦、通道 B 余弦，幅度受增益影响。
- **测量记录**（View 写）：20 B = `int32 已读帧数 + float rmsA + float rmsB + float peakA + float peakB`。
- **段参数**：`RingBytes = 16384`、`RegionBytes = 32768`、`MaxTotalBytes = 65536`（2 片上限）、Source `AutoGrow = true`。

## 剧本

| 步骤 | Source（创建方） | View（打开方，C# 与 C 一致） |
| --- | --- | --- |
| 启动 | `TryCreate`，等 `OpenerPid != 0` | `TryOpen`（仅 `NotFound` 重试） |
| 打开方限制 | — | `TryBeginBatch` + 批次 `TryRent` → 期望 `NoPage` |
| 持久片 | — | `TryAddPersistentRegion`（`OwnedRegionCount = 1`） |
| 波形帧 | 每 100 ms：`TryBeginBatch` → `TryRent` ×2 → 写波形 → 发 `FrameReady` | 收帧 → `TryGetRecord` 零拷贝读 → 打印 ASCII 波形与 rms/peak → 回 `FrameConsumed` |
| 批次回收 | 收 `FrameConsumed` → `TryReleaseBatch`（首帧再调一次验证幂等 `Ok`） | — |
| 测量回写 | 收 `MeasurementReady` → `TryGetRecord` 零拷贝校验 → `Reply(1)` | 第 3 帧：`TryRent`（持久片、手动租用）→ 写 20 B → 发 `MeasurementReady`；收到 `Reply` 后 `TryReleaseRecord` → 再释放期望 `BadState` → `TryGetRecord` 期望 `BadState` → `TryCompact` 后 `OwnedRegionCount` 仍为 1 |
| 调增益 | 收 `SetGain` → 调整波形幅度 | 第 12 帧：发 `SetGain(150)` |
| 关停 | 收 `Shutdown` → `Reply(1)` → 结束会话 | 第 30 帧：发 `Shutdown` → 等 `Reply` |
| 容量探针 | 会话结束后：新批次循环 `TryRent(8192)` 直到 `Full`（`AllocatedBytes = 65536`、`OwnedRegionCount = 1`）→ 释放 → `TryCompact`（本侧空闲临时片销毁，剩 View 持久片 32768）→ 再次 `TryCompact` 验证幂等 | 结束前打印全部属性 |

## Arena 能力覆盖

| 能力 | 覆盖位置 |
| --- | --- |
| 批次内多记录 + 整批回收 + 幂等 | Source 每帧一批 2 条记录；首帧二次 `TryReleaseBatch` 仍 `Ok` |
| `AutoGrow` 自动加临时片 | Source 开启 `AutoGrow`，首帧无洞自动加片 |
| 打开方无临时片 → `NoPage` | View 批次租用期望 `NoPage` |
| 打开方写入：持久片 + 手动租还 | View `TryAddPersistentRegion` + `TryRent` / `TryReleaseRecord` 写测量记录 |
| 二次归还 / 失效引用 `BadState` | View 二次 `TryReleaseRecord`、`TryGetRecord` 期望 `BadState` |
| 压缩与持久片保留 | View `TryCompact` 后 `OwnedRegionCount` 仍为 1；Source 收尾 `TryCompact` 销毁空闲临时片 |
| `MaxTotalBytes` 顶到 `Full` | Source 容量探针 |
| 双向读取与零拷贝 | View 读 Source 帧；Source 读 View 测量记录；`MappedRegionCount` 随首次映射增加 |
| 属性 | 两端启动/结束打印全部公开属性 |

## 设计取舍

1. **一次只在途一帧**：Source 收到 `FrameConsumed` 才回收批次并产生下一帧，便于直接演示「整批回收」而不需要维护待确认队列。
2. **打开方写必须走持久片**：打开方 `AutoGrow` 恒为 `false` 且初始没有临时片（API 文档 `RingChannel.TryOpen` / `TryRent`），批次租用返回 `NoPage`；这正是 v5 的公开行为，示例把它明确演示出来。
3. **`TryCompact` 只销毁本侧完全空闲的临时片**：View 的持久片和共享的 `AllocatedBytes` 都会保留；因此 Source 压缩后 `AllocatedBytes` 仍为 View 的 32768。
4. **库不检测对端退出**：没有退出探测；由 View 发 `Shutdown` 收尾，超时即失败退出。
5. **C 版不重新发布 NativeAOT**：直接使用根 `bin\` 中已有的 AOT dll / 导入库，便于在没有 MSVC 的机器上构建与验证 C ABI。
