using Avalonia;
using Avalonia.iOS;
using Foundation;
using System;
using System.Linq;
using LibationMobile.Services;

namespace LibationMobile.iOS;

[Register("AppDelegate")]
#pragma warning disable CA1711 // Identifiers should not have incorrect suffix
public partial class AppDelegate : AvaloniaAppDelegate<App>
#pragma warning restore CA1711
{
	protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
	{
		StartupLog.Mark("delegate");
		// First, so everything after is logged to speechwarp.pebnum.com too.
		RemoteLog.Start(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			$"ios {AppleDiagnostics.Model()} {UIKit.UIDevice.CurrentDevice.SystemVersion}",
			NSBundle.MainBundle.ObjectForInfoDictionary("CFBundleShortVersionString")?.ToString() ?? "?",
			long.TryParse(NSBundle.MainBundle.ObjectForInfoDictionary("CFBundleVersion")?.ToString(), out var build) ? build : 0,
			NSBundle.MainBundle.ExecutablePath);
		// A newer build: Apple's own installer, from the manifest on speechwarp.pebnum.com. It asks, then installs over this one.
		// Remote commands arrive off the main thread, and UIKit opens links only on it.
		RemoteLog.Installer = info =>
		{
			UIKit.UIApplication.SharedApplication.InvokeOnMainThread(() =>
				UIKit.UIApplication.SharedApplication.OpenUrl(new NSUrl(info.InstallUrl!), new UIKit.UIApplicationOpenUrlOptions(), null));
			return System.Threading.Tasks.Task.CompletedTask;
		};
		AppleDiagnostics.Start();
		// iOS plays through Apple's own audio stack: it keeps playing in the background and on the lock screen,
		// and it works in the simulator, which SoundFlow's native libraries do not.
		// Downloaded books are decoded 30 s ahead, so a slow read of the file is not heard as a gap.
		AudioBackend.OpenSource = path => new AudioPlayer.ReadAheadSource(new AppleAudioFileSource(path));
		AudioBackend.OpenStream = stream => new AppleStreamSource(stream);
		AudioBackend.CreateOutput = (sampleRate, channels, render) => new AppleAudioOutput(sampleRate, channels, render);
#if DEBUG
		if (Environment.GetEnvironmentVariable("LIBATION_SILENT_AUDIO") == "1")
			AudioBackend.CreateOutput = (sampleRate, channels, render) => new SilentAudioOutput(sampleRate, channels, render);
#endif
		var mediaSession = new AppleMediaSession();
		MediaSession.Platform = mediaSession;
		HomeWidget.Platform = new AppleHomeWidget(mediaSession);
		DocumentViewer.Platform = new AppleDocumentViewer();
		DeviceOwnerCheck.Platform = new AppleDeviceOwnerCheck();
		CompanionViewer.Platform = new AppleCompanionViewer();
		Sharing.Platform = new AppleFileSharer();
		ListeningContext.Platform = new AppleListeningContext();
		VoicePrompt.Platform = new AppleVoicePrompt();
		// Slow voices speak ahead to disk while the phone charges: with the book open, and overnight.
		UIKit.UIDevice.CurrentDevice.BatteryMonitoringEnabled = true;
		Voicing.OvernightVoicing.Register();
		// The GPU only while on screen: iOS refuses it to apps in the background.
		Kokoro.KokoroGpu.WatchAppState();
		DocumentText.Pdf = new ApplePdfReader();
		BookVoice.Platform = new AppleBookVoice();
		Transcriber.Platform = new AppleTranscriber();
		Transcriber.Work = new AppleTranscriptionWork();
		AudioBackend.Route = AppleAudioRoute.Describe;
		AudioEncoder.Platform = new AppleAudioEncoder();
		StayAwake.Platform = on => UIKit.UIApplication.SharedApplication.BeginInvokeOnMainThread(() => UIKit.UIApplication.SharedApplication.IdleTimerDisabled = on);
		// Created at launch, so a download that finished while the app was closed is delivered.
		FileTransfer.Platform = new AppleFileTransfer();
		MobileData.Platform = new AppleNetworkState();
		FileTransfer.BackgroundWork = new AppleBackgroundWork();
#if DEBUG
		// LIBATION_OVERNIGHT_TEST=SECONDS: overnight voicing of the newest voiced book in Heart, for that long, now.
		if (Environment.GetEnvironmentVariable("LIBATION_OVERNIGHT_TEST") is { Length: > 0 } overnight)
			System.Threading.Tasks.Task.Run(() =>
			{
				var voiced = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Voiced");
				var text = System.IO.Directory.EnumerateFiles(voiced, "text.txt", System.IO.SearchOption.AllDirectories).OrderByDescending(System.IO.File.GetLastWriteTimeUtc).First();
				Voicing.OvernightVoicing.Ask(new Voicing.OvernightVoicing.Job(text, "kokoro:af_heart", 0));
				var done = Voicing.OvernightVoicing.VoiceAhead(default, TimeSpan.FromSeconds(int.Parse(overnight)));
				Console.WriteLine($"LIBATION_TEST overnight: finished={done}");
			});
		// LIBATION_KOKORO_BENCH=SECONDS[:VOICE]: how fast Kokoro speaks on this device, writing nothing and playing nothing.
		if (Environment.GetEnvironmentVariable("LIBATION_KOKORO_BENCH") is { Length: > 0 } bench)
			System.Threading.Tasks.Task.Run(() => Kokoro.KokoroBench.Run(bench));
		// LIBATION_INTERRUPT_TEST=FILE.m4a: a call coming and going while FILE plays at no volume; the result goes beside FILE.
		if (Environment.GetEnvironmentVariable("LIBATION_INTERRUPT_TEST") is { Length: > 0 } interruptFile)
			System.Threading.Tasks.Task.Run(() => InterruptTest(mediaSession, interruptFile));
#endif
		StartupLog.Mark("services");
		return base.CustomizeAppBuilder(builder).WithInterFont();
	}

#if DEBUG
	private static async System.Threading.Tasks.Task InterruptTest(AppleMediaSession session, string file)
	{
		var report = new System.Text.StringBuilder();
		try
		{
			using var player = new AudioPlayer.AudioFilePlayer(new AppleAudioFileSource(file), AudioBackend.CreateOutput, AudioBackend.CreateStretcher) { Volume = 0 };
			session.PlayRequested += () => { if (!player.IsPlaying) player.Play(); };
			session.PauseRequested += () => { if (player.IsPlaying) player.Pause(); };
			void Interruption(bool began) => NSNotificationCenter.DefaultCenter.PostNotificationName(AVFoundation.AVAudioSession.InterruptionNotification,
				AVFoundation.AVAudioSession.SharedInstance(), NSDictionary.FromObjectsAndKeys(
					[NSNumber.FromNUInt(began ? 1u : 0u), NSNumber.FromNUInt(1)],
					[new NSString("AVAudioSessionInterruptionTypeKey"), new NSString("AVAudioSessionInterruptionOptionKey")]));

			player.Play();
			await System.Threading.Tasks.Task.Delay(1000);
			report.AppendLine($"playing before the call: {player.IsPlaying}, at {player.Position}");
			// As when the player has already shown the stopped engine as paused before the call is heard of.
			session.Update(player.Position, 1, isPlaying: false);
			Interruption(began: true);
			await System.Threading.Tasks.Task.Delay(1000);
			var heldAt = player.Position;
			report.AppendLine($"during the call: playing={player.IsPlaying} meantToPlay={AppleAudioOutput.IsMeantToPlay} at {heldAt}");
			Interruption(began: false);
			await System.Threading.Tasks.Task.Delay(1500);
			report.AppendLine($"after the call: playing={player.IsPlaying} at {player.Position} (held at {heldAt})");
			player.Pause();
		}
		catch (Exception ex)
		{
			report.AppendLine($"failed: {ex}");
		}
		System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(file)!, "interrupt.txt"), report.ToString());
	}
#endif

	/// <summary>iOS woke the app because the background download session has news.</summary>
	[Export("application:handleEventsForBackgroundURLSession:completionHandler:")]
	public void HandleEventsForBackgroundUrl(UIKit.UIApplication application, string sessionIdentifier, Action completionHandler)
	{
		if (sessionIdentifier == AppleFileTransfer.SESSION_ID)
			AppleFileTransfer.BackgroundEventsHandled = completionHandler;
		else
			completionHandler();
	}
}
