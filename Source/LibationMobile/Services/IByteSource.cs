using System;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace LibationMobile.Services;

/// <summary>An encrypted book's bytes, read at any place: over the network as it plays, or from a file on the phone.</summary>
public interface IByteSource : IDisposable
{
	long Length { get; }
	/// <summary>Read from <paramref name="at"/>. Safe from any thread.</summary>
	int ReadAt(long at, Span<byte> buffer);
	/// <summary>Whether the bytes are here without waiting; asks for them if not.</summary>
	bool IsAvailable(long at, int count);
	/// <summary>A read is waiting for the bytes.</summary>
	bool IsWaiting { get; }
	/// <summary>How far ahead of the reader to fetch, where fetching takes time.</summary>
	long ReadAheadBytes { get; set; }
}

/// <summary>A whole file on the phone: always here, read as asked.</summary>
public sealed class FileByteSource : Stream, IByteSource
{
	private readonly SafeFileHandle file;
	private long position;

	public FileByteSource(string path)
	{
		file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
		Length = RandomAccess.GetLength(file);
	}

	public override long Length { get; }
	public bool IsWaiting => false;
	public long ReadAheadBytes { get; set; }
	public bool IsAvailable(long at, int count) => true;

	public int ReadAt(long at, Span<byte> buffer)
	{
		var done = 0;
		while (done < buffer.Length && at + done < Length)
		{
			var n = RandomAccess.Read(file, buffer[done..], at + done);
			if (n <= 0)
				break;
			done += n;
		}
		return done;
	}

	public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

	public override int Read(Span<byte> buffer)
	{
		var n = ReadAt(position, buffer);
		position += n;
		return n;
	}

	public override long Seek(long offset, SeekOrigin origin)
		=> position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => position + offset, _ => Length + offset };

	public override long Position { get => position; set => position = value; }
	public override bool CanRead => true;
	public override bool CanSeek => true;
	public override bool CanWrite => false;
	public override void Flush() { }
	public override void SetLength(long value) => throw new NotSupportedException();
	public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

	protected override void Dispose(bool disposing)
	{
		if (disposing)
			file.Dispose();
		base.Dispose(disposing);
	}
}
