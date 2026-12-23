// 2026-12-1, 1.0, PurplePhoenixTGT, Deepseek
// Windows 命名共享内存的薄封装（仅内部使用）。

using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;

// 整个库仅支持 Windows，在程序集级声明平台。
[assembly: SupportedOSPlatform("windows")]

namespace Synchrotron.Internal;

/// <summary>
/// Windows 命名共享内存的薄封装：只负责创建、映射、取基址与长度、释放。
/// </summary>
internal sealed unsafe class SharedMemory : IDisposable
{
	private MemoryMappedFile? _file;
	private MemoryMappedViewAccessor? _view;
	private byte* _pointer;
	private readonly int _length;

	private SharedMemory(MemoryMappedFile file, MemoryMappedViewAccessor view, byte* pointer, int length)
	{
		_file = file;
		_view = view;
		_pointer = pointer;
		_length = length;
	}

	/// <summary>映射区基址；仅在 <see cref="Alive"/> 为 true 时有效。</summary>
	public byte* Base => _pointer;

	/// <summary>映射区字节数。</summary>
	public int Length => _length;

	/// <summary>是否仍持有有效映射。</summary>
	public bool Alive => _pointer is not null;

	/// <summary>判断指定名字的命名段当前是否存在。</summary>
	/// <param name="name">共享内存名。</param>
	/// <returns>存在返回 true；不存在、名字非法或无权访问返回 false。</returns>
	public static bool Exists(string name)
	{
		if (string.IsNullOrWhiteSpace(name))
			return false;
		try
		{
			using MemoryMappedFile probe = MemoryMappedFile.OpenExisting(name);
			return true;
		}
		catch (IOException) { return false; }
		catch (UnauthorizedAccessException) { return false; }
		catch (ArgumentException) { return false; }
	}

	/// <summary>创建并映射一段命名共享内存。</summary>
	/// <param name="name">共享内存名，进程间全局唯一。</param>
	/// <param name="bytes">整段字节数。</param>
	/// <returns>成功返回实例；同名段已存在或系统拒绝时返回 null（不抛异常）。</returns>
	public static SharedMemory? TryCreate(string name, int bytes)
	{
		if (string.IsNullOrWhiteSpace(name) || bytes <= 0)
			return null;
		if (Exists(name))
			return null;

		try
		{
			MemoryMappedFile file = MemoryMappedFile.CreateNew(name, bytes);
			return Map(file, bytes);
		}
		catch (IOException) { return null; }
		catch (UnauthorizedAccessException) { return null; }
		catch (ArgumentException) { return null; }
	}

	/// <summary>映射一段已存在的命名共享内存。</summary>
	/// <param name="name">共享内存名。</param>
	/// <returns>成功返回实例；不存在或系统拒绝时返回 null（不抛异常）。</returns>
	public static SharedMemory? TryOpen(string name)
	{
		if (string.IsNullOrWhiteSpace(name))
			return null;

		try
		{
			MemoryMappedFile file = MemoryMappedFile.OpenExisting(name);
			return Map(file, 0);
		}
		catch (IOException) { return null; }
		catch (UnauthorizedAccessException) { return null; }
		catch (ArgumentException) { return null; }
	}

	private static SharedMemory Map(MemoryMappedFile file, int declaredBytes)
	{
		MemoryMappedViewAccessor view = file.CreateViewAccessor();
		byte* pointer = null;
		view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
		int actual = declaredBytes > 0 ? declaredBytes : checked((int)view.Capacity);
		return new SharedMemory(file, view, pointer + view.PointerOffset, actual);
	}

	/// <summary>
	/// 解除映射。命名段由系统按句柄生命周期管理，最后一个句柄关闭后自动消失。
	/// </summary>
	public void Dispose()
	{
		if (_view is not null)
		{
			if (_pointer is not null)
			{
				_view.SafeMemoryMappedViewHandle.ReleasePointer();
				_pointer = null;
			}
			_view.Dispose();
			_view = null;
		}
		_file?.Dispose();
		_file = null;
	}
}
