# Synchrotron C ABI — Node.js 快速上手（QUICKSTART — Node.js）

> 面向在 Node.js / Electron 主进程里直接调用 `Synchrotron.Native.dll` 的工程。
> 接口、结构体布局与返回码以 [`../Api/API_CABI.md`](../Api/API_CABI.md) 和
> [`../../samples/SignalScope/SignalScope.C/synchrotron.h`](../../samples/SignalScope/SignalScope.C/synchrotron.h) 为准。
> 首次上手先读 [`QUICKSTART_C.md`](QUICKSTART_C.md)。

## 1 需要什么

| 项 | 说明 |
| --- | --- |
| 运行平台 | Windows x64；DLL 是 x64 C ABI 共享库 |
| Node / Electron | 必须是 x64 进程；Electron 在主进程、`utilityProcess` 或 worker 线程里调用，**渲染进程**不要直接加载 DLL |
| FFI | 本机 Node 没有内置 FFI；用 `koffi`（`npm install koffi`）。已验证：Node `v24.22.3` + koffi `3.1.1`（win32-x64 预编译） |
| 库产物 | `bin\Synchrotron.Native.dll`；Node 用不到 `.lib`，只要 DLL |
| 头文件 | `samples/SignalScope/SignalScope.C/synchrotron.h`（照它声明结构体与函数） |

DLL 放在脚本同目录或绝对路径加载；它是普通 x64 C ABI 共享库，不是 Node 原生扩展（N-API addon），不需要 `node-gyp` 或 Electron ABI 重建。
DLL 的位数/架构必须与 Node 进程一致；调用前先用下面的最小示例确认本机加载成功。

第 3.5 节的 `syn_get_abi_info`、`syn_get_record_copy` 是当前 ABI 的追加导出；若 `lib.func` 声明时报找不到符号，说明所用 DLL 是较早的构建产物，用当前源码重新构建即可。

## 2 最小可运行示例（同一进程创建方与打开方互发指令）

保存为 `quickstart.cjs`，和 `Synchrotron.Native.dll` 放在同一目录，`node quickstart.cjs`：

