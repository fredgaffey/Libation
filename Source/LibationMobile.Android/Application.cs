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
		// Downloads keep the app running in the background, as iOS's background tasks do there.
		LibationMobile.Services.FileTransfer.BackgroundWork = Downloads;
	}

	protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
		=> base.CustomizeAppBuilder(builder).WithInterFont();
}
