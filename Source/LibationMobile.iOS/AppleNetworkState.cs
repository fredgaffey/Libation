using LibationMobile.Services;
using Network;

namespace LibationMobile.iOS;

/// <summary>
/// The connection as iOS sees it. "Expensive" is a mobile network, and also Wi-Fi from a phone's hotspot, which uses
/// that phone's plan just the same.
/// </summary>
public sealed class AppleNetworkState : INetworkState
{
	private readonly NWPathMonitor monitor = new();
	private volatile bool expensive;

	public AppleNetworkState()
	{
		monitor.SnapshotHandler = path => expensive = path.IsExpensive;
		monitor.SetQueue(CoreFoundation.DispatchQueue.DefaultGlobalQueue);
		monitor.Start();
	}

	public bool IsOnMobileData => expensive;
}
