# Synchrotron C 接口（API — C ABI）

> 定位：**C ABI 接口文档（使用者看）**，只记录「不读文档就会用错」的公开契约。按「类型 → 成员」组织：
> 签名 / 作用 / 参数 / 返回 / 注意 / 示例。
> 头文件：`samples/SignalScope/SignalScope.C/synchrotron.h`（含布局 `_Static_assert` 自检）。
> 首次上手见 [`../Guide/QUICKSTART_C.md`](../Guide/QUICKSTART_C.md)（C）与
> [`../Guide/QUICKSTART_Node.md`](../Guide/QUICKSTART_Node.md)（Node.js）；跨进程字节布局见
> [`../Guide/MEMORY_CONTRACT.md`](../Guide/MEMORY_CONTRACT.md) §1。

## 模块概述

| 成员 | 作用 |
| --- | --- |
| `syn_handle` | 一段共享内存本地视图的不透明句柄（`void*`） |
| `syn_options` | 段参数（创建 / 打开预期），24 B |
| `syn_record_ref` | 一条记录的位置与代数，16 B，可直接放进指令载荷 |
| `syn_record_view` | 记录零拷贝视图，32 B |
| `syn_abi_info` | ABI 自检信息（版本、结构体尺寸、指针宽度、字节序），32 B |
| `syn_status` | 所有返回值统一的状态码 |
| `syn_role` | 本进程角色：`SYN_ROLE_CREATOR` / `SYN_ROLE_OPENER` |

## 共性契约（所有函数共享，后续条目不再重复）

- **调用约定**：x64 平台只有一个调用约定（`__cdecl`）；符号名无修饰、无前导下划线。
- **不抛异常，用返回值表达结果**：除 `syn_destroy`（返回 `void`）外，所有函数返回 `int32_t`
  （`syn_status` 取值）；失败时输出参数保持 `0` / 未定义，勿读取。
- **句柄**：`syn_handle` 是不透明指针，不要解引用；**非线程安全**，同一句柄只在一个线程使用。
  只能对 `syn_create` / `syn_open` 返回的句柄调用 `syn_destroy`，且每个句柄只能销毁一次；
  销毁之后该句柄的其它调用返回 `SYN_INVALID_ARGUMENT`。
- **空句柄**：除 `syn_destroy`（安全返回）外，句柄为 `NULL` 一律返回 `SYN_INVALID_ARGUMENT`。
- **字符串**：`const uint8_t*`、UTF-8、NUL 结尾；只在调用期间有效，库不保留指针。
- **布尔**：跨边界一律用 `int32_t`（`0` / `1`），**不要用 `_Bool`**（1 字节，与 32 位边界不一致）。
- **数组 / 缓冲区**：`(指针, 长度)` 成对；长度为 0 时指针可为 `NULL`；长度为负返回 `SYN_INVALID_ARGUMENT`。
- **内存所有权**：
  - `syn_record_view.pointer` 指向共享内存，**不归调用方释放**；批次释放、记录归还、`syn_compact`、
    `syn_destroy` 或对端重建段后失效。
  - `syn_read_command` 的 `destination` / `syn_write_command` 的 `payload` 归调用方，库不保留。
- **两侧写法相同**：每侧只读写自己的写环 / 读环（创建方写环 0 读环 1，打开方写环 1 读环 0），
  `syn_write_command` 总写本侧写环、`syn_read_command` 总读本侧读环。
- **库不解析 opcode**：除保留的 `SYN_SKIP_OPCODE` 外含义由调用方约定；库不做请求-响应配对，
  也不提供等待循环。
- **库不检测对端退出**：对端退出即由调用方 `syn_destroy` 并重建段。
- **必须释放**：用完调用 `syn_destroy()`；每次会话使用唯一段名。

---

## §1 常量

头文件直接定义，与 `MEMORY_CONTRACT.md` §1.5 一致：

