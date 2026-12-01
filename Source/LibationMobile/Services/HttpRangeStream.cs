using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace LibationMobile.Services;

/// <summary>
/// A file on a web server read as a seekable stream: fetched in blocks with range requests as they are needed, and
/// <see cref="ReadAheadBytes"/> ahead of the reader so playback does not wait for each one, or for a patch without signal. A read waits until its bytes arrive; a
/// dropped connection is tried again until it comes back or the stream is closed.
/// </summary>
public sealed class HttpRangeStream : Stream, IByteSource
{
	public const int BLOCK_SIZE = 256 * 1024;
	/// <summary>Blocks kept behind the one being read, as well as those ahead, so skipping back replays without fetching again.</summary>
	private const int KEEP = 48;
	/// <summary>Fetches ahead at once: enough to fill the read-ahead quickly, few enough that a block wanted now is not queued behind them.</summary>
	private const int AHEAD_IN_FLIGHT = 4;

	/// <summary>
	/// No overall time limit: on a slow connection a block can take minutes and still arrive. A request is given up on
	/// only when nothing comes for <see cref="Stall"/>; a fixed limit failed every block below about 9 KB/s, for ever.
	/// </summary>
	private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

	/// <summary>How long a request may go without a byte before it is tried again.</summary>
	public static readonly TimeSpan Stall = TimeSpan.FromSeconds(20);

	private readonly string userAgent;
	/// <summary>A fresh link to the same file, for when the one in use has expired.</summary>
	private readonly Func<CancellationToken, Task<Uri>> renewUrl;
	private Uri url;
	private readonly Lock locker = new();
	private readonly Dictionary<long, Task<byte[]>> blocks = [];
	private readonly LinkedList<long> recent = new();
	private readonly CancellationTokenSource closed = new();
	private long position;
	private int waiting;
	/// <summary>Fetches running for blocks ahead of the reader, not yet asked for. Under the lock.</summary>
	private int aheadInFlight;
	/// <summary>Filling the read-ahead in one burst, after it ran down to <see cref="REFILL_SHARE"/>. Under the lock.</summary>
	private bool refilling = true;
	/// <summary>
	/// The read-ahead is topped up only once it is down to this share, then filled in one go: the phone's radio sleeps
	/// between bursts, rather than staying awake for a block every few seconds.
	/// </summary>
	private const double REFILL_SHARE = 0.6;
	private long lastProgressTicks = DateTime.UtcNow.Ticks;

	/// <summary>When bytes last arrived, for any block: a slow connection still moving is not a dead one.</summary>
	public DateTime LastProgress => new(Interlocked.Read(ref lastProgressTicks), DateTimeKind.Utc);

	private void NoteProgress() => Interlocked.Exchange(ref lastProgressTicks, DateTime.UtcNow.Ticks);

	/// <summary>Fetch ahead of the reader. Off while the book opens, so its header is not queued behind audio it may not play.</summary>
	public bool ReadAheadEnabled { get; set; } = true;

	/// <summary>How far ahead of the reader to fetch. Kept in memory, so 15 minutes at 5x is around 80 MB.</summary>
	public long ReadAheadBytes { get; set; } = 8 * BLOCK_SIZE;

	public override long Length { get; }

	/// <summary>
	/// The same file, part or all downloaded on the phone: what it holds is read from there rather than from Audible. On
	/// 2026-12-01 books 90% downloaded still streamed, and played badly, from their start.
	/// </summary>
	private string? localFile;
	private long localLength;
	private DateTime localChecked;

	/// <summary>Use <paramref name="path"/>, a download of this file in progress or done, for the bytes it has.</summary>
	/// <returns>False, and not used, if its start is not this file's.</returns>
	public bool UseLocalFile(string path)
	{
		try
		{
			if (!File.Exists(path) || new FileInfo(path).Length < BLOCK_SIZE || new FileInfo(path).Length > Length)
				return false;
			var first = new byte[BLOCK_SIZE];
			using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
				file.ReadExactly(first);
			var fetched = blocks[0].Result;
			if (fetched.Length != BLOCK_SIZE || !first.AsSpan().SequenceEqual(fetched))
				return false;
			lock (locker)
				localFile = path;
			return true;
		}
		catch (IOException)
		{
			return false;
		}
	}

