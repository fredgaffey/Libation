// When iOS finished loading the app's native libraries: this framework's initializer runs then, before .NET starts.
// The app reads it at Main, so startup.log can split the time before Main between iOS loading the app and .NET starting.
#include <sys/time.h>

static double loaded_at;

__attribute__((constructor)) static void libation_launch_clock(void)
{
	struct timeval now;
	gettimeofday(&now, 0);
	loaded_at = now.tv_sec + now.tv_usec / 1e6;
}

__attribute__((visibility("default"))) double libation_libraries_loaded_at(void)
{
	return loaded_at;
}
