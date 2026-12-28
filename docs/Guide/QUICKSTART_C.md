# Synchrotron C 快速上手（QUICKSTART — C ABI）

> 面向首次在 C 工程里使用 `Synchrotron.Native.dll` 的开发者。
> 接口与布局契约见 [`../Api/API_CABI.md`](../Api/API_CABI.md)；字节布局细节见
> [`MEMORY_CONTRACT.md`](MEMORY_CONTRACT.md) §1；C# 侧见 [`QUICKSTART.md`](QUICKSTART.md)。

---

## 1 需要哪些文件

| 文件 | 用途 |
| --- | --- |
| `Synchrotron.Native.dll` | C ABI 共享库（NativeAOT 产物） |
| `synchrotron.h` | 头文件（常量、枚举、结构体、函数声明） |
| `Synchrotron.Native.lib` | 链接期可选的导入库（MSVC / MinGW 均可直接链接） |

前两个是必需的，第三个便于链接期检查符号。**运行时只需要把它放在 `PATH` 或 exe 同目录。**

获取方式：

```powershell
# 构建示例（C# Source/View + C 版；C 版链接仓库根 bin\ 的导入库）
pwsh -NoProfile -File samples\SignalScope\build.ps1

# 产物
#   samples\SignalScope\artifacts\source\SignalScope.Source.exe
#   samples\SignalScope\artifacts\view\SignalScope.View.exe
#   samples\SignalScope\artifacts\c\SignalScope.C.exe
```

库产物在仓库根 `bin\`：`Synchrotron.Native.dll`、`Synchrotron.Native.lib`（以及 `.exp` / `.pdb`）。
C 版示例直接链接 `bin\Synchrotron.Native.lib`，并把 `bin\Synchrotron.Native.dll` 复制到产物目录。

头文件在 `samples/SignalScope/SignalScope.C/synchrotron.h`。

环境要求：Windows x64；构建 NativeAOT 库需要 .NET 11 SDK 与 Visual Studio 的
「使用 C++ 的桌面开发」工作负载；C 侧用任意支持 C17 的编译器（示例用 MinGW-w64 GCC）。

---

## 2 最小示例：创建方与打开方互发指令

同一个进程里创建创建方与打开方两个句柄即可验证协议，不必真的开两个进程
（真实部署时打开方在另一个进程里）。

```c
#include <stdio.h>
#include <stdint.h>
#include "synchrotron.h"

int main(void)
{
    syn_options opts;
    syn_default_options(&opts);          /* ring_bytes=16384, region_bytes=262144 */

    syn_handle creator = NULL;
    if (syn_create((const uint8_t*)"my-channel", &opts, &creator) != SYN_OK) {
        printf("create failed\n");
        return 1;
    }

    syn_handle opener = NULL;
    if (syn_open((const uint8_t*)"my-channel", &opts, &opener) != SYN_OK) {
        printf("open failed\n");
        syn_destroy(creator);
        return 1;
    }

    /* 握手：创建方看到 opener_pid != 0 表示打开方已认领 */
    uint32_t pid = 0;
    syn_get_opener_pid(creator, &pid);
    printf("opener pid = %u\n", pid);

    /* creator 写自己的写环，opener 读自己的读环 */
    const uint8_t payload[3] = { 1, 2, 3 };
    syn_write_command(creator, 100u, payload, 3);

    uint8_t buf[64];
    uint32_t opcode = 0;
    int32_t length = 0;
    if (syn_read_command(opener, buf, (int32_t)sizeof(buf), &opcode, &length) == SYN_OK) {
        printf("opcode=%u len=%d first=%u\n", opcode, length, (unsigned)buf[0]);
    }

    /* 反向：opener 写，creator 读 */
    syn_write_command(opener, 200u, NULL, 0);
    if (syn_read_command(creator, buf, (int32_t)sizeof(buf), &opcode, &length) == SYN_OK) {
        printf("reply opcode=%u\n", opcode);
    }

    syn_destroy(creator);
    syn_destroy(opener);
    return 0;
}
```

期望输出：

```text
opener pid = 12345
opcode=100 len=3 first=1
reply opcode=200
```

要点：

- `syn_write_command` 总写**本侧写环**，`syn_read_command` 总读**本侧读环**；
  创建方写环 0 读环 1，打开方写环 1 读环 0。**不要**自己读自己写的环。
- 读环暂时没消息时返回 `SYN_EMPTY`（不阻塞）；轮询与超时由调用方自己实现。
- 除 `syn_destroy` 外，所有函数返回 `int32_t` 状态码；`SYN_OK == 0`。

---

## 3 记录：大于单帧的数据

大块数据放进记录（本侧数据片），把 16 字节的 `syn_record_ref` 放进指令载荷发给对端，
对端用 `syn_get_record` 拿到零拷贝视图。

```c
/* 写方 */
#include <string.h>

uint32_t batch = 0;
syn_begin_batch(creator, &batch);

syn_record_ref rec;
syn_record_view view;
if (syn_rent_batch(creator, batch, 4096, &rec, &view) == SYN_OK) {
    /* 写入载荷：view.pointer 指向共享内存，长度 view.length */
    for (int32_t i = 0; i < view.length; i++)
        view.pointer[i] = (uint8_t)i;

    uint8_t ref_payload[16];          /* 16 B 就是 syn_record_ref 的内存布局 */
    memcpy(ref_payload, &rec, 16);
    syn_write_command(creator, 1u, ref_payload, 16);
}