	/// <summary>Block <paramref name="index"/> is all in the local file. Called holding the lock.</summary>
	private bool IsLocal(long index)
	{
		if (localFile is null)
			return false;
		// The download goes on growing it: looked at again now and then, not on every block.
		if (DateTime.UtcNow - localChecked > TimeSpan.FromSeconds(2))
		{
			localChecked = DateTime.UtcNow;
			try
			{
				localLength = File.Exists(localFile) ? new FileInfo(localFile).Length : 0;
			}
			catch (IOException)
			{
				localLength = 0;
			}
		}
		return Math.Min(Length, (index + 1) * BLOCK_SIZE) <= localLength;
	}

	/// <summary>Block <paramref name="index"/> from the local file; null if it could not be read, to fetch it instead.</summary>
	private byte[]? ReadLocal(long index)
	{
		try
		{
			var from = index * BLOCK_SIZE;
			var bytes = new byte[(int)(Math.Min(Length, from + BLOCK_SIZE) - from)];
			using var file = new FileStream(localFile!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			file.Position = from;
			file.ReadExactly(bytes);
			return bytes;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			localLength = 0;
			return null;
		}
	}

	/// <summary>A read is waiting for the network.</summary>
	public bool IsWaiting => Volatile.Read(ref waiting) > 0;

	private HttpRangeStream(Uri url, string userAgent, Func<CancellationToken, Task<Uri>> renewUrl, long length, byte[] first)
	{
		this.url = url;
		this.userAgent = userAgent;
		this.renewUrl = renewUrl;
		Length = length;
		blocks[0] = Task.FromResult(first);
		recent.AddFirst(0);
	}

	/// <summary>Fetch the first block, which also gives the file's length.</summary>
	public static async Task<HttpRangeStream> OpenAsync(Uri url, string userAgent, Func<CancellationToken, Task<Uri>> renewUrl, CancellationToken token)
	{
		using var response = await SendAsync(url, userAgent, 0, BLOCK_SIZE - 1, token);
		if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.Length is not long length)
			throw new IOException("The server does not allow playing this book without downloading it.");
		var first = await ReadBodyAsync(response, (int)Math.Min(BLOCK_SIZE, length), null, token);
		return new HttpRangeStream(url, userAgent, renewUrl, length, first);
	}

