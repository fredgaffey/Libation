using UIKit;

namespace LibationMobile.iOS;

public class Application
{
	static void Main(string[] args)
	{
		// The first of the app's own code to run: what comes before is iOS and .NET starting the process.
		LibationMobile.Services.StartupLog.Mark("main");
		UIApplication.Main(args, null, typeof(AppDelegate));
	}
}
