using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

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
}
