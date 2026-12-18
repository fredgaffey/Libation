using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;

namespace LibationMobile.Android;

[Application]
public class Application : AvaloniaAndroidApplication<App>
{
	protected Application(nint javaReference, JniHandleOwnership transfer) : base(javaReference, transfer) { }

	/// <summary>Keeps downloads running in the background.</summary>
	public static readonly DownloadService.Work Downloads = new();

	public override void OnCreate()
	{
		base.OnCreate();
		// First, so everything after is logged to speechwarp.pebnum.com too.
		var (model, release) = (global::Android.OS.Build.Model, global::Android.OS.Build.VERSION.Release);
		LibationMobile.Services.RemoteLog.Start(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
			$"android {model} {release}",
			PackageManager?.GetPackageInfo(PackageName!, 0)?.VersionName ?? "?",
			PackageManager?.GetPackageInfo(PackageName!, 0)?.LongVersionCode ?? 0,
			ApplicationInfo?.SourceDir);
		LibationMobile.Services.RemoteLog.Installer = info => AndroidUpdater.InstallAsync(this, info);
		AndroidDiagnostics.ReportLastExit(this);
		LibationMobile.Services.MobileData.Platform = new AndroidNetworkState(this);
		// Downloads keep the app running in the background, as iOS's background tasks do there.
		LibationMobile.Services.FileTransfer.BackgroundWork = Downloads;
	}

	protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
		=> base.CustomizeAppBuilder(builder).WithInterFont();
}