	/// <summary>
	/// Open from <paramref name="localPath"/>, a download in progress of a file <paramref name="length"/> long, with no
	/// request: the network is used only for what it does not yet have. Null if it has less than the first block, or more
	/// than the whole file.
	/// </summary>
	public static HttpRangeStream? OpenLocal(string localPath, long length, Uri url, string userAgent, Func<CancellationToken, Task<Uri>> renewUrl)
	{
		try
		{
			var have = File.Exists(localPath) ? new FileInfo(localPath).Length : 0;
			if (have < Math.Min(length, BLOCK_SIZE) || have > length)
				return null;
			var first = new byte[(int)Math.Min(length, BLOCK_SIZE)];
			using (var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
				file.ReadExactly(first);
			var stream = new HttpRangeStream(url, userAgent, renewUrl, length, first) { localFile = localPath };
			// What the network sends later is checked against this length, in case the saved one was wrong.
			stream.lengthUnchecked = true;
			return stream;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	/// <summary>The length came from a saved licence, not from Audible: the first block fetched confirms it.</summary>
	private bool lengthUnchecked;

	private static async Task<HttpResponseMessage> SendAsync(Uri url, string userAgent, long from, long to, CancellationToken token)
	{
		using var request = new HttpRequestMessage(HttpMethod.Get, url);
		request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
		request.Headers.Range = new RangeHeaderValue(from, to);
		using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
		stall.CancelAfter(Stall);
		HttpResponseMessage response;
		try
		{
			response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
		}
		catch (OperationCanceledException) when (!token.IsCancellationRequested)
		{
			throw new IOException("Audible did not answer.");
		}
		if (response.IsSuccessStatusCode)
			return response;
		response.Dispose();
		throw new HttpRequestException($"The server answered {(int)response.StatusCode}.", null, response.StatusCode);
	}

	/// <summary>The response's body, waiting as long as bytes keep coming, and giving up after <see cref="Stall"/> without one.</summary>
	private static async Task<byte[]> ReadBodyAsync(HttpResponseMessage response, int expected, Action? arrived, CancellationToken token)
	{
		await using var body = await response.Content.ReadAsStreamAsync(token);
		using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
		var bytes = new byte[expected];
		var done = 0;
		while (done < expected)
		{
			stall.CancelAfter(Stall);
			int read;
			try
			{
				read = await body.ReadAsync(bytes.AsMemory(done), stall.Token);
			}
			catch (OperationCanceledException) when (!token.IsCancellationRequested)
			{
				throw new IOException($"The connection stalled after {done} of {expected} bytes.");
			}
			if (read <= 0)
				break;
			done += read;
			arrived?.Invoke();
		}
		return done == expected ? bytes : bytes[..done];
	}

	/// <summary>Read from <paramref name="at"/> without moving the stream's position. Safe from any thread.</summary>
	public int ReadAt(long at, Span<byte> buffer)
	{
		if (at >= Length || buffer.Length == 0)
			return 0;
		var count = (int)Math.Min(buffer.Length, Length - at);
		var done = 0;
		while (done < count)
		{
			var index = (at + done) / BLOCK_SIZE;
			var block = Wait(Block(index, readAhead: true));
			var offset = (int)(at + done - index * BLOCK_SIZE);
			var n = Math.Min(count - done, block.Length - offset);
			if (n <= 0)
				throw new IOException("The server sent less than the file's length.");
			block.AsSpan(offset, n).CopyTo(buffer[done..]);
			done += n;
		}
		return done;
	}

	/// <summary>Whether [<paramref name="at"/>, +<paramref name="count"/>) is fetched. Starts fetching it, and ahead of it, if not.</summary>
	public bool IsAvailable(long at, int count)
	{
		var end = Math.Min(Length, at + count);
		var ready = true;
		for (var index = Math.Max(0, at) / BLOCK_SIZE; index * BLOCK_SIZE < end; index++)
			ready &= Block(index, readAhead: index == Math.Max(0, at) / BLOCK_SIZE).IsCompletedSuccessfully;
		return ready;
	}

	/// <summary>
	/// The longest a read waits for its block once the book plays: the block goes on being fetched, the read fails, and
	/// the player plays silence until it arrives. Waiting as long as Audible took to answer held the player's lock, and
	/// the screen, which reads the position four times a second, froze until the app was swiped away.
	/// </summary>
	public static readonly TimeSpan PlayingReadWait = TimeSpan.FromSeconds(3);

	/// <summary>How long a read waits for its block. No limit while the book opens, which has a time limit of its own.</summary>
	public TimeSpan ReadWait { get; set; } = Timeout.InfiniteTimeSpan;

	private byte[] Wait(Task<byte[]> task)
	{
		if (task.IsCompletedSuccessfully)
			return task.Result;
		Interlocked.Increment(ref waiting);
		try
		{
			if (!task.Wait(ReadWait, closed.Token))
				throw new IOException("Audible has not sent this part of the book yet.");
			return task.Result;
		}
		catch (OperationCanceledException)
		{
			throw new ObjectDisposedException(nameof(HttpRangeStream));
		}
		catch (AggregateException ex)
		{
			// Fetched again at the next read: a failed block is not kept.
			throw new IOException($"Part of the book could not be fetched: {ex.InnerException?.Message}", ex.InnerException);
		}
		finally
		{
			Interlocked.Decrement(ref waiting);
		}
	}

	private Task<byte[]> Block(long index, bool readAhead)
	{
		lock (locker)
		{
			var task = IsLocal(index) && blocks.ContainsKey(index) is false && ReadLocal(index) is { } local ? Task.FromResult(local) : Fetch(index, ahead: false);
			var aheadBlocks = Math.Max(1, ReadAheadBytes / BLOCK_SIZE);
			if (readAhead && ReadAheadEnabled)
			{
				// Held or on the way, without a gap: what plays through a patch without signal.
				var held = 0L;
				while (held < aheadBlocks && (index + held + 1) * BLOCK_SIZE < Length && (blocks.ContainsKey(index + held + 1) || IsLocal(index + held + 1)))
					held++;
				var toEnd = (Length - 1) / BLOCK_SIZE - index;
				if (held >= Math.Min(aheadBlocks, toEnd))
					refilling = false;
				else if (held <= aheadBlocks * REFILL_SHARE)
					refilling = true;
				if (refilling)
					for (var next = index + 1; next <= index + aheadBlocks && next * BLOCK_SIZE < Length && aheadInFlight < AHEAD_IN_FLIGHT; next++)
						if (!blocks.ContainsKey(next) && !IsLocal(next))
							Fetch(next, ahead: true);
			}
			// Least recently used first out, but never the one asked for or those ahead of it.
			for (var node = recent.Last; recent.Count > KEEP + aheadBlocks && node is not null;)
			{
				var older = node.Previous;
				if (node.Value < index || node.Value > index + aheadBlocks)
				{
					blocks.Remove(node.Value);
					recent.Remove(node);
				}
				node = older;
			}
			return task;
		}
	}

	/// <summary>The block's fetch, started if it is not held. Called holding the lock.</summary>
	/// <param name="ahead">Fetched ahead of the reader, and counted against <see cref="AHEAD_IN_FLIGHT"/>.</param>
	private Task<byte[]> Fetch(long index, bool ahead)
	{
		if (blocks.TryGetValue(index, out var task))
		{
			recent.Remove(index);
			if (!task.IsFaulted && !task.IsCanceled)
			{
				recent.AddFirst(index);
				return task;
			}
			// A fetch that failed is not kept: fetched again now.
		}
		if (ahead)
		{
			aheadInFlight++;
			task = Task.Run(async () =>
			{
				try
				{
					return await FetchAsync(index);
				}
				finally
				{
					lock (locker)
						aheadInFlight--;
				}
			});
		}
		else
			task = Task.Run(() => FetchAsync(index));
		blocks[index] = task;
		recent.AddFirst(index);
		return task;
	}

	private async Task<byte[]> FetchAsync(long index)
	{
		var from = index * BLOCK_SIZE;
		var to = Math.Min(Length, from + BLOCK_SIZE) - 1;
		for (var attempt = 0; ; attempt++)
		{
			closed.Token.ThrowIfCancellationRequested();
			var asked = url;
			try
			{
				using var response = await SendAsync(asked, userAgent, from, to, closed.Token);
				if (lengthUnchecked && response.Content.Headers.ContentRange?.Length is long served)
				{
					// Not the file the download is of: playing on would mix two files' bytes.
					if (served != Length)
						throw new InvalidDataException($"Audible's file is {served} bytes, not the {Length} expected.");
					lengthUnchecked = false;
				}
				var bytes = await ReadBodyAsync(response, (int)(to - from + 1), NoteProgress, closed.Token);
				if (response.StatusCode == HttpStatusCode.PartialContent && bytes.Length == to - from + 1)
					return bytes;
				throw new IOException($"Asked for {to - from + 1} bytes, got {bytes.Length}.");
			}
			catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.Unauthorized)
			{
				// Audible's links expire after a while: ask for a new one to the same file.
				Console.WriteLine($"Stream link refused ({ex.StatusCode}), renewing it");
				if (attempt > 0)
					await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 * attempt)), closed.Token);
				// Blocks fetched together are refused together: one new link does for all of them.
				if (url != asked)
					continue;
				try
				{
					url = await renewUrl(closed.Token);
				}
				catch (Exception renewal) when (!closed.IsCancellationRequested)
				{
					// Audible is out of reach too, or slow: try again, as for a dropped connection.
					Console.WriteLine($"Stream link not renewed, trying again: {renewal.Message}");
				}
			}
			catch (Exception ex) when (ex is HttpRequestException { StatusCode: null or >= HttpStatusCode.InternalServerError } or IOException or TaskCanceledException
				&& !closed.IsCancellationRequested)
			{
				// No signal, a dropped connection: keep trying, more slowly, until it is back.
				Console.WriteLine($"Stream block {index} failed, trying again: {ex.Message}");
				await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, 1 << Math.Min(attempt, 4))), closed.Token);
			}
		}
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

	public override long Position { get => position; set => position = value; }
	public override bool CanRead => true;
	public override bool CanSeek => true;
	public override bool CanWrite => false;
	public override void Flush() { }
	public override void SetLength(long value) => throw new NotSupportedException();
	public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

	protected override void Dispose(bool disposing)
	{
		if (disposing && !closed.IsCancellationRequested)
		{
			closed.Cancel();
			lock (locker)
				blocks.Clear();
		}
		base.Dispose(disposing);
	}
}