```js
'use strict'

const koffi = require('koffi')
const path = require('node:path')

const lib = koffi.load(path.join(__dirname, 'Synchrotron.Native.dll'))

// syn_options：24 B。auto_grow 是 int32（0/1），max_total_bytes 是 uint64_t。
const Options = koffi.struct('syn_options', {
  ring_bytes: 'int32_t',
  region_bytes: 'int32_t',
  main_data_bytes: 'int32_t',
  auto_grow: 'int32_t',
  max_total_bytes: 'uint64_t',
})

// syn_record_ref：16 B，可直接作为指令载荷的 16 B 字节布局。
const RecordRef = koffi.struct('syn_record_ref', {
  region_index: 'uint32_t',
  offset: 'int32_t',
  length: 'int32_t',
  generation: 'uint32_t',
})

// syn_record_view：32 B；pointer 指向共享内存，_reserved 是尾部填充。
const RecordView = koffi.struct('syn_record_view', {
  pointer: 'uint8_t *',
  record: RecordRef,
  length: 'int32_t',
  _reserved: 'int32_t',
})

// 不透明句柄：void*；输出参数是 syn_handle*，在 koffi 里写成 syn_handle ** + _Out_。
const Handle = koffi.opaque('syn_handle')

const synDefaultOptions = lib.func(
  'int32_t __cdecl syn_default_options(_Out_ syn_options *out)')
const synCreate = lib.func(
  'int32_t __cdecl syn_create(const char *name, const syn_options *options, _Out_ syn_handle **out_handle)')
const synOpen = lib.func(
  'int32_t __cdecl syn_open(const char *name, const syn_options *expected_options, _Out_ syn_handle **out_handle)')
const synGetOpenerPid = lib.func(
  'int32_t __cdecl syn_get_opener_pid(syn_handle *handle, _Out_ uint32_t *out_pid)')
const synWriteCommand = lib.func(
  'int32_t __cdecl syn_write_command(syn_handle *handle, uint32_t opcode, const uint8_t *payload, int32_t payload_length)')
const synReadCommand = lib.func(
  'int32_t __cdecl syn_read_command(syn_handle *handle, _Out_ uint8_t *destination, int32_t destination_length, _Out_ uint32_t *out_opcode, _Out_ int32_t *out_payload_length)')
const synDestroy = lib.func('void __cdecl syn_destroy(syn_handle *handle)')

const SYN_OK = 0
const SYN_EMPTY = 1

function ok(status, what) {
  if (status !== SYN_OK) throw new Error(`${what} failed: syn_status=${status}`)
}

function main() {
  const options = {}
  ok(synDefaultOptions(options), 'syn_default_options')
  options.ring_bytes = 16384
  options.region_bytes = 32768
  options.main_data_bytes = 0
  options.auto_grow = 1
  options.max_total_bytes = 65536n       // 输入用 BigInt 最稳；65536n 在 uint64 范围内

  const name = `synchrotron.node.quickstart.${process.pid}.${Date.now()}`
  let creator = null
  let opener = null

  try {
    const creatorOut = [null]
    ok(synCreate(name, options, creatorOut), 'syn_create')
    creator = creatorOut[0]

    // 打开方：expected_options 非空时只比较归一化后的 ring_bytes / region_bytes。
    const openOpts = { ...options, auto_grow: 0, max_total_bytes: 0n }
    const openerOut = [null]
    ok(synOpen(name, openOpts, openerOut), 'syn_open')
    opener = openerOut[0]

    const pid = [0]
    ok(synGetOpenerPid(creator, pid), 'syn_get_opener_pid')
    console.log('opener pid =', Number(pid[0]))

    // syn_write_command：payload 用 Buffer；空载荷传 null, 0。
    const sent = Buffer.from([1, 2, 3])
    ok(synWriteCommand(creator, 100, sent, sent.length), 'syn_write_command')

    // syn_read_command：目标缓冲区是调用方预分配的 Buffer。
    const destination = Buffer.alloc(64)
    const opcode = [0]
    const length = [0]
    ok(synReadCommand(opener, destination, destination.length, opcode, length), 'syn_read_command')
    const received = destination.subarray(0, Number(length[0]))
    console.log('opcode =', Number(opcode[0]), ', bytes =', [...received])
  } finally {
    // 每个句柄只 destroy 一次；destroy(NULL) 安全；销毁后不能再使用该句柄。
    if (opener) synDestroy(opener)
    if (creator) synDestroy(creator)
  }
}

main()
```

期望输出：

```text
opener pid = 12345
opcode = 100 , bytes = [ 1, 2, 3 ]
```

要点：

- 同一个进程里创建 creator 和 opener 两个句柄即可验证 API；真实跨进程场景见第 5 节。
- 创建方写自己的写环，打开方读自己的读环；不要自己读自己写的环。
- 读环为空返回 `SYN_EMPTY`（不是错误），退避后重试。
- 除 `syn_destroy` 外，所有函数返回 `int32_t`；失败时输出参数保持 0 / 未定义，**先检查返回码再读输出**。

## 3 绑定写法与类型对照

### 3.1 常用函数的 koffi 原型

上面的最小示例已声明生命周期、指令环和一个属性函数；记录相关示例还会用到：

