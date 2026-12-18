using AudioPlayer;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Threading;

namespace AudioPlayer.Tests;

/// <summary>
/// Opening a book where it was left, as after the app was swiped away and play pressed on the widget: the player is
/// made, its speed set, then the saved place sought, then play. The first sound heard must come from the saved
/// place, not from the start of the book (heard for about a second on the phone, 2026-12-18).
/// </summary>
[TestClass]
public class OpenAtSavedPlaceTests
{
	/// <summary>Each sample is how far through the book it is, 0 to 1, so what is heard says where it came from.</summary>
	private sealed class WhereSource : IPcmSource
	{
		/// <summary>Set to hold the next read, as a decode of the file's next block can, while the place is sought.</summary>
		public ManualResetEventSlim? HoldNextRead;
		public readonly ManualResetEventSlim Holding = new();
		private long frame;
		private readonly long frames;

		public WhereSource(TimeSpan duration) => frames = (long)(duration.TotalSeconds * SampleRate);

		public int SampleRate => 22050;
		public int Channels => 1;
		public TimeSpan Duration => TimeSpan.FromSeconds((double)frames / SampleRate);

		public int Read(Span<float> samples)
		{
			if (HoldNextRead is { } hold)
			{
				HoldNextRead = null;
				Holding.Set();
				hold.Wait(TimeSpan.FromSeconds(10));
			}
			var count = (int)Math.Min(samples.Length, frames - frame);
			for (var i = 0; i < count; i++)
				samples[i] = (float)(frame + i) / frames;
			frame += count;
			return Math.Max(count, 0);
		}

		public long Seek(TimeSpan position) => frame = (long)(position.TotalSeconds * SampleRate);
		public void Dispose() { }
	}

	/// <summary>The iOS output's queue, which fills ahead as soon as it is made, read as the device would.</summary>
	private sealed class QueuedOutput : IAudioOutput
	{
		public readonly BufferedRender Queue;
		public QueuedOutput(int rate, int channels, AudioRenderCallback render) => Queue = new BufferedRender(render, rate, channels, TimeSpan.FromSeconds(2));
		public bool IsRunning { get; private set; }
		public void Start() => IsRunning = true;
		public void Stop() => IsRunning = false;
		public int BufferedFrames => Queue.BufferedFrames;
		public void Discard() => Queue.Discard();
		public void Dispose() => Queue.Dispose();
	}

	[TestMethod]
	[DataRow(0)]
	[DataRow(150)]
	public void FirstSoundIsFromTheSavedPlace(int msBeforeSeek)
	{
		QueuedOutput? output = null;
		using var player = new AudioFilePlayer(new WhereSource(TimeSpan.FromHours(6)), (rate, channels, render) => output = new QueuedOutput(rate, channels, render));
		// The queue fills from the start of the book while the app goes on opening it.
		Thread.Sleep(msBeforeSeek);
		player.Speed = 4.5f;
		player.Seek(TimeSpan.FromHours(3));
		player.Play();
		Thread.Sleep(300);

		var heard = new float[4096];
		output!.Queue.Read(heard);
		var worst = 1f;
		foreach (var sample in heard)
			worst = Math.Min(worst, sample);
		Assert.IsTrue(worst > 0.45f, $"heard audio from {worst:P0} through the book; the saved place is 50%");
	}

	/// <summary>
	/// The saved place arrives while decoding is busy, so the seek waits for it: the 2 s already queued from the start
	/// of the book must still not be heard. It was, for about a second, until the queue next ran low.
	/// </summary>
	[TestMethod]
	public void FirstSoundIsFromTheSavedPlaceWhenDecodingIsBusy()
	{
		var source = new WhereSource(TimeSpan.FromHours(6));
		QueuedOutput? output = null;
		using var player = new AudioFilePlayer(source, (rate, channels, render) => output = new QueuedOutput(rate, channels, render));
		Thread.Sleep(300);
		Assert.IsTrue(output!.BufferedFrames > 0, "the queue filled from the start");

		// Empty the queue a little, so the producer decodes again, and hold that decode.
		var release = new ManualResetEventSlim();
		source.HoldNextRead = release;
		output.Queue.Read(new float[output.BufferedFrames * 3 / 4]);
		Assert.IsTrue(source.Holding.Wait(TimeSpan.FromSeconds(5)), "the producer never decoded again");

		player.Seek(TimeSpan.FromHours(3));
		player.Play();
		var heard = new float[512];
		output.Queue.Read(heard);
		release.Set();

		var worst = 1f;
		foreach (var sample in heard)
			worst = Math.Min(worst, sample);
		Assert.IsTrue(worst == 0 || worst > 0.45f, $"heard audio from {worst:P0} through the book; the saved place is 50%");
	}
}
