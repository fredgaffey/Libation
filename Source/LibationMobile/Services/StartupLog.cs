using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace LibationMobile.Services;

/// <summary>
/// How long each step of opening the app took, one line per launch in startup.log beside the other data files, so a
/// slow start on the phone can be read later and pinned on a step. Times are milliseconds since the process started.
/// </summary>
/// <remarks>
/// The hot path, in order: the framework starts (<c>framework</c>); <see cref="ViewModels.MainViewModel"/>'s constructor
/// reads the data files (<c>settings</c> to <c>voiced</c>); the window appears (<c>shown</c>); the library is listed
/// from its cache (<c>library</c>); the last book goes back in the mini player (<c>last book</c>). Nothing on it waits
/// for Audible: the library, positions and sign-in renewal are fetched afterwards.
/// </remarks>
public static class StartupLog
{
	private const int KEEP = 50;

	private static readonly DateTime processStarted = ProcessStart();
	private static readonly List<string> steps = [];
	private static string? path;
	private static bool written;
	private static bool shown;
	private static bool finished;

	/// <summary>Where to write: the data directory, known once the main view model is made.</summary>
	public static void WriteTo(string dataDirectory) => path = Path.Combine(dataDirectory, "startup.log");

	/// <summary>Note that <paramref name="step"/> has just finished.</summary>
	public static void Mark(string step)
	{
		if (written)
			return;
		lock (steps)
			steps.Add($"{step} {Elapsed()}");
	}

	/// <summary>Note that <paramref name="step"/> finished at <paramref name="utc"/>, measured before .NET was running.</summary>
	public static void MarkAt(string step, DateTime utc)
	{
		var ms = (long)(utc - processStarted).TotalMilliseconds;
		if (written || ms < 0 || ms > 600_000)
			return;
		lock (steps)
			steps.Add($"{step} {ms}");
	}

	/// <summary>The window has appeared; written once the start has finished too, whichever comes first.</summary>
	public static void Shown()
	{
		if (shown)
			return;
		Mark("shown");
		shown = true;
		if (finished)
			Write();
	}

	/// <summary>The last step of the start, written once the window has appeared too.</summary>
	public static void Finish(string step)
	{
		if (finished)
			return;
		Mark(step);
		finished = true;
		if (shown)
			Write();
	}

	/// <summary>Write the line, keeping the latest launches only.</summary>
	private static void Write()
	{
		if (written)
			return;
		written = true;
		if (path is null)
			return;
		try
		{
			string line;
			lock (steps)
				line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {string.Join(", ", steps)}";
			var lines = File.Exists(path) ? File.ReadAllLines(path).TakeLast(KEEP - 1).ToList() : [];
			lines.Add(line);
			File.WriteAllLines(path, lines);
			Console.WriteLine($"LIBATION_STARTUP {line}");
		}
		catch (IOException)
		{
			// Only a record: never a reason for the app not to start.
		}
	}

	private static long Elapsed() => (long)(DateTime.UtcNow - processStarted).TotalMilliseconds;

	/// <summary>When the process started; or now, where that is not known.</summary>
	private static DateTime ProcessStart()
	{
		var now = DateTime.UtcNow;
		// Process.StartTime is not there on iOS: ask the kernel, as it keeps it for every process.
		if ((OperatingSystem.IsIOS() || OperatingSystem.IsMacOS()) && KernelStartTime() is DateTime kernel
			&& now - kernel > TimeSpan.Zero && now - kernel < TimeSpan.FromMinutes(5))
			return kernel;
		try
		{
			var started = Process.GetCurrentProcess().StartTime.ToUniversalTime();
			if (now - started > TimeSpan.Zero && now - started < TimeSpan.FromMinutes(5))
				return started;
		}
		catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException or NotSupportedException)
		{
		}
		return now;
	}

	[DllImport("libc", SetLastError = true)]
	private static extern unsafe int sysctl(int* name, uint namelen, void* oldp, nuint* oldlenp, void* newp, nuint newlen);

	/// <summary>
	/// The process's start from sysctl(KERN_PROC_PID): a kinfo_proc, whose first field, kp_proc.p_starttime, is a
	/// timeval (seconds, then microseconds) on 64-bit Apple systems.
	/// </summary>
	private static unsafe DateTime? KernelStartTime()
	{
		try
		{
			const int CTL_KERN = 1, KERN_PROC = 14, KERN_PROC_PID = 1, KINFO_PROC_SIZE = 648;
			var mib = stackalloc int[] { CTL_KERN, KERN_PROC, KERN_PROC_PID, Environment.ProcessId };
			var info = stackalloc byte[KINFO_PROC_SIZE];
			nuint size = KINFO_PROC_SIZE;
			if (sysctl(mib, 4, info, &size, null, 0) != 0 || size < 16)
				return null;
			var seconds = *(long*)info;
			var microseconds = *(int*)(info + 8);
			return DateTime.UnixEpoch.AddSeconds(seconds).AddTicks(microseconds * 10L);
		}
		catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
		{
			return null;
		}
	}
}