| 名称 | 值 | 说明 |
| --- | ---: | --- |
| `SYN_MAGIC` | `0x434E5953` | 头页魔数（ASCII `SYNC` 小端） |
| `SYN_VERSION_MAJOR` / `SYN_VERSION_MINOR` | `1` / `0` | 版本 |
| `SYN_HEADER_BYTES` | `512` | 头页字节数 |
| `SYN_BLOCK_HEADER_BYTES` | `8` | 块头字节数 |
| `SYN_BLOCK_ALIGNMENT` | `16` | 块起点对齐 |
| `SYN_RING_CONTROL_BYTES` | `128` | 环指针区字节数 |
| `SYN_FRAME_HEADER_BYTES` / `SYN_FRAME_ALIGNMENT` | `8` / `8` | 帧头与帧对齐 |
| `SYN_SKIP_OPCODE` | `0xFFFFFFFE` | 保留 opcode，禁止使用 |
| `SYN_OPTION_ALIGNMENT` | `64` | 选项对齐粒度 |
| `SYN_ABI_VERSION` | `1` | 当前 C ABI 导出面的版本号（`syn_abi_info.abi_version`） |
| `SYN_ABI_ENDIAN_LITTLE` | `1` | 小端标记（`syn_abi_info.endianness`） |
| `SYN_DEFAULT_RING_BYTES` | `16384` | 默认每环缓冲 |
| `SYN_DEFAULT_REGION_BYTES` | `262144` | 默认数据片字节数 |

---

## §2 syn_status

`0` 为成功，非 `0` 为失败原因。数值与托管侧状态码一致。

| 值 | 名称 | 触发 |
| ---: | --- | --- |
| 0 | `SYN_OK` | 成功 |
| 1 | `SYN_EMPTY` | 读环暂无指令；退避后重试 |
| 2 | `SYN_FULL` | 环内空间不足；或加片超过 `max_total_bytes`（不是背压信号） |
| 3 | `SYN_BAD_MAGIC` | 目标不是本库的段 |
| 4 | `SYN_BAD_VERSION` | 主版本不符 |
| 5 | `SYN_PAYLOAD_TOO_LARGE` | 载荷超单帧上限、超单块容量，或目标缓冲区不足 |
| 6 | `SYN_INVALID_ARGUMENT` | 参数非法：名字为空、选项非法、`opcode == SYN_SKIP_OPCODE`、引用非法、越权归还、空句柄、打开参数不符 |
| 7 | `SYN_NO_PAGE` | 无可用空间且未开启自动加片，或加片失败 |
| 8 | `SYN_BAD_STATE` | 段已释放、打开方已被认领、记录已失效、批次句柄无效或已释放 |
| 9 | `SYN_NOT_FOUND` | 段不存在或尚未就绪；先建段或稍后重试 |
| 10 | `SYN_NO_REGION` | 引用的片尚未映射、不存在或未就绪 |

---

## §3 syn_role

| 值 | 名称 | 说明 |
| ---: | --- | --- |
| 0 | `SYN_ROLE_CREATOR` | `syn_create` 得到 |
| 1 | `SYN_ROLE_OPENER` | `syn_open` 得到 |

---

## §4 syn_options

```c
typedef struct syn_options {
    int32_t  ring_bytes;        /* 每个环的缓冲字节数，默认 16384，归一化对齐到 64 */
    int32_t  region_bytes;      /* 数据片总字节数，默认 262144，归一化对齐到 64 */
    int32_t  main_data_bytes;   /* 主片创建方数据区，默认 0，归一化对齐到 64 */
    int32_t  auto_grow;         /* 0 = false（默认），1 = true；本地行为选项，不写入段 */
    uint64_t max_total_bytes;   /* 数据片总字节上限，默认 0 = 不限；初始化后不变 */
} syn_options;
```

