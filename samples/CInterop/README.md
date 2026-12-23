# CInterop 示例：C ↔ C# 跨语言互调

用 C ABI 形态的 `Synchrotron.Native.dll` 让 **C 程序**与 **C# 程序**通过同一段命名共享内存互发指令与记录。

- 两侧协议完全相同，**任一侧都能作创建方或打开方**；
- C 侧通过 `include/synchrotron.h` 调用导出的 `syn_*` 函数；
- C# 侧只用 `Synchrotron.CSharp` 的公开 API，不涉及任何内部类型。

## 结构

```text
samples/CInterop/
├─ CInterop.C/main.c        C 端对端程序（--role creator|opener）
├─ CInterop.CSharp/         C# 端对端程序（同名参数，协议对称）
├─ build.ps1                构建 NativeAOT DLL、C# 端与 C 端
└─ run.ps1                  双向实跑（C 创建 / C# 打开，以及反过来）
```

## 环境要求

- Windows x64、.NET 11 SDK
- **NativeAOT 需要 MSVC 链接器**：Visual Studio 的「使用 C++ 的桌面开发」工作负载（「适用于 x64/x86 的 MSVC 生成工具」+ Windows SDK）
- **C 编译器**：MinGW-w64 GCC。`build.ps1` 会先找 `PATH` 里的 `gcc.exe`；
  找不到时按脚本所在盘符探测 `<盘符>:\~Environment\mingw64\bin`（便携工具链）；
  两者都没有则报错并给出提示。

## 构建与运行

```powershell
# 1) 构建（发布 NativeAOT DLL → 构建 C# 端 → 用 gcc 链接 C 端）
pwsh -NoProfile -File samples\CInterop\build.ps1

# 2) 双向实跑（两个方向各起两个进程，自动退出）
pwsh -NoProfile -File samples\CInterop\run.ps1
```

产物落在仓库根的 `artifacts\cinterop\`：

| 路径 | 内容 |
| --- | --- |
| `native\` | `Synchrotron.Native.dll`（NativeAOT 共享库） |
| `csharp\` | `CInterop.CSharp.exe` 与托管库副本 |
| `c\` | `CInterop.C.exe` 与 `Synchrotron.Native.dll` 副本 |

也可以手动起两个终端，先启动哪个都行：

```powershell
# 终端 1
artifacts\cinterop\c\CInterop.C.exe     --role creator --name synchrotron.cinterop.demo
# 终端 2（由 build.ps1 生成）
artifacts\cinterop\csharp\CInterop.CSharp.exe --role opener  --name synchrotron.cinterop.demo
```

## 剧本（两侧一致）

| 步骤 | 内容 |
| --- | --- |
| 握手 | 创建方等 `openerPid != 0`；打开方轮询 `TryOpen` 直到成功 |
| 选项 | 默认值、`IsValid`、归一化（`RingBytes=10000 → 10048`） |
| 指令环 | 各自写 3 条到自己的写环，`peek` 不推进读指针，再按序读对端的 3 条 |
| 入参校验 | `SkipOpcode` 被拒、空名字被拒、空句柄被拒 |
| 呼叫 | 双方各发一条 `Hello` 文本，读出对端文本 |
| 记录 | 批次内租记录 → 填模式 → 发 `RecordRef`(16 B) → 对端 `TryGetRecord` 校验 → 回 `Done` → 整批释放 |
| 持久片 | 申请持久片 → 无批次租用 → 写读校验 → 归还 → 二次归还 `BadState` |
| 压缩 | `TryCompact()`，收尾打印全部属性 |

> 打开方的 `AutoGrow` 恒为 `false`（参见 `docs/Api/API_CSharp.md`），因此演示里打开方在批次租用
> 返回 `NoPage` 时改为申请持久片再租用；创建方则用 `AutoGrow = true` 走批次路径。

## 与 C 头文件的对接

`include/synchrotron.h` 里的结构体直接对应托管类型，边界不做转换：

| C 结构体 | 大小 | 说明 |
| --- | ---: | --- |
| `syn_options` | 24 B | 对应 `ChannelOptions`，`auto_grow` 用 `int32_t`（0/1），不能用 `_Bool`（1 B） |
| `syn_record_ref` | 16 B | 对应 `RecordRef`，也是放进指令载荷的 16 B 序列化布局 |
| `syn_record_view` | 32 B | 对应 `RecordView`：`pointer`(8) + `record`(16) + `length`(4) + 4 B 填充 |

头文件里的 `_Static_assert` 会在编译期卡死这些尺寸与偏移；`RecordRef` / `RecordView`
在托管侧用显式字段 + `[StructLayout(LayoutKind.Sequential)]` 固定布局，字段顺序即 ABI 顺序。