/* 收到对端回执之后 */
syn_release_batch(creator, batch);    /* 整批回收；旧 rec / view 随即失效 */
```

```c
/* 读方 */
#include <string.h>

uint8_t buf[64];
uint32_t opcode = 0;
int32_t length = 0;

if (syn_read_command(opener, buf, (int32_t)sizeof(buf), &opcode, &length) == SYN_OK
    && opcode == 1u && length == 16) {
    syn_record_ref ref;
    memcpy(&ref, buf, 16);

    syn_record_view peer_view;
    if (syn_get_record(opener, &ref, &peer_view) == SYN_OK) {
        /* peer_view.pointer 指向共享内存，长度 peer_view.length */
    }
}
```

要点：

- 默认 `auto_grow == 0`：无可用空洞时 `syn_rent_batch` 返回 `SYN_NO_PAGE`。
  创作方若要自动加临时片，创建时把 `opts.auto_grow = 1`；**打开方的 `auto_grow` 恒为 0**，
  需要空间时先用 `syn_add_persistent_region` 申请持久片再 `syn_rent`。
- 读方（只读一侧）不需要任何回收逻辑。
- 库不检测对端是否读完：收到回执再释放由调用方约定。
- `view.pointer` 是裸指针：`syn_release_batch` / `syn_release_record` / `syn_compact` / `syn_destroy`
  之后不得再使用。

---

## 4 链接

**MinGW-w64 GCC**（示例脚本里用的方式）：

```powershell
gcc -std=c17 -Wall -Wextra -O2 -I samples\SignalScope\SignalScope.C `
    samples\SignalScope\SignalScope.C\main.c `
    bin\Synchrotron.Native.lib `
    -o SignalScope.C.exe `
    -lm
```

**只有 DLL 时**（没有 `.lib` 也可以）：用 `LoadLibraryA` + `GetProcAddress` 运行期取函数指针；
或由导出表自行生成 `.def`，再用 `dlltool` 造 `.a` 导入库：

```bat
:: 1) 看导出表，按 "EXPORTS" 格式写出 Synchrotron.Native.def（每个 syn_* 一行）
objdump -p Synchrotron.Native.dll > exports.txt
:: 2) 生成 MinGW 导入库
dlltool -d Synchrotron.Native.def -l libSynchrotron.Native.a -D Synchrotron.Native.dll
:: 3) 链接
gcc -std=c17 -I samples\SignalScope\SignalScope.C main.c -L. -lSynchrotron.Native -o app.exe
```

运行前把 `Synchrotron.Native.dll` 放到 exe 同目录或 `PATH` 里。

---

## 5 两个进程一起跑

先启动哪个都行：打开方在段不存在时得到 `SYN_NOT_FOUND`，轮询重试即可；创建方用
`syn_get_opener_pid` 判断对端是否已认领（`!= 0` 表示已认领）。

```c
/* 创建方等待打开方（Sleep 需 #include <windows.h>） */
uint32_t pid = 0;
for (int i = 0; i < 2000; i++) {
    syn_get_opener_pid(creator, &pid);
    if (pid != 0)
        break;
    Sleep(5);
}
```

```c
/* 打开方：段可能还没被创建 */
syn_handle opener = NULL;
for (int i = 0; i < 2000; i++) {
    int32_t st = syn_open((const uint8_t*)"my-channel", &opts, &opener);
    if (st == SYN_OK)
        break;
    if (st != SYN_NOT_FOUND)
        break;                        /* 其它错误不要重试 */
    Sleep(5);
}
```

- 一段只能被成功打开一次；第二次 `syn_open` 返回 `SYN_BAD_STATE`。
- 库不检测对端退出，也不提供段内重置：对端退出后 `syn_destroy` 并重建段（同名重建前必须释放旧句柄）。
- 完整可运行示例见 `samples/SignalScope/`：`run.ps1` 会跑四场会话（C#↔C#、C#↔C、C↔C#、C↔C）。

---

## 6 常见返回码速查

| 状态码 | 含义 | 处置 |
| --- | --- | --- |
| `SYN_EMPTY` | 读环暂无指令 | 退避后重试 |
| `SYN_FULL` | 环内空间不足；或加片超过上限 | 设计问题 / 容量上限，**不是背压信号** |
| `SYN_PAYLOAD_TOO_LARGE` | 载荷超单帧上限、超单块容量，或目标缓冲区不足 | 拆小 / 增大 `ring_bytes` 或 `region_bytes` / 换大缓冲区 |
| `SYN_NO_PAGE` | 无可用空间且未开启自动加片 | 释放记录 / `auto_grow = 1` / 持久片 |
| `SYN_NO_REGION` | 引用的片尚未映射或不存在 | 稍后重试 |
| `SYN_BAD_STATE` | 段已释放、打开方已被认领、记录已失效、批次无效 | 丢弃引用；必要时重建段 |
| `SYN_INVALID_ARGUMENT` | 参数非法（空名字、空句柄、保留 opcode、越权归还等） | 修正调用 |
| `SYN_NOT_FOUND` / `SYN_BAD_MAGIC` / `SYN_BAD_VERSION` | 打开失败：段不存在 / 魔数不符 / 版本不符 | 先建段或重试 / 放弃 / 升级调用方 |