- 布局：`sizeof == 24`，`auto_grow` 偏移 12，`max_total_bytes` 偏移 16（头文件有 `_Static_assert`）。
- `auto_grow` 只影响本侧是否自动新增临时片；**不写入段**，打开方通过 `syn_open` 得到的值恒为 0。

### syn_default_options 填充默认值

- 签名：`int32_t syn_default_options(syn_options* out)`
- 返回：`SYN_OK`；`out` 为空返回 `SYN_INVALID_ARGUMENT`。

### syn_options_is_valid 参数是否在范围内

- 签名：`int32_t syn_options_is_valid(const syn_options* options)`
- 返回：`1` 合法 / `0` 非法（`NULL` 也返回 `0`）；不检查 `max_total_bytes`，不做对齐。

### syn_normalize_options 归一化参数

- 签名：`int32_t syn_normalize_options(const syn_options* input, syn_options* output)`
- 作用：各字节数向上对齐到 64；`max_total_bytes`、`auto_grow` 原样保留。
- 返回：`SYN_OK`；任一指针为空返回 `SYN_INVALID_ARGUMENT`。

---

## §5 syn_record_ref

```c
typedef struct syn_record_ref {
    uint32_t region_index;   /* 片号，数据片从 1 起，主片为 0 */
    int32_t  offset;         /* 块起点相对片基址的偏移，16 字节对齐 */
    int32_t  length;         /* 载荷字节数 */
    uint32_t generation;     /* 块代数；0 表示空闲或未初始化 */
} syn_record_ref;
```

- 布局：`sizeof == 16`，与指令载荷里的 16 B 序列化布局逐字节一致，可直接 `memcpy` 进载荷。
- `generation == 0` 表示空引用（`default` 即空引用）。

### syn_record_ref_is_empty 是否为空引用

- 签名：`int32_t syn_record_ref_is_empty(const syn_record_ref* record)`
- 返回：`1` 空（`NULL` 也返回 `1`）/ `0` 非空。

---

## §6 syn_record_view

```c
typedef struct syn_record_view {
    uint8_t*       pointer;   /* 载荷起点，指向共享内存 */
    syn_record_ref record;    /* 关联引用 */
    int32_t        length;    /* 载荷字节数 */
    int32_t        _reserved; /* 4 B 尾部填充，勿读 */
} syn_record_view;
```

- 布局：`sizeof == 32`，`record` 偏移 8，`length` 偏移 24。
- 视图直接指向共享内存：批次释放、记录归还、`syn_compact`、`syn_destroy` 后不得继续使用。
- 与托管侧 `RecordView` 同布局；边界不做任何转换。

---

## §7 生命周期

### syn_create 创建一段命名共享内存

- 签名：`int32_t syn_create(const uint8_t* name, const syn_options* options, syn_handle* out_handle)`
- 作用：创建并初始化一段新的命名共享内存；只创建主片，不预创建数据片。
- 参数：`name` UTF-8 NUL 结尾段名；`options` 可为 `NULL`（默认值）；`out_handle` 成功时的句柄。
- 返回：
  - `SYN_OK`：成功；`*out_handle` 为有效句柄。
  - `SYN_INVALID_ARGUMENT`：`name` 为空或全空白；`options` 非法；`out_handle` 为 `NULL`。
  - `SYN_BAD_STATE`：同名段已存在，或系统拒绝创建。
- 注意：成功时 `role == SYN_ROLE_CREATOR`、`mapped_region_count == 1`、`owned_region_count == 0`、
  `allocated_bytes == 0`、`opener_pid == 0`。

### syn_open 打开既有段并认领对端位置

- 签名：`int32_t syn_open(const uint8_t* name, const syn_options* expected_options, syn_handle* out_handle)`
- 作用：打开已存在的段并认领对端位置（握手）；不预先映射数据片，首次 `syn_get_record` 时按需映射。
- 参数：`expected_options` 可为 `NULL`（不比对）；非 `NULL` 时归一化后比较 `ring_bytes` 与 `region_bytes`
  （不比较 `main_data_bytes`、`max_total_bytes`、`auto_grow`）。
