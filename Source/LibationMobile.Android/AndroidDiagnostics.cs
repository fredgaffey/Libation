using Android.App;
using Android.Content;
using LibationMobile.Services;
using System;
using System.IO;
using System.Linq;

namespace LibationMobile.Android;

/// <summary>Why the app's process last ended, as Android recorded it (killed for memory, crashed, swiped away), sent to speechwarp.pebnum.com.</summary>
public static class AndroidDiagnostics
{
	public static void ReportLastExit(Context context)
	{
		if (!RemoteLog.IsOn || !OperatingSystem.IsAndroidVersionAtLeast(30))
			return;
		try
		{
			var marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "last-exit-reported");
			var since = File.Exists(marker) && long.TryParse(File.ReadAllText(marker), out var t) ? t : 0;
			var manager = (ActivityManager?)context.GetSystemService(Context.ActivityService);
			var exits = manager?.GetHistoricalProcessExitReasons(context.PackageName, 0, 10)?.Where(e => e.Timestamp > since).OrderBy(e => e.Timestamp).ToList() ?? [];
			foreach (var exit in exits)
				RemoteLog.Add("diagnostic", $"Process ended {DateTimeOffset.FromUnixTimeMilliseconds(exit.Timestamp).ToLocalTime():yyyy-MM-dd HH:mm:ss}: " +
					$"reason {exit.Reason} ({(ApplicationExitInfoReason)exit.Reason}), importance {exit.Importance}, memory {exit.Pss / 1024} MB, {exit.Description}");
			if (exits.Count > 0)
				File.WriteAllText(marker, exits[^1].Timestamp.ToString());
		}
		catch (Exception ex)
		{
			Console.WriteLine($"Exit reasons not read: {ex.Message}");
		}
	}
}
