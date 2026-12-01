using System;
using System.IO;
using System.Threading;

namespace AudioPlayer;

/// <summary>
/// A decoder reading a book still arriving over the network, as <c>AppleStreamSource</c> does on iOS: the sound is only
/// decoded once its bytes are here, and until then a read comes back empty and says it is waiting, so the player plays
/// silence rather than hand the decoder a failed read. On Android the decoder read straight through: every time Audible
/// fell behind, a read failed inside FFmpeg after three seconds, holding up the audio thread, and the decoder skipped
/// or garbled what came next.
/// </summary>
public sealed class ArrivingPcmSource : IWaitingSource, IReadsAhead
{
	private readonly IPcmSource inner;
	private readonly IArrivingStream arriving;
	private readonly long lengthFrames;
	private readonly Lock reading = new();
	private long frame;

	public int SampleRate => inner.SampleRate;
	public int Channels => inner.Channels;
	public TimeSpan Duration => inner.Duration;
	public bool IsWaiting { get; private set; }

	public float Speed
	{
		set => arriving.Speed = value;
	}

	public ArrivingPcmSource(IPcmSource inner, IArrivingStream arriving)
	{
		this.inner = inner;
		this.arriving = arriving;
		lengthFrames = (long)(inner.Duration.TotalSeconds * inner.SampleRate);
	}

	private TimeSpan Time => TimeSpan.FromSeconds((double)frame / SampleRate);

	public int Read(Span<float> samples)
	{
		lock (reading)
		{
			IsWaiting = frame < lengthFrames && !arriving.IsReady(Time);
			if (IsWaiting)
				return 0;
			int got;
			try
			{
				got = inner.Read(samples);
			}
			catch (IOException)
			{
				got = 0;
			}
			// Nothing decoded well before the end: a read from the network failed. Wait, and start again from here,
			// rather than end the book in the middle or decode on from a broken read.
			if (got == 0 && frame < lengthFrames - SampleRate)
			{
				IsWaiting = true;
				try
				{
					frame = inner.Seek(Time);
				}
				catch (IOException)
				{
				}
				return 0;
			}
			frame += got / Math.Max(1, Channels);
			return got;
		}
	}

	public long Seek(TimeSpan position)
	{
		lock (reading)
		{
			IsWaiting = false;
			return frame = inner.Seek(position);
		}
	}

	public void Dispose()
	{
		// Closing the stream ends a read waiting on the network; then the decoder is freed once no read is using it.
		(arriving as IDisposable)?.Dispose();
		lock (reading)
			inner.Dispose();
	}
}