- 返回：
  - `SYN_OK`：成功。
  - `SYN_INVALID_ARGUMENT`：`name` 为空；预期参数与段不符；或段信息与预期布局不符。
  - `SYN_NOT_FOUND`：段不存在，或尚未就绪（创建方尚未完成初始化）。
  - `SYN_BAD_MAGIC` / `SYN_BAD_VERSION`：不是本库的段 / 版本不符。
  - `SYN_BAD_STATE`：该段已有打开方认领（一段只能被成功打开一次）。
- 注意：成功时 `options` 由段信息还原，`auto_grow` 恒为 `0`。

### syn_destroy 释放本地映射与句柄

- 签名：`void syn_destroy(syn_handle handle)`
- 作用：解除本实例持有的全部本地共享内存映射并释放句柄；对 `NULL` 安全返回。
- 注意：释放后该句柄的其它调用返回 `SYN_INVALID_ARGUMENT`；已取得的 `syn_record_view` 不得再使用。

---

## §8 属性

所有属性函数形态一致：`int32_t syn_get_xxx(syn_handle handle, T* out)`；
句柄或 `out` 为空返回 `SYN_INVALID_ARGUMENT`，成功返回 `SYN_OK` 并写入 `*out`。

| 函数 | 输出类型 | 作用 |
| --- | --- | --- |
| `syn_get_role` | `int32_t` | 本实例角色（`syn_role` 取值） |
| `syn_get_options` | `syn_options` | 本机参数；打开方由段信息还原，`auto_grow` 恒为 0 |
| `syn_get_alive` | `int32_t` | 未销毁为 1；销毁后为 0 |
| `syn_get_mapped_region_count` | `int32_t` | 已映射片数（含主片与已映射的对端片）；创建/打开后为 1 |
| `syn_get_ring_bytes` | `int32_t` | 每个环的缓冲字节数 |
| `syn_get_opener_pid` | `uint32_t` | 已认领的打开方 PID；0 表示尚无（创建方据此判断对端已出现） |
| `syn_get_max_total_bytes` | `uint64_t` | 数据片总字节上限（0 不限） |
| `syn_get_allocated_bytes` | `uint64_t` | 当前已创建数据片总字节数（不含主片） |
| `syn_get_owned_region_count` | `int32_t` | 本进程拥有的数据片数（不含主片与主片数据区） |
| `syn_get_write_free_bytes` | `int32_t` | 本侧写环剩余可写字节数 |
| `syn_get_write_pending_bytes` | `int32_t` | 本侧写环待读字节数 |
| `syn_get_read_pending_bytes` | `int32_t` | 本侧读环待读字节数 |
| `syn_get_max_payload_bytes` | `int32_t` | 单帧载荷上限（默认 `16368`） |

---

## §9 指令环

### syn_write_command 写入一条指令

- 签名：`int32_t syn_write_command(syn_handle handle, uint32_t opcode, const uint8_t* payload, int32_t payload_length)`
- 作用：向本侧写环写入一帧变长指令；载荷原样拷贝，写入即发布。空载荷合法（`payload == NULL`、
  `payload_length == 0`）。
- 返回：`SYN_OK`；`SYN_FULL`（环内空间装不下整帧，**不是背压信号**）；
  `SYN_PAYLOAD_TOO_LARGE`（超 `syn_get_max_payload_bytes`）；`SYN_INVALID_ARGUMENT`（`opcode == SYN_SKIP_OPCODE`、
  `payload_length < 0`、长度为负或非零长度但指针为空、空句柄）；`SYN_BAD_STATE`（段已释放）。
- 注意：写入不要求对端已认领，对端晚些读取仍可收到。

### syn_peek_command 预览下一条指令

