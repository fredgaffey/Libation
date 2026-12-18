using System;
using System.Threading;

namespace AudioPlayer;

/// <summary>
/// Decodes a file up to 30 s ahead on its own thread, so a slow read of the file's next block (the screen locked, the
/// disk busy) is absorbed here instead of being heard as a gap. Decoded, not sped up: the speed is applied after, on
/// a short queue, so changing it is still heard at once. Decodes in bursts (from 20 s left up to 30 s), which lets the
/// phone sleep in between. 30 s of 44.1 kHz stereo is about 10 MB.
/// </summary>
public sealed class ReadAheadSource : IPcmSource
{
	private const int CHUNK_FRAMES = 4096;

	private readonly IPcmSource inner;
	private readonly float[] ring;
	private readonly long refillBelow;
	private readonly Lock sourceLock = new();
	private readonly Lock ringLock = new();
	private readonly AutoResetEvent wakeDecoder = new(false);
	private readonly ManualResetEventSlim dataReady = new(false);
	private readonly Thread thread;

	// Totals in samples; what is queued is written - read. Both reset by a seek.
	private long written;
	private long read;
	private bool ended;
	private int generation;
	private volatile bool disposed;

	public int SampleRate => inner.SampleRate;
	public int Channels => inner.Channels;
	public TimeSpan Duration => inner.Duration;

	/// <summary>Samples decoded and not yet read, for tests and logs.</summary>
	public long Queued
	{
		get { lock (ringLock) return written - read; }
	}

	public ReadAheadSource(IPcmSource inner, TimeSpan? ahead = null, TimeSpan? refillAt = null)
	{
		this.inner = inner;
		var target = (long)((ahead ?? TimeSpan.FromSeconds(30)).TotalSeconds * inner.SampleRate) * inner.Channels;
		ring = new float[target + CHUNK_FRAMES * inner.Channels];
		refillBelow = (long)((refillAt ?? TimeSpan.FromSeconds(20)).TotalSeconds * inner.SampleRate) * inner.Channels;
		thread = new Thread(Decode) { IsBackground = true, Name = "Audio read-ahead" };
		thread.Start();
	}

	private void Decode()
	{
		var chunk = new float[CHUNK_FRAMES * inner.Channels];
		var filling = true;
		while (!disposed)
		{
			int gen;
			long free, queued;
			lock (ringLock)
			{
				gen = generation;
				queued = written - read;
				free = ring.Length - queued;
				if (ended || free < chunk.Length)
					filling = false;
				else if (queued < refillBelow)
					filling = true;
			}
			if (!filling)
			{
				wakeDecoder.WaitOne(TimeSpan.FromSeconds(1));
				continue;
			}

			int count;
			lock (sourceLock)
			{
				// A seek since the ring was looked at: start over from the new place.
				if (gen != Volatile.Read(ref generation))
					continue;
				count = inner.Read(chunk);
			}

			lock (ringLock)
			{
				if (gen != generation)
					continue;
				if (count <= 0)
					ended = true;
				else
				{
					var start = (int)(written % ring.Length);
					var first = Math.Min(count, ring.Length - start);
					chunk.AsSpan(0, first).CopyTo(ring.AsSpan(start));
					chunk.AsSpan(first, count - first).CopyTo(ring);
					written += count;
				}
				dataReady.Set();
			}
		}
	}

	/// <summary>Waits for decoded audio when none is ready yet, as the source it wraps would; zero only at the end.</summary>
	public int Read(Span<float> samples)
	{
		while (!disposed)
		{
			lock (ringLock)
			{
				var queued = written - read;
				if (queued > 0)
				{
					var count = (int)Math.Min(samples.Length - samples.Length % Channels, queued);
					var start = (int)(read % ring.Length);
					var first = Math.Min(count, ring.Length - start);
					ring.AsSpan(start, first).CopyTo(samples);
					ring.AsSpan(0, count - first).CopyTo(samples[first..]);
					read += count;
					if (written - read < refillBelow)
						wakeDecoder.Set();
					return count;
				}
				if (ended)
					return 0;
				dataReady.Reset();
			}
			wakeDecoder.Set();
			dataReady.Wait(TimeSpan.FromMilliseconds(200));
		}
		return 0;
	}

	public long Seek(TimeSpan position)
	{
		long frame;
		// Holding the file throughout, so no read from the old place can land after the ring is emptied.
		lock (sourceLock)
		{
			lock (ringLock)
			{
				generation++;
				written = read = 0;
				ended = false;
			}
			frame = inner.Seek(position);
		}
		wakeDecoder.Set();
		return frame;
	}

	public void Dispose()
	{
		disposed = true;
		wakeDecoder.Set();
		dataReady.Set();
		thread.Join(TimeSpan.FromSeconds(2));
		lock (sourceLock)
			inner.Dispose();
		wakeDecoder.Dispose();
		dataReady.Dispose();
	}
}
