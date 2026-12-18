using AudioPlayer;
using AudioToolbox;
using AVFoundation;
using Foundation;
using System;
using System.Buffers;

namespace LibationMobile.iOS;

/// <summary>
/// Plays through AVAudioEngine. A source node pulls interleaved samples from the render callback and hands them
/// to the engine one channel at a time, which is the layout Apple's standard format uses.
/// </summary>
public sealed class AppleAudioOutput : IAudioOutput
{
	/// <summary>Made again when iOS leaves it unusable: after its media services restart, or a refused start (-50).</summary>
	private AVAudioEngine engine = new();
	private AVAudioSourceNode sourceNode;
	/// <summary>Decoding and speed change run ahead on their own thread; the real-time callback only copies.</summary>
	private readonly BufferedRender buffer;
	/// <summary>
	/// Sped-up audio queued for the device, refilled when half is left. Short, so a change of speed is heard within
	/// half a second. It was 2 s to ride out slow reads of the file, which left a book opened where it was left playing
	/// its start; downloaded books are now decoded 30 s ahead instead (ReadAheadSource), and speeding up what is
	/// already decoded never stalls.
	/// </summary>
	private static readonly TimeSpan BufferAhead = TimeSpan.FromSeconds(0.5);
	private readonly int channels;
	private readonly AVAudioFormat format;
	private NSObject configurationObserver;
	private readonly NSObject resetObserver;
	private readonly NSObject routeObserver;
	/// <summary>Whether playback should be running, so the engine can be restarted when iOS stops it.</summary>
	private volatile bool wantRunning;
	/// <summary>The output last started: the one a call or another app interrupts.</summary>
	private static AppleAudioOutput? current;

	/// <summary>
	/// Whether the book is meant to be playing. Unlike the engine, which iOS stops itself as a call comes in, often
	/// before the app hears of the call, this still says the book was playing.
	/// </summary>
	public static bool IsMeantToPlay => current?.wantRunning == true;

	/// <summary>
	/// A call or another app has taken the audio: stop meaning to play, so a route change during the call (to the
	/// earpiece, or AirPods switching to the call) does not try to start the book again over it.
	/// </summary>
	public static void Interrupted()
	{
		if (current is not { } output)
			return;
		output.wantRunning = false;
		output.engine.Pause();
	}

	public bool IsRunning => engine.Running;
	public int BufferedFrames => buffer.BufferedFrames;
	public void Discard() => buffer.Discard();

	public AppleAudioOutput(int sampleRate, int channels, AudioRenderCallback render)
	{
		this.channels = channels;
		buffer = new BufferedRender(render, sampleRate, channels, BufferAhead);

		UsePlaybackSession();

		format = new AVAudioFormat(sampleRate, (uint)channels);
		sourceNode = new AVAudioSourceNode(format, Render);
		configurationObserver = BuildEngine();

		// iOS's audio server restarted ("Server was dead"): every engine made before is dead with it, and starting
		// one fails with -50 until the app is closed. Make a new one, and carry on if the book was playing.
		resetObserver = AVAudioSession.Notifications.ObserveMediaServicesWereReset((_, _) =>
		{
			Console.WriteLine("Audio services were reset: making the audio engine again");
			UsePlaybackSession();
			RebuildEngine();
			if (wantRunning)
			{
				try { StartEngine(); }
				catch (InvalidOperationException ex) { wantRunning = false; Console.WriteLine($"Audio could not restart after the reset: {ex.Message}"); }
			}
		});

		// AirPods or headphones going away: stop here and now, so the restart above cannot play the book out of
		// the speaker before the player hears about it and pauses.
		routeObserver = AVAudioSession.Notifications.ObserveRouteChange((_, e) =>
		{
			if (e.Reason == AVAudioSessionRouteChangeReason.OldDeviceUnavailable)
			{
				wantRunning = false;
				engine.Pause();
			}
		});
	}

	/// <summary>
	/// Playback category: keeps playing with the screen locked and ignores the silent switch, like any audiobook app.
	/// Long-form audio is what audiobook and podcast apps declare: pressing play then takes AirPods over from a Mac or
	/// iPad they are connected to, and routes to the speaker the listener last chose for long listening. Also set back
	/// after a voice prompt, which needs the microphone.
	/// </summary>
	public static void UsePlaybackSession()
	{
		var session = AVAudioSession.SharedInstance();
		if (!session.SetCategory(AVAudioSessionCategory.Playback.GetConstant()!.ToString(), AVAudioSessionMode.SpokenAudio.GetConstant()!.ToString(),
			AVAudioSessionRouteSharingPolicy.LongFormAudio, 0, out var error))
		{
			Console.WriteLine($"Long-form audio session refused ({error?.LocalizedDescription}), using plain playback");
			session.SetCategory(AVAudioSessionCategory.Playback, AVAudioSessionCategoryOptions.AllowAirPlay | AVAudioSessionCategoryOptions.AllowBluetoothA2DP);
			session.SetMode(AVAudioSessionMode.SpokenAudio, out _);
		}
	}

