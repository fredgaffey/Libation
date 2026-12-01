using AAXClean;
using AudibleApi;
using Mpeg4Lib.Boxes;
using Mpeg4Lib.Chunks;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace LibationMobile.Services;

/// <summary>Plays a book from Audible without downloading it: the file is read over the network as it plays.</summary>
public static class BookStreamer
{
	/// <summary>The book, ready to open in the player, reading its sound from Audible as it plays.</summary>
	/// <param name="getApi">Asked again for a new link, so the sign-in is renewed then if it has run out.</param>
	/// <summary>How long a book waits for its cover: on a slow connection it plays without it.</summary>
	private static readonly TimeSpan CoverWait = TimeSpan.FromSeconds(2);

	/// <summary>
	/// How long Audible may go without answering, or without sending a byte, while the book opens. A slow connection
	/// that is still sending is waited for: a fixed limit on the whole opening failed every book over a weak signal.
	/// </summary>
	public static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(25);

	public static async Task<LocalBook> OpenAsync(Func<Task<Api>> getApi, CatalogBook book, LibraryCatalog catalog, MobileSettings settings, CancellationToken token = default)
	{
		// Fetched while the book is: still kept for next time if it comes too late for this one.
		var cover = catalog.GetCoverAsync(book);
		var quality = settings.HighQualityDownloads ? DownloadQuality.High : DownloadQuality.Normal;
		var userAgent = DeviceRegistrationProfile.Default.DownloadUserAgent;
		async Task<Uri> RenewUrl(CancellationToken t)
		{
			var renewed = await (await getApi()).GetDownloadLicenseAsync(book.Asin, quality);
			return new Uri(renewed.ContentMetadata?.ContentUrl?.OfflineUrl ?? throw new IOException("Audible did not provide a new link to this book."));
		}
		// Part or all of it downloaded already: played from the phone as far as that goes.
		var partial = Path.Combine(catalog.BooksDirectory, book.Asin + ".aaxc");

		HttpRangeStream http;
		string key, iv;
		List<Mpeg4Lib.Chapter>? chapters;
		// With the licence saved when the download began, the part on the phone opens with no request at all: a weak
		// signal or a VPN that holds requests can no longer keep a book that is mostly here from starting.
		if (catalog.LoadTicket(book.Asin) is { } ticket
			&& HttpRangeStream.OpenLocal(partial, ticket.Length, new Uri(ticket.Url), userAgent, RenewUrl) is { } local)
		{
			http = local;
			(key, iv) = (ticket.Key, ticket.Iv);
			chapters = LibraryCatalog.FromSaved(ticket.Chapters);
			Console.WriteLine($"Streaming {book.Asin} from the phone without asking Audible ({new FileInfo(partial).Length / (1024 * 1024)} of {ticket.Length / (1024 * 1024)} MB here)");
		}
		else
		{
			// Audible not answering is the caller's time limit, not the HTTP client's hundred seconds.
			var license = await (await getApi().WaitAsync(SilenceLimit, token)).GetDownloadLicenseAsync(book.Asin, quality).WaitAsync(SilenceLimit, token);
			// Needed to report the listening position to Audible, as for a download.
			if (license.Acr is string acr)
				settings.SetContentReference(book.Asin, acr);
			var url = license.ContentMetadata?.ContentUrl?.OfflineUrl
				?? throw new InvalidDataException("Audible did not provide a link to this book.");
			if (license.Voucher?.Key is not string licenseKey || license.Voucher.Iv is not string licenseIv)
				throw new InvalidDataException("Audible did not provide a decryption key for this book.");
			(key, iv) = (licenseKey, licenseIv);
			var chapterInfo = BookDownloader.ToChapterInfo(license.ContentMetadata?.ChapterInfo);
			chapters = chapterInfo?.Chapters.ToList();

			http = await HttpRangeStream.OpenAsync(new Uri(url), userAgent, RenewUrl, token);
			if (http.UseLocalFile(partial))
			{
				Console.WriteLine($"Streaming {book.Asin} from the phone as far as it is downloaded ({new FileInfo(partial).Length / (1024 * 1024)} MB)");
				// For next time, which then needs no signal.
				catalog.SaveTicket(book.Asin, new StreamTicket(key, iv, http.Length, url, LibraryCatalog.ToSaved(chapterInfo)));
			}
		}
		DecryptedAudibleStream audio;
		// Only the header while opening: audio fetched ahead from the start of the file would share a slow connection
		// with it, and the book may not play from there anyway.
		http.ReadAheadEnabled = false;
		var gaveUp = false;
		try
		{
			var reading = Task.Run(() => DecryptedAudibleStream.Open(http, Convert.FromHexString(key), Convert.FromHexString(iv)));
			// Closing the stream is what ends a read waiting on Audible: done when nothing has come for a while.
			while (!reading.IsCompleted)
			{
				await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(1)));
				if (!reading.IsCompleted && (token.IsCancellationRequested || DateTime.UtcNow - http.LastProgress > SilenceLimit))
				{
					gaveUp = true;
					http.Dispose();
					break;
				}
			}
			try
			{
				audio = await reading;
			}
			catch (ObjectDisposedException) when (gaveUp)
			{
				token.ThrowIfCancellationRequested();
				throw new TimeoutException($"Audible stopped sending for {SilenceLimit.TotalSeconds:0} seconds.");
			}
		}
		catch
		{
			http.Dispose();
			throw;
		}

		if (chapters is null or { Count: 0 })
		{
			var whole = new Mpeg4Lib.ChapterInfo();
			whole.AddChapter(book.Title, audio.Duration);
			chapters = whole.Chapters.ToList();
		}
		byte[]? coverBytes;
		try
		{
			coverBytes = await cover.WaitAsync(CoverWait, token);
		}
		catch (TimeoutException)
		{
			coverBytes = null;
		}
		var opened = false;
		return new LocalBook(book.Asin, catalog.BookPath(book.Asin), book.Title, book.Authors, book.Narrators, book.Length,
			coverBytes, chapters,
			OpenSource: () =>
			{
				// The network stream is read once: opening the book again streams it again.
				if (opened)
					throw new InvalidOperationException("This stream has already been opened.");
				opened = true;
				http.ReadAheadEnabled = true;
				var source = AudioBackend.OpenStream(audio);
				// Open: from here a read never waits long, so a silent Audible cannot freeze the player.
				http.ReadWait = HttpRangeStream.PlayingReadWait;
				return source;
			})
		{ IsStreamed = true };
	}
}

