using Android.Content;
using LibationMobile.Services;
using System;
using System.IO;
using System.Threading.Tasks;

namespace LibationMobile.Android;

/// <summary>
/// Installs a newer build from speechwarp.pebnum.com: downloads the APK, then hands it to Android's installer, which
/// asks before installing (and, the first time, for leave to install apps from Libation).
/// </summary>
public static class AndroidUpdater
{
	public static async Task InstallAsync(Context context, RemoteLog.UpdateInfo info)
	{
		var path = Path.Combine(context.CacheDir!.AbsolutePath, "updates", "libation.apk");
		await RemoteLog.DownloadAsync(info.InstallUrl!, path);
		Console.WriteLine($"Update build {info.Build} downloaded ({new FileInfo(path).Length / (1024 * 1024)} MB), asking to install");
		var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(context, context.PackageName + ".updates", new Java.IO.File(path));
		var intent = new Intent(Intent.ActionView)
			.SetDataAndType(uri, "application/vnd.android.package-archive")
			.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
		context.StartActivity(intent);
	}
}
