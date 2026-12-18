using System;
using System.Runtime.InteropServices;
using UIKit;

namespace LibationMobile.iOS;

public class Application
{
	static void Main(string[] args)
	{
		// The first of the app's own code to run: what comes before is iOS and .NET starting the process.
		// When iOS had loaded the native libraries, so the time before Main splits into iOS loading the app and .NET starting.
		try
		{
			if (LibrariesLoadedAt() is > 0 and var seconds)
				LibationMobile.Services.StartupLog.MarkAt("libraries", DateTime.UnixEpoch.AddSeconds(seconds));
		}
		catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
		{
			// A build without the widget's framework.
		}
		LibationMobile.Services.StartupLog.Mark("main");
		UIApplication.Main(args, null, typeof(AppDelegate));
	}

	[DllImport("@rpath/LibationWidgetBridge.framework/LibationWidgetBridge", EntryPoint = "libation_libraries_loaded_at")]
	private static extern double LibrariesLoadedAt();
}