/// <summary>
/// An Audible book's encrypted file seen as the plain MPEG-4 file the player opens: each audio frame decrypted as it is
/// read, and the header changed in place, at the same length, to name the audio as plain AAC. The layout is byte for
/// byte the same as the encrypted file's, so every offset in the file's own tables stays right.
/// </summary>
public sealed class DecryptedAudibleStream : Stream, AudioPlayer.IArrivingStream
{
	private const int AES_BLOCK = 16;
	/// <summary>Fetched ahead of the place playing before it plays, so the decoder never waits on the network.</summary>
	private const int READY_BYTES = 128 * 1024;
	/// <summary>Listening fetched ahead: a tunnel or a patch without signal plays through, at whatever speed.</summary>
	public static readonly TimeSpan ReadAhead = TimeSpan.FromMinutes(15);

	private readonly IByteSource source;
	/// <summary>Bytes that differ from the encrypted file, outside the audio: the file type and the header.</summary>
	private readonly (long At, byte[] Bytes)[] patches;
	// The audio track's chunks in file order, and each frame's size: where every frame is, without a table of them all.
	private readonly long[] chunkOffsets;
	private readonly int[] chunkFirstFrame;
	private readonly int[] frameSizes;
	private readonly FastAesCbc aes;
	private readonly Lock locker = new();
	private long position;

	public TimeSpan Duration { get; }

	/// <summary>How the frames are decrypted, for the log.</summary>
	public string DecryptMethod => aes.Method;

	/// <summary>A read is waiting for the network.</summary>
	public bool IsWaiting => source.IsWaiting;

	/// <summary>The speed playing: <see cref="ReadAhead"/> is that much more of the book.</summary>
	public float Speed
	{
		set => source.ReadAheadBytes = (long)(ReadAhead.TotalSeconds * Math.Max(1, value) * Length / Math.Max(1, Duration.TotalSeconds));
	}

	private DecryptedAudibleStream(IByteSource source, (long, byte[])[] patches, long[] chunkOffsets, int[] chunkFirstFrame, int[] frameSizes,
		byte[] key, byte[] iv, TimeSpan duration)
	{
		this.source = source;
		this.patches = patches;
		this.chunkOffsets = chunkOffsets;
		this.chunkFirstFrame = chunkFirstFrame;
		this.frameSizes = frameSizes;
		aes = new FastAesCbc(key, iv);
		Duration = duration;
		Speed = 1;
	}