```js
const synBeginBatch = lib.func(
  'int32_t __cdecl syn_begin_batch(syn_handle *handle, _Out_ uint32_t *out_batch_id)')
const synRentBatch = lib.func(
  'int32_t __cdecl syn_rent_batch(syn_handle *handle, uint32_t batch_id, int32_t payload_bytes, _Out_ syn_record_ref *out_record, _Out_ syn_record_view *out_view)')
const synReleaseBatch = lib.func(
  'int32_t __cdecl syn_release_batch(syn_handle *handle, uint32_t batch_id)')
const synRent = lib.func(
  'int32_t __cdecl syn_rent(syn_handle *handle, int32_t payload_bytes, _Out_ syn_record_ref *out_record, _Out_ syn_record_view *out_view)')
const synGetRecord = lib.func(
  'int32_t __cdecl syn_get_record(syn_handle *handle, const syn_record_ref *record, _Out_ syn_record_view *out_view)')
const synReleaseRecord = lib.func(
  'int32_t __cdecl syn_release_record(syn_handle *handle, const syn_record_ref *record)')
const synAddPersistentRegion = lib.func(
  'int32_t __cdecl syn_add_persistent_region(syn_handle *handle)')
const synCompact = lib.func('int32_t __cdecl syn_compact(syn_handle *handle)')
const synGetAllocatedBytes = lib.func(
  'int32_t __cdecl syn_get_allocated_bytes(syn_handle *handle, _Out_ uint64_t *out_bytes)')
const synGetOwnedRegionCount = lib.func(
  'int32_t __cdecl syn_get_owned_region_count(syn_handle *handle, _Out_ int32_t *out_count)')
```

其余导出（属性、`peek_command`、选项校验、归一化等）照 [`API_CABI.md`](../Api/API_CABI.md) 的签名用同样格式声明即可：`int32_t` / `uint32_t` 输出用 `_Out_ int32_t *`，结构体输出用 `_Out_ syn_options *` / `_Out_ syn_record_ref *` / `_Out_ syn_record_view *`。

### 3.2 koffi 特有的写法

| C 侧 | koffi 调用侧 | 说明 |
| --- | --- | --- |
| `syn_options *out` | `_Out_ syn_options *out`，调用时传 `{}` | 没有 `_Out_`（或 `koffi.out()`）C 写回的值不会回到 JS 对象 |
| `syn_handle *out_handle` | `_Out_ syn_handle **out_handle`，调用时传 `[null]` | C 头的 `syn_handle` 本身是 `void*`，所以 koffi 原型写成 `syn_handle **`；句柄是不透明指针，取 `out[0]`；不要当整数运算 |
| `int32_t *out` / `uint32_t *out` | `_Out_ int32_t *out`，调用时传 `[0]` | 取 `out[0]`；`uint32_t` 需要时用 `Number(out[0]) >>> 0` |
| `const uint8_t *name`（UTF-8，NUL 结尾） | 原型写成 `const char *name`，直接传 JS string | `char*` 与 `uint8_t*` 在 x64 ABI 上相同；koffi 负责 UTF-8；只在调用期间有效 |
| `const uint8_t *payload, int32_t len` | 传 `Buffer` 和 `payload.length` | 空载荷用 `null, 0` |
| `uint8_t *destination, int32_t cap` | 原型标 `_Out_ uint8_t *destination`，调用时传预分配的 `Buffer.alloc(cap)` | 必须标 `_Out_`（koffi 数组默认只入不出）；容量不足时 `syn_read_command` 返回 `SYN_PAYLOAD_TOO_LARGE` 且**不推进读指针** |
| `syn_record_ref`（按指针传） | koffi 结构体对象 | 结构和头文件逐字段对齐；16 B 与指令载荷里的序列化布局一致 |
| `void syn_destroy(syn_handle)` | `void __cdecl syn_destroy(syn_handle *handle)` | `void` 返回值；对 `NULL` 安全；只对 create/open 返回的句柄、且只调用一次 |

### 3.3 C 类型 → Node.js 类型

