using AudioPlayer;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Threading;

namespace AudioPlayer.Tests;

[TestClass]
public class ReadAheadSourceTests
{
	/// <summary>Each sample is its own frame number; reads can be made slow, as a locked phone's disk can be.</summary>
	private sealed class CountingSource(long frames) : IPcmSource
	{
		private long frame;
		public volatile int DelayMs;
		public int SampleRate => 1000;
		public int Channels => 1;
		public TimeSpan Duration => TimeSpan.FromSeconds(frames / 1000.0);

		public int Read(Span<float> samples)
		{
			if (DelayMs > 0)
				Thread.Sleep(DelayMs);
			var count = (int)Math.Min(samples.Length, frames - frame);
			for (var i = 0; i < count; i++)
				samples[i] = frame + i;
			frame += count;
			return Math.Max(count, 0);
		}

		public long Seek(TimeSpan position) => frame = (long)(position.TotalSeconds * 1000);
		public void Dispose() { }
	}

	[TestMethod]
	public void ReadsEverySampleInOrderToTheEnd()
	{
		using var source = new ReadAheadSource(new CountingSource(50_000), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));
		var buffer = new float[777];
		long expected = 0;
		int count;
		while ((count = source.Read(buffer)) > 0)
			for (var i = 0; i < count; i++)
				Assert.AreEqual(expected++, buffer[i]);
		Assert.AreEqual(50_000, expected);
	}

	[TestMethod]
	public void FillsAheadThenWaits()
	{
		using var source = new ReadAheadSource(new CountingSource(1_000_000), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(20));
		Thread.Sleep(300);
		Assert.IsTrue(source.Queued >= 30_000 && source.Queued <= 30_000 + 4096, $"queued {source.Queued}");
	}

	[TestMethod]
	public void SeekGivesTheNewPlaceAtOnceAndNothingOld()
	{
		var inner = new CountingSource(1_000_000);
		using var source = new ReadAheadSource(inner, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(20));
		Thread.Sleep(100);
		inner.DelayMs = 30;
		for (var round = 0; round < 20; round++)
		{
			var at = 100_000 + round * 37_000;
			Assert.AreEqual(at, source.Seek(TimeSpan.FromMilliseconds(at)));
			var buffer = new float[500];
			var count = source.Read(buffer);
			Assert.IsTrue(count > 0);
			Assert.AreEqual(at, buffer[0], $"round {round}: first sample after the seek");
			for (var i = 1; i < count; i++)
				Assert.AreEqual(buffer[i - 1] + 1, buffer[i]);
		}
	}

	[TestMethod]
	public void ASlowReadIsNotFeltWhileAheadIsQueued()
	{
		var inner = new CountingSource(1_000_000);
		using var source = new ReadAheadSource(inner, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(20));
		Thread.Sleep(300);
		inner.DelayMs = 2000;
		var watch = System.Diagnostics.Stopwatch.StartNew();
		var buffer = new float[1000];
		for (var i = 0; i < 10; i++)
			source.Read(buffer);
		Assert.IsTrue(watch.ElapsedMilliseconds < 100, $"waited {watch.ElapsedMilliseconds} ms");
	}
}