	/// <summary>Read the encrypted file's header, which only needs its first and header blocks, not the audio.</summary>
	/// <param name="encrypted">The encrypted file, which the result owns.</param>
	public static DecryptedAudibleStream Open<T>(T encrypted, byte[] key, byte[] iv) where T : Stream, IByteSource
	{
		var aax = new AaxFile(encrypted, encrypted.Length, additionalFixups: false);

		var chunks = new ChunkEntryList(aax.Moov.AudioTrack).OrderBy(c => c.ChunkOffset).ToList();
		var offsets = new long[chunks.Count];
		var firstFrames = new int[chunks.Count + 1];
		var sizes = new List<int>();
		for (var i = 0; i < chunks.Count; i++)
		{
			offsets[i] = chunks[i].ChunkOffset;
			firstFrames[i] = sizes.Count;
			sizes.AddRange(chunks[i].FrameSizes);
		}
		firstFrames[^1] = sizes.Count;

		// AaxFile has renamed the sample entry to mp4a and cleared the AAC config's core coder flag; the boxes that
		// describe the encryption become padding of the same size. Rendered, the header must be exactly as long as before.
		var entry = aax.AudioSampleEntry;
		for (var i = 0; i < entry.Children.Count; i++)
			if (entry.Children[i].Header.Type is "adrm" or "aabd")
				entry.Children[i] = FreeBox.Create(entry.Children[i].Header.TotalBoxSize, null);
		var moovAt = aax.Moov.Header.FilePosition;
		var moovLength = aax.Moov.Header.TotalBoxSize;
		var brandAt = aax.Ftyp.Header.FilePosition + aax.Ftyp.Header.HeaderSize;
		using var moov = new MemoryStream();
		aax.Moov.Save(moov);
		if (moov.Length != moovLength)
			throw new InvalidDataException($"This book's header could not be read for streaming ({moov.Length} bytes rendered, {moovLength} expected).");

		(long, byte[])[] patches = [(brandAt, "M4A "u8.ToArray()), (moovAt, moov.ToArray())];
		return new DecryptedAudibleStream(encrypted, patches, offsets, firstFrames, sizes.ToArray(), key, iv, aax.Duration);
	}

	/// <summary>Read from <paramref name="at"/> without moving the stream's position.</summary>
	public int ReadAt(long at, Span<byte> buffer)
	{
		var count = (int)Math.Min(buffer.Length, Length - at);
		if (count <= 0)
			return 0;
		lock (locker)
		{
			// Whole frames only can be decrypted: widen the read to the frames it touches.
			var start = at;
			var end = at + count;
			var frames = FramesOverlapping(at, at + count);
			if (frames.Count > 0)
			{
				start = Math.Min(start, frames[0].Offset);
				end = Math.Max(end, frames[^1].Offset + frames[^1].Size);
			}
			var raw = ArrayPool<byte>.Shared.Rent((int)(end - start));
			try
			{
				var span = raw.AsSpan(0, (int)(end - start));
				if (source.ReadAt(start, span) != span.Length)
					throw new IOException("The book ended early.");
				foreach (var (offset, size) in frames)
				{
					aes.Decrypt(span.Slice((int)(offset - start), size));
				}
				foreach (var (patchAt, bytes) in patches)
				{
					var from = Math.Max(start, patchAt);
					var to = Math.Min(end, patchAt + bytes.Length);
					if (from < to)
						bytes.AsSpan((int)(from - patchAt), (int)(to - from)).CopyTo(span[(int)(from - start)..]);
				}
				span.Slice((int)(at - start), count).CopyTo(buffer);
				return count;
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(raw);
			}
		}
	}

	public bool IsReady(TimeSpan time)
	{
		if (frameSizes.Length == 0)
			return true;
		// Every AAC frame lasts as long as the next, so the frame playing is in proportion to the time; start a
		// little before it, as the decoder reads back a frame or two.
		var frame = (int)Math.Clamp(time / Duration * frameSizes.Length - 4, 0, frameSizes.Length - 1);
		var chunk = Array.BinarySearch(chunkFirstFrame, 0, chunkOffsets.Length, frame);
		if (chunk < 0)
			chunk = ~chunk - 1;
		var at = chunkOffsets[chunk];
		for (var f = chunkFirstFrame[chunk]; f < frame; f++)
			at += frameSizes[f];
		return source.IsAvailable(at, READY_BYTES);
	}

	/// <summary>The audio frames that have any byte in [<paramref name="start"/>, <paramref name="end"/>), in order.</summary>
	private List<(long Offset, int Size)> FramesOverlapping(long start, long end)
	{
		List<(long, int)> frames = [];
		// The last chunk starting at or before start, which may run into the range.
		var chunk = Array.BinarySearch(chunkOffsets, start);
		if (chunk < 0)
			chunk = Math.Max(0, ~chunk - 1);
		for (; chunk < chunkOffsets.Length && chunkOffsets[chunk] < end; chunk++)
		{
			var offset = chunkOffsets[chunk];
			for (var f = chunkFirstFrame[chunk]; f < chunkFirstFrame[chunk + 1] && offset < end; f++)
			{
				if (offset + frameSizes[f] > start)
					frames.Add((offset, frameSizes[f]));
				offset += frameSizes[f];
			}
		}
		return frames;
	}

	public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

	public override int Read(Span<byte> buffer)
	{
		var n = ReadAt(position, buffer);
		position += n;
		return n;
	}

	public override long Seek(long offset, SeekOrigin origin)
		=> position = origin switch
		{
			SeekOrigin.Begin => offset,
			SeekOrigin.Current => position + offset,
			_ => Length + offset
		};

	public override long Length => source.Length;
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
		{
			source.Dispose();
			aes.Dispose();
		}
		base.Dispose(disposing);
	}
}
