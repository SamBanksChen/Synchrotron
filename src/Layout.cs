// 2026-12-23, 4.0, PurplePhoenixTGT, Deepseek
// v5 公开布局类型：状态码、角色与段选项。

using Synchrotron.Internal;

namespace Synchrotron;

/// <summary>
/// 调用结果状态码。0 为成功，非 0 为失败原因。
/// </summary>
public enum SynStatus
{
	/// <summary>成功。</summary>
	Ok = 0,

	/// <summary>指令环中暂无内容。</summary>
	Empty = 1,

	/// <summary>指令环剩余空间不足；或加片会超过 <c>maxTotalBytes</c>。</summary>
	Full = 2,

	/// <summary>头页魔数不符：目标不是本库的段。</summary>
	BadMagic = 3,

	/// <summary>头页主版本与本地不符。</summary>
	BadVersion = 4,

	/// <summary>载荷超过单帧上限、超过单块容量，或目标缓冲区不足。</summary>
	PayloadTooLarge = 5,

	/// <summary>参数非法：名字为空、选项非法、越权归还、或打开时段参数与预期不符。</summary>
	InvalidArgument = 6,

	/// <summary>无法取得可用空间：未开启自动加片、加片动作失败、或没有足够的洞。</summary>
	NoPage = 7,

	/// <summary>
	/// 段状态不允许该操作：实例已释放、打开方已被认领、块头校验失败（过期/重复归还/损坏）、 或批次句柄无效/已释放。
	/// </summary>
	BadState = 8,

	/// <summary>指定名字的命名段不存在，或头页尚未发布就绪。</summary>
	NotFound = 9,

	/// <summary>记录引用的片本进程尚未映射或尚未就绪。</summary>
	NoRegion = 10,
}

/// <summary>本进程在该段中的角色，同时是头页 <c>owner</c> 字段的取值。</summary>
public enum ChannelRole
{
	/// <summary>创建方：创建主片、写主片头页，并拥有自己创建的数据片。</summary>
	Creator = 0,

	/// <summary>打开方：映射主片并认领对端位置，并拥有自己创建的数据片。</summary>
	Opener = 1,
}

/// <summary>
/// 段的创建参数。创建时写入头页；打开方读取主片头页后与本机的参数比对。
/// </summary>
public sealed class ChannelOptions
{
	/// <summary>
	/// 每个环的缓冲字节数，默认 16384。创建时向上对齐到 64，最小 64。
	/// </summary>
	public int RingBytes { get; set; } = MemoryLayout.RingBytesDefault;

	/// <summary>
	/// 数据片（<c>name.N</c>）的总字节数，默认 262144。创建时向上对齐到 64。
	/// <br/>同时写入主片头页，供打开方获知片尺寸。
	/// </summary>
	public int RegionBytes { get; set; } = MemoryLayout.RegionBytesDefault;

	/// <summary>
	/// 主片归创建方的可选数据区字节数，默认 0（主片为纯控制片）。创建时向上对齐到 64。
	/// </summary>
	public int MainDataBytes { get; set; } = 0;

	/// <summary>
	/// 数据片（<c>name.N</c>）总字节上限，0 表示不限。创建时写入主片头页，初始化后不变。
	/// </summary>
	public ulong MaxTotalBytes { get; set; } = 0;

	/// <summary>
	/// 空间不足时是否自动加临时片，默认 <c>false</c>，避免内存无限制增长。
	/// </summary>
	public bool AutoGrow { get; set; } = false;

	/// <summary>
	/// 原始参数是否在允许范围内；对齐由 <see cref="Normalize"/> 完成。
	/// </summary>
	public bool IsValid =>
		RingBytes >= MemoryLayout.CacheLineBytes
		&& RingBytes <= MemoryLayout.MaxRingBytes
		&& RegionBytes >= MemoryLayout.MinRegionBytes
		&& RegionBytes <= MemoryLayout.MaxRegionBytes
		&& MainDataBytes >= 0
		&& MainDataBytes <= MemoryLayout.MaxMainDataBytes;

	/// <summary>返回按布局规则归一化后的参数副本：各字节数向上对齐到 cache line。</summary>
	/// <returns>归一化后的新实例。</returns>
	public ChannelOptions Normalize() => new()
	{
		RingBytes = MemoryLayout.AlignUp(RingBytes, MemoryLayout.CacheLineBytes),
		RegionBytes = MemoryLayout.AlignUp(RegionBytes, MemoryLayout.CacheLineBytes),
		MainDataBytes = MemoryLayout.AlignUp(MainDataBytes, MemoryLayout.CacheLineBytes),
		MaxTotalBytes = MaxTotalBytes,
		AutoGrow = AutoGrow,
	};
}