| C 类型 | koffi / Node.js 侧 | 需要转换吗 | 注意 |
| --- | --- | --- | --- |
| `int32_t`、`uint32_t` | number | 一般不用 | 不要用有符号位移处理 `uint32_t` |
| `int64_t`、`uint64_t` | number（能安全表示时）或 BigInt（超出 `Number.MAX_SAFE_INTEGER` 时） | **统一处理** | 输入可写 `65536n`；输出不要假设一定是 number 或一定是 BigInt；`JSON.stringify` 遇 BigInt 会抛错，序列化前按范围转 number / 字符串 |
| `float`、`double` | number | 不用 | C 内存里的 `float` 是 4 B；协议记录要显式按小端写入 |
| 布尔（`int32_t` 0/1） | number | **要** | `syn_options.auto_grow` 用 0/1，不要传 `true/false` 或依赖 1 字节 `_Bool` |
| UTF-8 名称 | JS string | 一般不用 | 只保证调用期间有效；库不保留该指针 |
| 字节数组 | Buffer / Uint8Array | 一般不用 | 注意长度；负长度非法；`Buffer.subarray` 共享底层内存，跨调用时自己确认生命周期 |
| `syn_handle` | koffi opaque 指针值 | 不要转整数 | 不透明 `void*`；非线程安全；销毁后其它调用返回 `SYN_INVALID_ARGUMENT` |
| `syn_options`（输入/输出） | JS 对象 | 输出需 `_Out_` | 布局 24 B：`auto_grow` 在偏移 12，`max_total_bytes` 在偏移 16；`max_total_bytes` 为 0 表示不限 |
| `syn_record_ref` | JS 对象 | 编码为载荷时要手写 16 B 小端 | 布局 16 B：`region_index` u32 @0、`offset` i32 @4、`length` i32 @8、`generation` u32 @12 |
| `syn_record_view` | JS 对象：`{ pointer, record, length, _reserved }` | **要** | 布局 32 B：`pointer` @0、`record` @8、`length` @24、`_reserved` padding @28；`pointer` 指向共享内存 |
| `syn_abi_info` | JS 对象，需 `_Out_` | 一般不用 | 布局 32 B：`struct_size` @0、`abi_version` @4、`options_size` @8、`record_ref_size` @12、`record_view_size` @16、`pointer_size` @20、`endianness` @24、`_reserved` @28 |

### 3.4 编解码 `RecordRef` 与小端载荷

JavaScript 对象没有固定内存布局；不要直接把 `syn_record_ref` 对象当 16 B 载荷传给 C。用 `Buffer` 显式写小端：

```js
function writeRecordRef(buffer, offset, ref) {
  buffer.writeUInt32LE(ref.region_index >>> 0, offset)
  buffer.writeInt32LE(ref.offset, offset + 4)
  buffer.writeInt32LE(ref.length, offset + 8)
  buffer.writeUInt32LE(ref.generation >>> 0, offset + 12)
}

function readRecordRef(buffer, offset = 0) {
  return {
    region_index: buffer.readUInt32LE(offset),
    offset: buffer.readInt32LE(offset + 4),
    length: buffer.readInt32LE(offset + 8),
    generation: buffer.readUInt32LE(offset + 12),
  }
}
```

`Synchrotron` 的属性和指令载荷都是小端。协议层的混合字段记录（例如 SignalScope 的 20 B 测量记录 = `int32` + 4 × `float`）也应照协议文档逐字段 `Buffer.writeInt32LE/writeFloatLE` 写，不能靠 JS 对象直接塞进内存。

### 3.5 追加导出：ABI 自检与记录拷贝

当前 ABI 另有两个追加导出，不改变既有结构体与函数：

```js
// syn_abi_info：32 B，只用于自检，不参与其它调用。
const AbiInfo = koffi.struct('syn_abi_info', {
  struct_size: 'uint32_t',
  abi_version: 'uint32_t',
  options_size: 'uint32_t',
  record_ref_size: 'uint32_t',
  record_view_size: 'uint32_t',
  pointer_size: 'uint32_t',
  endianness: 'uint32_t',
  _reserved: 'uint32_t',
})

const synGetAbiInfo = lib.func(
  'int32_t __cdecl syn_get_abi_info(_Out_ syn_abi_info *out)')
const synGetRecordCopy = lib.func(
  'int32_t __cdecl syn_get_record_copy(syn_handle *handle, const syn_record_ref *record, _Out_ uint8_t *destination, int32_t destination_length, _Out_ int32_t *out_length)')
```