- 签名：`int32_t syn_peek_command(syn_handle handle, uint32_t* out_opcode, int32_t* out_payload_length)`
- 作用：预览本侧读环下一条指令，**不推进读指针**。
- 返回：`SYN_OK`；`SYN_EMPTY`；`SYN_BAD_STATE`（段已释放或环内帧损坏）；
  `SYN_INVALID_ARGUMENT`（空句柄或输出指针为空）。
- 注意：遇到跳过标记自动跳过并继续寻找下一帧。

### syn_read_command 读取下一条指令

- 签名：`int32_t syn_read_command(syn_handle handle, uint8_t* destination, int32_t destination_length, uint32_t* out_opcode, int32_t* out_payload_length)`
- 作用：把下一条指令的载荷拷到 `destination`，返回 opcode 与载荷长度，并推进读指针。
- 返回：`SYN_OK`；`SYN_EMPTY`；
  `SYN_PAYLOAD_TOO_LARGE`（`destination_length` 小于载荷长度，且**读指针不推进**，换大缓冲区可再次读取同一条）；
  `SYN_BAD_STATE`；`SYN_INVALID_ARGUMENT`。
- 注意：`destination_length == 0` 时若下一条载荷为空则成功，否则返回 `SYN_PAYLOAD_TOO_LARGE`。

---

## §10 批次与记录

### syn_begin_batch 开启一个批次

- 签名：`int32_t syn_begin_batch(syn_handle handle, uint32_t* out_batch_id)`
- 作用：开启一个新的本地批次；成功时 `*out_batch_id != 0`。批次纯本地，不进入共享内存。
- 返回：`SYN_OK`；`SYN_BAD_STATE`（段已释放）；`SYN_INVALID_ARGUMENT`（空句柄或输出指针为空）。
- 注意：同一句柄可并存多个批次；`syn_batch_is_empty(batch_id)` 判断是否为 0（`0` 恒为无效）。

### syn_rent_batch 在批次内租用记录

- 签名：`int32_t syn_rent_batch(syn_handle handle, uint32_t batch_id, int32_t payload_bytes, syn_record_ref* out_record, syn_record_view* out_view)`
- 作用：在批次内租用 `payload_bytes` 字节的记录，返回引用与可写视图；记录记入该批次，随 `syn_release_batch` 整批回收。
- 返回：`SYN_OK`；`SYN_INVALID_ARGUMENT`（`payload_bytes <= 0`、输出指针为空、空句柄）；
  `SYN_PAYLOAD_TOO_LARGE`（超单块最大载荷）；`SYN_NO_PAGE`（无可用空间且未开启自动加片，或加片失败）；
  `SYN_FULL`（自动加片会超过 `max_total_bytes`）；`SYN_BAD_STATE`（段已释放、批次句柄无效或已释放）。
- 注意：
  - **只从临时片中分配**，不会选中持久片或主片数据区。
  - `auto_grow == 1` 时无洞会自动新增临时片；批次内新建的片释放时**只记录不销毁**。
  - 写入内容直接写 `out_view->pointer`（长度 `out_view->length`）。

### syn_release_batch 整批回收

- 签名：`int32_t syn_release_batch(syn_handle handle, uint32_t batch_id)`
- 作用：回收该批次内仍有效的全部记录；已失效或已复用的引用被跳过。重复调用返回 `SYN_OK`（幂等）。
- 返回：`SYN_OK`；`SYN_BAD_STATE`（段已释放；批次句柄为 0、未知或属于其他实例）；
  `SYN_INVALID_ARGUMENT`（空句柄）。
- 注意：释放后旧 `syn_record_ref` 失效（`syn_get_record` / `syn_release_record` 返回 `SYN_BAD_STATE`）；
  已释放批次再传给 `syn_rent_batch` 返回 `SYN_BAD_STATE`。

### syn_rent 手动租用记录（无批次）

