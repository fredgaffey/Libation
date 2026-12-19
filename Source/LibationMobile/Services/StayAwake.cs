using System;
using System.Threading;

namespace LibationMobile.Services;

/// <summary>
/// Keeps the screen from locking while the app is open, so the phone keeps answering the computer (iOS pauses an app
/// once the screen locks). On by remote command ("stay-awake:on"), and by itself while the book server is sending a
/// book, until a couple of minutes after the last one ends.
/// </summary>
public static class StayAwake
{
	/// <summary>The platform's switch (iOS: the idle timer). Called on any thread.</summary>
	public static Action<bool>? Platform { get; set; }

	private static readonly Lock locker = new();
	private static bool asked;
	private static int transfers;
	private static Timer? release;

	public static bool IsOn { get; private set; }

	/// <summary>The remote command: "on" or "off".</summary>
	public static string Command(string argument)
	{
		var on = argument.Trim().ToLowerInvariant() is "on" or "1" or "true" or "";
		lock (locker)
		{
			asked = on;
			Apply();
		}
		return on ? "staying awake while the app is open" : $"screen may lock again{(transfers > 0 ? " once the book transfer ends" : "")}";
	}

	/// <summary>Held while a transfer runs: the screen stays on until two minutes after the last ends.</summary>
	public static IDisposable Transfer()
	{
		lock (locker)
		{
			transfers++;
			release?.Dispose();
			release = null;
			Apply();
		}
		return new Releaser();
	}

	private sealed class Releaser : IDisposable
	{
		private int disposed;

		public void Dispose()
		{
			if (Interlocked.Exchange(ref disposed, 1) == 1)
				return;
			lock (locker)
			{
				transfers--;
				if (transfers == 0)
					release = new Timer(_ => { lock (locker) { release = null; Apply(); } }, null, TimeSpan.FromMinutes(2), Timeout.InfiniteTimeSpan);
			}
		}
	}

	private static void Apply()
	{
		var on = asked || transfers > 0 || release is not null;
		if (on == IsOn)
			return;
		IsOn = on;
		Console.WriteLine(on ? "Staying awake" : "No longer keeping the screen on");
		Platform?.Invoke(on);
	}
}