**ABI 自检**：`koffi.load` 之后、创建/打开段之前调用一次，把 DLL 报告的尺寸与 koffi 侧声明比对，不一致立即报错：

```js
const info = {}
ok(synGetAbiInfo(info), 'syn_get_abi_info')
if (info.abi_version !== 1
  || info.options_size !== koffi.sizeof(Options)
  || info.record_ref_size !== koffi.sizeof(RecordRef)
  || info.record_view_size !== koffi.sizeof(RecordView)
  || info.pointer_size !== 8
  || info.endianness !== 1) {
  throw new Error('Synchrotron.Native.dll 与当前绑定不匹配')
}
```

**记录拷贝**：与 `syn_get_record` 语义相同，但把载荷拷进调用方 Buffer，不向业务代码暴露共享内存裸指针：

```js
// 假设 opener 句柄与 incomingRef 已按第 2、4 节准备好。
const SYN_PAYLOAD_TOO_LARGE = 5

const dst = Buffer.alloc(512)
const copyLength = [0]
const st = synGetRecordCopy(opener, incomingRef, dst, dst.length, copyLength)
if (st === SYN_PAYLOAD_TOO_LARGE) {
  // dst 太小：copyLength[0] 是所需字节数；换更大的 Buffer 再调一次，记录仍有效。
  throw new Error(`record does not fit: need ${copyLength[0]} bytes`)
}
if (st !== SYN_OK) throw new Error(`syn_get_record_copy failed: syn_status=${st}`)
const copied = dst.subarray(0, copyLength[0])   // 已拷贝，释放/压缩后仍可用
```

要点：

- `syn_get_abi_info` 不依赖句柄，`out` 为空返回 `SYN_INVALID_ARGUMENT`。
- `syn_get_record_copy` 成功时 `*out_length` 为记录字节数；容量不足返回 `SYN_PAYLOAD_TOO_LARGE` 且 `*out_length` 已写入所需大小；其它失败与 `syn_get_record` 相同（`SYN_NO_REGION`、`SYN_BAD_STATE` 等）。
- 它只读取并拷贝，**不改变记录归属**，不隐含归还；记录仍由租用方通过 `syn_release_batch` / `syn_release_record` 回收。
- 两个导出是当前 ABI 的追加项；较早构建的 DLL 没有这两个符号，`lib.func` 声明时就会失败（见第 1 节与第 7 节）。

## 4 记录：写入、读取与零拷贝视图的生命周期

`syn_record_view.pointer` 指向共享内存，不是可长期持有的 JS 对象。写法是：拿到 view → 在同一个同步调用片段里写入或 `decode` 拷贝 → 之后才 release / compact / destroy。

```js
// 假设 synBeginBatch / synRentBatch / synGetRecord / synReleaseBatch / ok 已按第 3 节定义
const batch = [0]
ok(synBeginBatch(creator, batch), 'syn_begin_batch')
const batchId = Number(batch[0])

const record = {}
const view = {}
ok(synRentBatch(creator, batchId, 512, record, view), 'syn_rent_batch')

// 向共享内存写入 128 个 float32（512 B）；koffi 直接编码进 view.pointer。
const samples = Array.from({ length: 128 }, (_, i) => Math.sin(i / 10))
koffi.encode(view.pointer, 'float', samples, 128)

// 把 16 B 的 RecordRef 发给对端（这里是通用示例；SignalScope 的 FrameReady 是 36 B，见第 6 节）。
const payload = Buffer.alloc(16)
writeRecordRef(payload, 0, record)
ok(synWriteCommand(creator, 1, payload, payload.length), 'write record ref')

// ---- 对端读取 ----
const incoming = Buffer.alloc(64)
const opcode = [0]
const length = [0]
ok(synReadCommand(opener, incoming, incoming.length, opcode, length), 'read record ref')
if (Number(opcode[0]) !== 1 || Number(length[0]) < 16) throw new Error('unexpected payload')

const incomingRef = readRecordRef(incoming, 0)
const peerView = {}
ok(synGetRecord(opener, incomingRef, peerView), 'syn_get_record')

// 立即拷贝：decode 返回 JS 数组；此后即使对端释放批次，这份数据仍然独立可用。
const copied = Array.from(koffi.decode(peerView.pointer, 'float', 128))
console.log(copied[0], copied[1], peerView.length)

// 同进程：读完即可释放；跨进程须等对端回执（见第 5、6 节）。释放后 view.pointer / peerView.pointer 都不能再用。
ok(synReleaseBatch(creator, batchId), 'syn_release_batch')
```