- 签名：`int32_t syn_rent(syn_handle handle, int32_t payload_bytes, syn_record_ref* out_record, syn_record_view* out_view)`
- 作用：在本侧拥有的所有片（临时片 + 持久片 + 主片数据区，若有）中租用一块记录；不记入批次，
  归还完全由 `syn_release_record` 决定。
- 返回：同 `syn_rent_batch`（但批次相关错误不存在）。
- 注意：持久片内的块必须用本函数租用并逐块 `syn_release_record` 归还。

### syn_get_record 读取一条记录

- 签名：`int32_t syn_get_record(syn_handle handle, const syn_record_ref* record, syn_record_view* out_view)`
- 作用：按引用定位记录；若 `record->region_index` 尚未映射，会按需映射该数据片（对端片或本侧片）；
  返回连续只读视图。
- 返回：
  - `SYN_OK`：`out_view->length == record->length`、`out_view->pointer` 指向载荷起点。
  - `SYN_NO_REGION`：引用的片尚未映射、不存在或尚未就绪。
  - `SYN_INVALID_ARGUMENT`：引用参数非法（`length <= 0`、`offset < 0`、`offset % 16 != 0`、块超出所在片范围）。
  - `SYN_BAD_STATE`：记录已失效（已归还、已复用、代数或长度不符），或段已释放。
  - `SYN_BAD_MAGIC` / `SYN_BAD_VERSION`：映射的数据片与段布局不符。
- 注意：空引用（`length == 0`）→ `SYN_INVALID_ARGUMENT`；伪造片号 → `SYN_NO_REGION`；
  伪造代数、长度或指向载荷内部 → `SYN_BAD_STATE`。

### syn_release_record 手动归还一条记录

- 签名：`int32_t syn_release_record(syn_handle handle, const syn_record_ref* record)`
- 作用：归还本进程拥有的块（**只有块的属主可以归还**）。
- 返回：`SYN_OK`（之后该引用的 `syn_get_record` 返回 `SYN_BAD_STATE`）；
  `SYN_INVALID_ARGUMENT`（片不属于本实例、引用参数非法、空句柄、指针为空）；
  `SYN_BAD_STATE`（重复归还、记录已失效，或段已释放）。
- 注意：对端持有的引用调用本函数返回 `SYN_INVALID_ARGUMENT`。

---

## §11 持久片与压缩

### syn_add_persistent_region 申请一片持久片

- 签名：`int32_t syn_add_persistent_region(syn_handle handle)`
- 作用：手动申请一片新的持久数据片（属主为本进程）。
- 返回：`SYN_OK`（`owned_region_count` 加 1、`allocated_bytes` 加 `region_bytes`）；
  `SYN_FULL`（加片会超过 `max_total_bytes`，不创建）；
  `SYN_BAD_STATE`（段已释放或片创建失败，失败时 `allocated_bytes` 不变）；
  `SYN_INVALID_ARGUMENT`（空句柄）。
- 注意：不依赖 `auto_grow`；持久片不参与自动加片、批次回收、压缩销毁；
  其块用 `syn_rent` 租用并逐块 `syn_release_record` 归还。打开方同样可以调用。

### syn_compact 手动压缩

- 签名：`int32_t syn_compact(syn_handle handle)`
- 作用：销毁本侧**完全空闲**的临时数据片，并从 `allocated_bytes` 扣除对应字节数。
- 返回：`SYN_OK`（没有可销毁的片也返回 `SYN_OK`）；`SYN_BAD_STATE`（段已释放）；
  `SYN_INVALID_ARGUMENT`（空句柄）。
- 注意：主片与持久片永不参与；只处理本侧自己的片；销毁的片号不复用；
  压缩后旧引用的 `syn_get_record` 返回 `SYN_NO_REGION` 或 `SYN_BAD_STATE`。

---

## §12 ABI 自检与记录拷贝

### syn_abi_info ABI 自检信息

