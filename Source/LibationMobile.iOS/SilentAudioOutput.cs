#if DEBUG
using AudioPlayer;
using System;
using System.Threading;

namespace LibationMobile.iOS;

/// <summary>
/// Debug builds, with LIBATION_SILENT_AUDIO=1: an output that takes the sound at the speed it would be heard and drops
/// it. The simulator's player then runs with no sound and without Apple's audio engine, which hangs when the Mac's
/// sound service does.
/// </summary>
public sealed class SilentAudioOutput(int sampleRate, int channels, AudioRenderCallback render) : IAudioOutput
{
	private const int FRAMES = 1024;
	private Timer? timer;

	public bool IsRunning => timer is not null;

	public void Start()
	{
		var buffer = new float[FRAMES * channels];
		timer ??= new Timer(_ =>
		{
			Array.Clear(buffer);
			render(buffer);
		}, null, 0, FRAMES * 1000 / sampleRate);
	}

	public void Stop()
	{
		timer?.Dispose();
		timer = null;
	}

	public void Dispose() => Stop();
}
#endif
