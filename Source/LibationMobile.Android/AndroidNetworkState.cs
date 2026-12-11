using Android.Content;
using Android.Net;
using LibationMobile.Services;

namespace LibationMobile.Android;

/// <summary>The connection as Android sees it: "metered" is a mobile network, or a hotspot Android knows is one.</summary>
public sealed class AndroidNetworkState(Context context) : INetworkState
{
	private readonly ConnectivityManager? connectivity = (ConnectivityManager?)context.GetSystemService(Context.ConnectivityService);

	public bool IsOnMobileData => connectivity?.IsActiveNetworkMetered ?? false;
}