要点：

- `view.pointer` / `peerView.pointer` 在 `syn_release_batch`、`syn_release_record`、`syn_compact`、`syn_destroy` 或对端重建段后失效；**不要跨 `await`、跨帧保存指针**。
- `koffi.encode(ptr, 'float', values, count)` 写原生内存；`koffi.decode(ptr, 'float', count)` 解成 JS 数组（拷贝）。需要字节视图时也可以立即解码成 Buffer/数组再交给业务层。
- 只有本进程租用的记录才能 `syn_release_record`；二次归还会返回 `SYN_BAD_STATE`，不要重试。
- 读方只读的记录（例如 FrameReady 指向的 Source 数据）由写方在收到回执后整批回收；读方不要越权释放。
- 大流量/高频场景若需要减少 JS 数组分配，可在同一模式上把整条记录解成 `Buffer` / `Float32Array`（整块拷贝），但仍遵守“先拷贝、后释放”。
- 不想接触裸指针时，可用 3.5 节的 `syn_get_record_copy` 直接把记录拷进调用方 `Buffer`，语义与 `syn_get_record` 相同。
- 跨进程时，写方必须等读方回执后再 `syn_release_batch`（见第 6 节的 `FrameConsumed`）；上面的同进程示例连续释放，不可直接套用到跨进程。

## 5 轮询、线程与跨进程

### 5.1 同一句柄固定在同一个线程

库的句柄**非线程安全**，同一句柄必须只在同一个线程/worker 使用；不要用线程池把同一个 handle 的调用分散到多个线程。推荐两种结构：

- **Node 主进程单线程**：所有 `syn_*` 调用放在一个事件循环里，用定时器/异步循环轮询，不写阻塞 `while` 忙等。
- **worker 线程或 Electron `utilityProcess`**：由它独占句柄和所有调用；主线程/渲染进程只接收已经拷贝好的数据（例如统计值、波形数组）。Electron 渲染进程通常不具备加载本机 DLL 的条件，不要在渲染进程里 `koffi.load`。

### 5.2 用定时器/异步轮询，不要卡住事件循环

库没有等待循环，`syn_read_command` 在空读环时立即返回 `SYN_EMPTY`。不要用 `while (!ready) {}` 占满 CPU；在 Node 里用 `setTimeout` / `setInterval` 或 `await sleep(...)`：

```js
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms))

async function pollCommands(handle, onCommand) {
  // 至少大于 syn_get_max_payload_bytes() 默认 16368 B；不要用 64 B 的短缓冲去读未知载荷。
  const buffer = Buffer.alloc(32 * 1024)
  for (;;) {
    for (;;) {
      const opcode = [0]
      const length = [0]
      const st = synReadCommand(handle, buffer, buffer.length, opcode, length)
      if (st === SYN_EMPTY) break
      if (st !== SYN_OK) throw new Error(`syn_read_command failed: syn_status=${st}`)
      // 在回调里立即处理/拷贝载荷；buffer 会被下一次调用复用。
      onCommand(Number(opcode[0]) >>> 0, buffer.subarray(0, Number(length[0])))
    }
    await sleep(5)   // 5–10 ms 退避足够；按业务延迟要求调整
  }
}
```