	/// <summary>Attach the source to the engine and get it ready. Returns the watch on its configuration.</summary>
	private NSObject BuildEngine()
	{
		engine.AttachNode(sourceNode);
		engine.Connect(sourceNode, engine.MainMixerNode, format);
		engine.Prepare();
		// iOS stops the engine when the audio route changes: headphones, Bluetooth or a car connecting or going
		// away. Without restarting it, the lock screen's play button does nothing until the app is opened.
		return NSNotificationCenter.DefaultCenter.AddObserver(AVAudioEngine.ConfigurationChangeNotification, _ => OnConfigurationChanged(), engine);
	}

	/// <summary>A new engine and source node in place of ones iOS has left unusable. The queued sound is kept.</summary>
	private void RebuildEngine()
	{
		NSNotificationCenter.DefaultCenter.RemoveObserver(configurationObserver);
		try
		{
			engine.Stop();
			engine.DetachNode(sourceNode);
		}
		catch (Exception ex)
		{
			Console.WriteLine($"Old audio engine would not stop: {ex.Message}");
		}
		sourceNode.Dispose();
		engine.Dispose();
		engine = new AVAudioEngine();
		sourceNode = new AVAudioSourceNode(format, Render);
		configurationObserver = BuildEngine();
	}

	private void OnConfigurationChanged()
	{
		engine.Connect(sourceNode, engine.MainMixerNode, format);
		engine.Prepare();
		if (!wantRunning)
			return;
		try
		{
			StartEngine();
		}
		catch (InvalidOperationException ex)
		{
			// Left stopped; the player sees it is not running and shows play.
			wantRunning = false;
			Console.WriteLine($"Audio could not restart after a route change: {ex.Message}");
		}
	}

	private unsafe int Render(ref bool isSilence, ref AudioTimeStamp timestamp, uint frameCount, AudioBuffers outputData)
	{
		var count = (int)frameCount * channels;
		var interleaved = ArrayPool<float>.Shared.Rent(count);
		try
		{
			var span = interleaved.AsSpan(0, count);
			buffer.Read(span);

			for (var c = 0; c < channels && c < outputData.Count; c++)
			{
				var channel = (float*)outputData[c].Data;
				for (var f = 0; f < frameCount; f++)
					channel[f] = span[f * channels + c];
			}
		}
		finally
		{
			ArrayPool<float>.Shared.Return(interleaved);
		}
		return 0;
	}

	public void Start()
	{
		current = this;
		wantRunning = true;
		try
		{
			StartEngine();
		}
		catch
		{
			wantRunning = false;
			throw;
		}
	}

	/// <summary>
	/// Start, and if iOS refuses, set the audio up again from scratch and try once more. After a long pause in the
	/// background, pressing play on headphones met "Session activation failed", then -50 on every press until the app
	/// was closed (2026-12): the session's category had been lost and the engine left unusable.
	/// </summary>
	private void StartEngine()
	{
		try
		{
			TryStartEngine();
		}
		catch (InvalidOperationException first)
		{
			Console.WriteLine($"{first.Message}: setting the audio up again");
			UsePlaybackSession();
			RebuildEngine();
			TryStartEngine();
			Console.WriteLine("Audio started after setting it up again");
		}
	}

	private void TryStartEngine()
	{
		// Taken back each time: a call, Siri or another app may have had the audio since.
		if (!AVAudioSession.SharedInstance().SetActive(true, out var sessionError))
			throw new InvalidOperationException($"Audio could not start: {sessionError?.LocalizedDescription ?? "another app has the audio"}");
		if (engine.Running)
			return;
		engine.StartAndReturnError(out var error);
		if (error is not null)
			throw new InvalidOperationException($"Audio could not start: {error.LocalizedDescription}");
	}

	public void Stop()
	{
		wantRunning = false;
		engine.Pause();
	}

	public void Dispose()
	{
		wantRunning = false;
		if (current == this)
			current = null;
		NSNotificationCenter.DefaultCenter.RemoveObserver(configurationObserver);
		resetObserver.Dispose();
		routeObserver.Dispose();
		engine.Stop();
		engine.DetachNode(sourceNode);
		sourceNode.Dispose();
		engine.Dispose();
		buffer.Dispose();
	}
}
