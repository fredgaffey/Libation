using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Avalonia.Android;

namespace LibationMobile.Android;

[Activity(
	Label = "Libation",
	Theme = "@style/MyTheme.NoActionBar",
	Icon = "@mipmap/ic_launcher",
	MainLauncher = true,
	// One of it: a podcast shared from another app opens in the app already running, not a second copy over that app.
	LaunchMode = LaunchMode.SingleTask,
	ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
// A podcast or episode shared from a podcast app: a link, often with its title.
[IntentFilter([Intent.ActionSend], Categories = [Intent.CategoryDefault], DataMimeType = "text/plain", Label = "Libation")]
public class MainActivity : AvaloniaMainActivity
{
	protected override void OnCreate(Bundle? savedInstanceState)
	{
		base.OnCreate(savedInstanceState);
		// Not when Android recreates it, as on rotating: the share was handled the first time.
		if (savedInstanceState is null)
			TakeShared(Intent);
	}

	protected override void OnNewIntent(Intent? intent)
	{
		base.OnNewIntent(intent);
		TakeShared(intent);
	}

	private static void TakeShared(Intent? intent)
	{
		if (intent?.Action != Intent.ActionSend)
			return;
		var text = intent.GetStringExtra(Intent.ExtraText);
		var subject = intent.GetStringExtra(Intent.ExtraSubject);
		// Some apps put the title in the subject and only the link in the text.
		var shared = string.IsNullOrWhiteSpace(subject) || text?.Contains(subject) == true ? text : $"{subject} {text}";
		if (!string.IsNullOrWhiteSpace(shared))
			LibationMobile.Services.SharedLinks.Receive(shared);
	}

	protected override void OnResume()
	{
		base.OnResume();
		// Downloads picked up at launch start before the app is on screen, when Android will not let them keep it running.
		LibationMobile.Android.Application.Downloads.OnScreen();
	}
}