- `read_command` 的 destination 是调用方 buffer，载荷会被拷贝进去；不要把 `buffer.subarray()` 传给异步逻辑长期持有，除非立刻 `Buffer.from()` 拷贝。
- 如果返回 `SYN_PAYLOAD_TOO_LARGE`，换更大的缓冲区再读同一条指令；该情况下读指针不推进。
- 对端退出库不检测；等待回执要用自己的超时（示例 View 等 Shutdown `Reply` 3 秒、其它等待 20 秒）。超时后 `syn_destroy` 并重建段。

### 5.3 两个进程一起跑

先启动哪个都行：

- **创建方**：`syn_create` 后轮询 `syn_get_opener_pid`，`pid != 0` 表示打开方已认领。
- **打开方**：轮询 `syn_open`；只有 `SYN_NOT_FOUND` 重试，`SYN_BAD_STATE`（已被认领）等其它错误直接失败。
- 每次会话使用唯一段名；一段只能被成功打开一次。
- 对端退出后，释放本侧全部旧句柄再重建段；同名重建前必须销毁旧句柄。库不会帮你检测对端退出或重置段。

```js
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms))

// 打开方等待段就绪（仅重试 SYN_NOT_FOUND）
const SYN_NOT_FOUND = 9
let opener = null
const deadline = Date.now() + 20_000
while (Date.now() < deadline) {
  const out = [null]
  const st = synOpen(name, openOpts, out)
  if (st === SYN_OK) { opener = out[0]; break }
  if (st !== SYN_NOT_FOUND) throw new Error(`syn_open failed: syn_status=${st}`)
  await sleep(100)
}
if (!opener) throw new Error('等待 Source 超时')
```

## 6 和仓库里的 SignalScope 示例互通

Node 调用库不需要依赖 SignalScope 协议；但如果要和 `samples/SignalScope` 的 C#/C 参考实现互通，按 [`samples/SignalScope/README.md`](../../samples/SignalScope/README.md) 的协议 v1：

- 先构建示例（`artifacts/` 不入库；C# 两端需要 .NET 11 SDK，C 版需要 gcc）：

  ```powershell
  pwsh -NoProfile -File samples\SignalScope\build.ps1
  ```

- 再手动起一个对端（C 版，任选 Source/View）：

  ```powershell
  samples\SignalScope\artifacts\c\SignalScope.C.exe --role source --name synchrotron.signalscope.demo
  ```

- Node 侧用 `syn_open` 打开同一个段名（或以 `syn_create` 当 Source），读/写自己的读环/写环。
- 指令载荷全部小端：`FrameReady` 36 B = `int32 seq` + 2 × 16 B `RecordRef`（通道 A、B），`FrameConsumed` 4 B，`SetGain` 4 B，`MeasurementReady` 16 B，`Shutdown` 空，`Reply` 8 B `int64`。
- 读 `FrameReady` 后用 `syn_get_record`（或 `syn_get_record_copy`）读两个 512 B 记录（各 128 个 float32），立即拷贝并回 `FrameConsumed(seq)`；写方收到回执后再 `syn_release_batch`。
- 角色分工：
  - **Node 当 View**：每帧回 `FrameConsumed`（Source 一次只在途一帧，不回就没有下一帧）；第 3 帧在持久片写 20 B 测量记录并发 `MeasurementReady`，收到 `Reply` 后 `syn_release_record`；第 12 帧发 `SetGain(150)`；第 30 帧发 `Shutdown` 并等 `Reply`。
  - **Node 当 Source**：收 `FrameConsumed` 后 `syn_release_batch`；收 `MeasurementReady` 后读记录并回 `Reply(1)`；收 `Shutdown` 回 `Reply(1)` 并结束会话。
- 完整剧本见示例 README 与 `SignalScope.C/main.c`；两端各自打印 `all checks passed` 即通过。
- 示例的 C# 端需要 .NET 11 运行时；在只有 Node.js 的机器上如需自动找对端，可自己用子进程启动 C 版示例或任意实现同协议的进程。

