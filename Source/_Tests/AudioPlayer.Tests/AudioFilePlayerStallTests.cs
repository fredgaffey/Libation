using AudioPlayer;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace AudioPlayer.Tests;

/// <summary>
/// A streamed book whose next bytes Audible does not send: the decoding thread waits in the source's Read. The screen
/// reads the position, seeks and changes speed meanwhile, and must not wait with it, or the app freezes.
/// </summary>
[TestClass]
public class AudioFilePlayerStallTests
{
	private sealed class StallingSource : IPcmSource
	{
		public readonly ManualResetEventSlim Stalled = new();
		public readonly ManualResetEventSlim Release = new();
		public long? SeekedTo;
		private volatile bool stall;

		public int SampleRate => 44100;
		public int Channels => 1;
		public TimeSpan Duration => TimeSpan.FromHours(1);

		public void StallNextRead() => stall = true;

		public int Read(Span<float> samples)
		{
			if (stall)
			{
				stall = false;
				Stalled.Set();
				Release.Wait(TimeSpan.FromSeconds(30));
			}
			samples.Fill(0.1f);
			return samples.Length;
		}

		public long Seek(TimeSpan position) => (long)(SeekedTo = (long)(position.TotalSeconds * SampleRate));
		public void Dispose() { }
	}

	/// <summary>Calls the player's render callback on its own thread when asked, as the device's audio thread does.</summary>
	private sealed class ManualOutput(AudioRenderCallback render) : IAudioOutput
	{
		public bool IsRunning { get; private set; }
		public void Start() => IsRunning = true;
		public void Stop() => IsRunning = false;
		public Task RenderOnce() => Task.Run(() => render(new float[4096]));
		public void Dispose() { }
	}

	[TestMethod]
	public async Task ScreenDoesNotWaitWhileDecodingWaitsOnTheNetwork()
	{
		var source = new StallingSource();
		ManualOutput? output = null;
		using var player = new AudioFilePlayer(source, (_, _, render) => output = new ManualOutput(render));

		// Decode a little, so there is a position to report.
		await output!.RenderOnce();
		var before = player.Position;

		source.StallNextRead();
		var stuck = output.RenderOnce();
		Assert.IsTrue(source.Stalled.Wait(TimeSpan.FromSeconds(5)), "the render never reached the source");

		var watch = Stopwatch.StartNew();
		var during = player.Position;
		player.Speed = 3;
		player.Seek(TimeSpan.FromMinutes(10));
		var afterSeek = player.Position;
		_ = player.SourceSyllablesPerSecond;
		watch.Stop();
		Assert.IsTrue(watch.ElapsedMilliseconds < 500, $"the screen waited {watch.ElapsedMilliseconds} ms for the network");
		Assert.AreEqual(before, during, "while decoding is busy, the last position is reported");
		Assert.AreEqual(TimeSpan.FromMinutes(10), afterSeek, "a seek left for later still shows where it is going");
		Assert.AreEqual(3f, player.Speed);
		Assert.IsNull(source.SeekedTo, "the source is not touched while it is busy");

		// The network answers: the next render makes the waiting seek and speed change.
		source.Release.Set();
		await stuck;
		await output.RenderOnce();
		Assert.AreEqual(10L * 60 * 44100, source.SeekedTo);
		Assert.AreEqual(3f, player.Speed);
	}

	[TestMethod]
	public void SeekWhenIdleIsImmediate()
	{
		var source = new StallingSource();
		using var player = new AudioFilePlayer(source, (_, _, render) => new ManualOutput(render));
		player.Seek(TimeSpan.FromSeconds(30));
		Assert.AreEqual(30L * 44100, source.SeekedTo);
	}
}
