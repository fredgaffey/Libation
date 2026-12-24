using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace LibationMobile.Services;

/// <summary>
/// The chapter list of an MPEG-4 audio file from its Nero chapter box (moov/udta/chpl), whose times are in fixed
/// 100-nanosecond units. Used for books from Fred's server: the general reader takes a chapter track's times in the
/// audio's own clock (24 kHz for the Kokoro voices), which made each chapter 24 times too short. Audible's files are
/// read as before.
/// </summary>
public static class Mp4Chapters
{
	private const long MAX_MOOV = 64 << 20;

	/// <summary>The chapters, with each one's length up to the next and the last to the file's end; null if there is no chpl.</summary>
	public static List<Mpeg4Lib.Chapter>? Read(Stream file)
	{
		var at = 0L;
		Span<byte> header = stackalloc byte[16];
		while (at + 8 <= file.Length)
		{
			file.Position = at;
			if (file.Read(header) < 8)
				return null;
			long size = BinaryPrimitives.ReadUInt32BigEndian(header);
			var type = Encoding.ASCII.GetString(header.Slice(4, 4));
			var headerSize = 8;
			if (size == 1)
			{
				size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.Slice(8, 8));
				headerSize = 16;
			}
			else if (size == 0)
				size = file.Length - at;
			if (size < headerSize)
				return null;
			if (type == "moov")
			{
				if (size > MAX_MOOV)
					return null;
				var moov = new byte[size - headerSize];
				file.Position = at + headerSize;
				file.ReadExactly(moov);
				return FromMoov(moov);
			}
			at += size;
		}
		return null;
	}

	internal static List<Mpeg4Lib.Chapter>? FromMoov(ReadOnlySpan<byte> moov)
	{
		double? total = null;
		List<(double Start, string Title)>? marks = null;
		foreach (var (type, body) in Children(moov))
		{
			if (type == "mvhd" && body.Length >= 20)
			{
				ReadOnlySpan<byte> m = body;
				var version = body[0];
				var (timescale, duration) = version == 1 && body.Length >= 32
					? (BinaryPrimitives.ReadUInt32BigEndian(m.Slice(20, 4)), (double)BinaryPrimitives.ReadUInt64BigEndian(m.Slice(24, 8)))
					: (BinaryPrimitives.ReadUInt32BigEndian(m.Slice(12, 4)), BinaryPrimitives.ReadUInt32BigEndian(m.Slice(16, 4)));
				if (timescale > 0)
					total = duration / timescale;
			}
			else if (type == "udta")
				foreach (var (inner, chpl) in Children(body))
					if (inner == "chpl")
						marks = ParseChpl(chpl);
		}
		if (marks is not { Count: > 0 })
			return null;
		marks.Sort((a, b) => a.Start.CompareTo(b.Start));
		var info = new Mpeg4Lib.ChapterInfo(TimeSpan.FromSeconds(marks[0].Start));
		for (var i = 0; i < marks.Count; i++)
		{
			var end = i + 1 < marks.Count ? marks[i + 1].Start : total ?? marks[i].Start;
			info.AddChapter(marks[i].Title, TimeSpan.FromSeconds(Math.Max(0, end - marks[i].Start)));
		}
		return [.. info.Chapters];
	}

	/// <summary>
	/// chpl: version, 3 flag bytes, then (version 1) 4 reserved bytes, a count byte, and per chapter an 8-byte start in
	/// 100 ns units, a title length byte and the title in UTF-8.
	/// </summary>
	private static List<(double, string)>? ParseChpl(ReadOnlySpan<byte> body)
	{
		if (body.Length < 5)
			return null;
		var at = body[0] == 1 ? 8 : 4;
		if (at >= body.Length)
			return null;
		int count = body[at++];
		var list = new List<(double, string)>();
		for (var i = 0; i < count && at + 9 <= body.Length; i++)
		{
			var start = BinaryPrimitives.ReadUInt64BigEndian(body.Slice(at, 8)) / 1e7;
			int length = body[at + 8];
			at += 9;
			if (at + length > body.Length)
				break;
			list.Add((start, Encoding.UTF8.GetString(body.Slice(at, length))));
			at += length;
		}
		return list;
	}

	private static List<(string Type, byte[] Body)> Children(ReadOnlySpan<byte> parent)
	{
		var list = new List<(string, byte[])>();
		var at = 0;
		while (at + 8 <= parent.Length)
		{
			long size = BinaryPrimitives.ReadUInt32BigEndian(parent.Slice(at, 4));
			var type = Encoding.ASCII.GetString(parent.Slice(at + 4, 4));
			var headerSize = 8;
			if (size == 1 && at + 16 <= parent.Length)
			{
				size = (long)BinaryPrimitives.ReadUInt64BigEndian(parent.Slice(at + 8, 8));
				headerSize = 16;
			}
			else if (size == 0)
				size = parent.Length - at;
			if (size < headerSize || at + size > parent.Length)
				break;
			list.Add((type, parent.Slice(at + headerSize, (int)size - headerSize).ToArray()));
			at += (int)size;
		}
		return list;
	}
}
