using Android.App;
using Android.Content.PM;
using Avalonia.Android;

namespace LibationMobile.Android;

[Activity(
	Label = "Libation",
	Theme = "@style/MyTheme.NoActionBar",
	Icon = "@mipmap/ic_launcher",
	MainLauncher = true,
	ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
	protected override void OnResume()
	{
		base.OnResume();
		// Downloads picked up at launch start before the app is on screen, when Android will not let them keep it running.
		LibationMobile.Android.Application.Downloads.OnScreen();
	}
}
