using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using LibationMobile.Services;
using System;
using System.Threading;

namespace LibationMobile.Android;

/// <summary>
/// Keeps the app running while books download and are made playable, with a notification saying so. Without it Android
/// froze the app as soon as it left the screen: on 2026-12-01 every download stopped part way, and a finished one sat
/// "Downloading, 90%" for good, its conversion to a playable file paused.
/// </summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class DownloadService : Service
{
	private const int NOTIFICATION_ID = 7101;
	private const string CHANNEL = "downloads";

	public override IBinder? OnBind(Intent? intent) => null;

	public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
	{
		var manager = (NotificationManager)GetSystemService(NotificationService)!;
		if (Build.VERSION.SdkInt >= BuildVersionCodes.O && manager.GetNotificationChannel(CHANNEL) is null)
			manager.CreateNotificationChannel(new NotificationChannel(CHANNEL, "Downloads", NotificationImportance.Low));
		var open = PendingIntent.GetActivity(this, 0, PackageManager!.GetLaunchIntentForPackage(PackageName!), PendingIntentFlags.Immutable);
#pragma warning disable CA1422 // The builder without a channel is only used below Android 8.
		var builder = Build.VERSION.SdkInt >= BuildVersionCodes.O ? new Notification.Builder(this, CHANNEL) : new Notification.Builder(this);
#pragma warning restore CA1422
		var notification = builder
			.SetContentTitle("Downloading books")
			.SetContentText("Libation keeps going while the books download.")
			.SetSmallIcon(global::Android.Resource.Drawable.StatSysDownload)
			.SetContentIntent(open)
			.SetOngoing(true)
			.Build();
		if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
			StartForeground(NOTIFICATION_ID, notification, ForegroundService.TypeDataSync);
		else
			StartForeground(NOTIFICATION_ID, notification);
		return StartCommandResult.NotSticky;
	}

	/// <summary>Started with the first piece of work, stopped when the last ends.</summary>
	public sealed class Work : IBackgroundWork
	{
		private int running;
		/// <summary>Android refused the service, the app not being on screen: started when it is.</summary>
		private volatile bool refused;

		/// <summary>The app is on screen: start the service now if it was refused while work runs.</summary>
		public void OnScreen()
		{
			if (refused && Volatile.Read(ref running) > 0)
				Change(start: true);
		}

		public IDisposable Begin(string name)
		{
			if (Interlocked.Increment(ref running) == 1)
				Change(start: true);
			return new End(this);
		}

		private void Change(bool start)
		{
			refused = false;
			var context = global::Android.App.Application.Context;
			var intent = new Intent(context, typeof(DownloadService));
			try
			{
				if (!start)
					context.StopService(intent);
				else if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
					context.StartForegroundService(intent);
				else
					context.StartService(intent);
			}
			catch (Exception ex)
			{
				// Started from the background, which newer Android refuses: the download still runs while the app does.
				Console.WriteLine($"Download service not {(start ? "started" : "stopped")}: {ex.Message}");
				refused = start;
			}
		}

		private sealed class End(Work work) : IDisposable
		{
			private int done;

			public void Dispose()
			{
				if (Interlocked.Exchange(ref done, 1) == 0 && Interlocked.Decrement(ref work.running) == 0)
					work.Change(start: false);
			}
		}
	}
}