## 7 常见坑

- **忘记 `_Out_`**：结构体/基本类型输出没有 `_Out_` 时不回写；句柄输出要用 `_Out_ syn_handle **` 并传 `[null]`。
- **BigInt 进 JSON**：`uint64_t` 输出在大值上可能是 BigInt；`JSON.stringify` 会抛错。序列化前统一转 number/字符串，转换前确认不超过安全范围。
- **把 `true` 传给 `auto_grow`**：C 侧是 `int32_t` 的 0/1；用 0/1。
- **长期持有 `pointer`**：`syn_record_view.pointer` 是共享内存裸指针；释放/压缩/销毁/对端重建后失效，且不能跨 `await`。先拷贝成 JS 数据。
- **读缓冲区太小**：`syn_read_command` 返回 `SYN_PAYLOAD_TOO_LARGE` 时读指针不前进；按 `syn_get_max_payload_bytes` 分配或循环换大缓冲。
- **句柄跨线程/重复 destroy**：每句柄绑定一个线程；只对 create/open 的返回值 destroy 一次；销毁后其它调用返回 `SYN_INVALID_ARGUMENT`。
- **用 `SYN_FULL` 当背压**：`SYN_FULL` 是空间不足或加片触顶，不是背压信号；正常按“写—等—读”使用。
- **忘记释放批次/记录**：批次整批 `syn_release_batch`（幂等）；手动租用逐块 `syn_release_record`；持久片不参与 `syn_compact`。
- **DLL 加载失败**：先确认 Node/Electron 进程是 x64、DLL 路径存在且可读取；`koffi.load` 用绝对路径或脚本同目录路径，不要把 `.lib` 当成 DLL。
- **旧 DLL 找不到新符号**：`syn_get_abi_info`、`syn_get_record_copy` 是当前 ABI 的追加导出；`lib.func` 声明时报找不到符号，就换成用当前源码重新构建的 DLL。
- **`syn_get_record_copy` 缓冲区不足**：返回 `SYN_PAYLOAD_TOO_LARGE` 且 `out_length` 给出所需字节数，记录仍然有效；该函数只拷贝，不改变记录归属，不要对它再调用 `syn_release_record` / `syn_release_batch`。

返回码速查（与 `QUICKSTART_C.md` 相同，完整语义见 [`../Api/API_CABI.md`](../Api/API_CABI.md)）：

| 状态码 | 含义 | 处置 |
| --- | --- | --- |
| `SYN_EMPTY` | 读环暂无指令 | 退避后重试 |
| `SYN_FULL` | 环空间不足或加片超过上限 | 设计/容量问题，不是背压 |
| `SYN_PAYLOAD_TOO_LARGE` | 载荷超限或读缓冲区不足 | 拆小 / 增大参数 / 换大缓冲区 |
| `SYN_NO_PAGE` | 无可用空间且未开启自动加片 | 释放记录 / `auto_grow=1` / 持久片 |
| `SYN_NO_REGION` | 引用的片尚未映射或不存在 | 稍后重试 |
| `SYN_BAD_STATE` | 段/批次/记录已失效，或打开方已被认领 | 丢弃引用，必要时重建段 |
| `SYN_INVALID_ARGUMENT` | 空句柄、非法参数、越权归还等 | 修正调用 |
| `SYN_NOT_FOUND` | 段不存在或尚未就绪 | 打开方稍后重试；其它错误不要重试 |

## 8 参考

- [API_CABI.md](../Api/API_CABI.md)：34 个 `syn_*` 导出的签名、返回码和注意项
- [MEMORY_CONTRACT.md](MEMORY_CONTRACT.md)：共享内存字节布局与场景教程
- [QUICKSTART_C.md](QUICKSTART_C.md)：C 侧最小示例、链接与双进程启动
- [samples/SignalScope/README.md](../../samples/SignalScope/README.md)：SignalScope v1 协议、记录布局、Source/View 剧本