```c
typedef struct syn_abi_info {
    uint32_t struct_size;       /* sizeof(syn_abi_info)，32 */
    uint32_t abi_version;       /* SYN_ABI_VERSION */
    uint32_t options_size;      /* sizeof(syn_options)，24 */
    uint32_t record_ref_size;   /* sizeof(syn_record_ref)，16 */
    uint32_t record_view_size;  /* sizeof(syn_record_view)，32 */
    uint32_t pointer_size;      /* sizeof(void*)，x64 为 8 */
    uint32_t endianness;        /* SYN_ABI_ENDIAN_LITTLE */
    uint32_t _reserved;         /* 恒为 0 */
} syn_abi_info;
```

- 布局：`sizeof == 32`，`abi_version` 偏移 4，`endianness` 偏移 24（头文件有 `_Static_assert`）。
- 用途：FFI 绑定在启动时用它与自身声明的结构体尺寸、版本比对，不一致立即报错，避免静默读错内存。

### syn_get_abi_info 读取 ABI 自检信息

- 签名：`int32_t syn_get_abi_info(syn_abi_info* out)`
- 作用：把当前 DLL 的 ABI 版本、三个结构体尺寸、指针宽度与小端标记写入 `*out`；不依赖句柄，
  可在 `syn_create` / `syn_open` 之前调用。
- 返回：`SYN_OK`；`SYN_INVALID_ARGUMENT`（`out` 为空）。

### syn_get_record_copy 把记录拷贝到调用方缓冲区

- 签名：`int32_t syn_get_record_copy(syn_handle handle, const syn_record_ref* record, uint8_t* destination, int32_t destination_length, int32_t* out_length)`
- 作用：按引用定位记录（与 `syn_get_record` 相同的映射与校验规则），把载荷拷进 `destination`；
  调用方不接触 `syn_record_view` 与裸指针。
- 返回：
  - `SYN_OK`：成功；`*out_length` 为记录字节数，`destination[0..*out_length)` 为载荷。
  - `SYN_PAYLOAD_TOO_LARGE`：`destination_length` 小于记录长度；`*out_length` 已写入所需字节数，
    记录与归属不变，换大缓冲区可再次调用。
  - 其它错误同 `syn_get_record`（`SYN_NO_REGION`、`SYN_BAD_STATE`、`SYN_BAD_VERSION` 等）；
    `SYN_INVALID_ARGUMENT`（`record` / `out_length` 为空、空句柄、`destination_length < 0`、
    或长度非零但 `destination` 为空）。
- 注意：本函数只读取并拷贝，**不改变记录归属**，不隐含归还；仍由租用方通过 `syn_release_batch` /
  `syn_release_record` 回收。

---

## 常见组合用法

```c
#include <string.h>
#include "synchrotron.h"

const uint8_t* name = (const uint8_t*)"my-channel";
syn_options opts;
syn_default_options(&opts);

syn_handle ch = NULL;
if (syn_create(name, &opts, &ch) != SYN_OK)
    return 1;

// 另一端：syn_open(name, &opts, &opener)

// 指令
const uint8_t payload[3] = { 1, 2, 3 };
syn_write_command(ch, 100u, payload, 3);

uint8_t buf[64];
uint32_t opcode = 0;
int32_t length = 0;
if (syn_read_command(ch, buf, (int32_t)sizeof(buf), &opcode, &length) == SYN_OK)
{
    /* 使用 buf[0..length) 与 opcode */
}

// 记录：批次租用 -> 写 -> 发送 16 B 引用 -> 整批释放
uint32_t batch = 0;
syn_begin_batch(ch, &batch);
syn_record_ref rec;
syn_record_view view;
if (syn_rent_batch(ch, batch, 4096, &rec, &view) == SYN_OK)
{
    memset(view.pointer, 0, (size_t)view.length);
    uint8_t ref_payload[16];
    memcpy(ref_payload, &rec, 16);
    syn_write_command(ch, 1u, ref_payload, 16);
}
syn_release_batch(ch, batch);

syn_destroy(ch);
```
