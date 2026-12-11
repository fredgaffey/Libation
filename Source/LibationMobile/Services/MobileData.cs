using System;
using System.Threading;
using System.Threading.Tasks;

namespace LibationMobile.Services;

/// <summary>What kind of connection the phone has now. Set by the platform head.</summary>
public interface INetworkState
{
	/// <summary>On a mobile network (or a hotspot from one, where the platform can tell), not Wi-Fi.</summary>
	bool IsOnMobileData { get; }
}

/// <summary>
/// Downloads wait for Wi-Fi unless downloading on mobile data is turned on in Settings, or allowed for that download
/// from its menu: a book can be a gigabyte, too much for a phone plan or a friend's hotspot.
/// </summary>
public static class MobileData
{
	public static INetworkState? Platform { get; set; }

	public static bool IsOnMobileData => Platform?.IsOnMobileData ?? false;

	/// <summary>
	/// Whether the download running on this async flow may use mobile data: read by the iOS background downloader. Set
	/// by the method that starts the download, with what <see cref="WaitAsync"/> returned: a value set inside an async
	/// method is not seen by its caller.
	/// </summary>
	private static readonly AsyncLocal<bool> allowed = new();
	public static bool IsAllowedHere
	{
		get => allowed.Value;
		set => allowed.Value = value;
	}

	/// <summary>
	/// Return once this download may go ahead: at once on Wi-Fi, or if mobile data is allowed; otherwise when Wi-Fi
	/// comes back, or <paramref name="allowedNow"/> says it was allowed after all.
	/// </summary>
	/// <param name="waiting">Told true while it waits, then false.</param>
	/// <returns>Whether it may go on over mobile data, should the phone leave Wi-Fi.</returns>
	public static async Task<bool> WaitAsync(MobileSettings settings, Func<bool> allowedNow, Action<bool> waiting, CancellationToken token)
	{
		var shown = false;
		try
		{
			while (!settings.DownloadOnMobileData && !allowedNow() && IsOnMobileData)
			{
				if (!shown)
				{
					shown = true;
					waiting(true);
				}
				await Task.Delay(TimeSpan.FromSeconds(5), token);
			}
		}
		finally
		{
			if (shown)
				waiting(false);
		}
		return settings.DownloadOnMobileData || allowedNow();
	}
}
