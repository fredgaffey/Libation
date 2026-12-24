using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace LibationMobile.Services;

/// <summary>
/// Sends what the app logs to speechwarp.pebnum.com, and does what is asked of it there, so a problem on a phone can be
/// looked into without the phone being plugged in. Lines are kept in a file until sent, so nothing is lost offline or
/// when iOS closes the app; they go in batches when there is a connection.
///
/// Off unless the build carries remote-log.json (url and device key), which is kept out of git. The Audible sign-in
/// is never sent.
/// </summary>
public static class RemoteLog
{
	/// <summary>Sent at most this often, and sooner once this many lines are waiting.</summary>
	private static readonly TimeSpan SendInterval = TimeSpan.FromMinutes(1);
	private const int SEND_AT_LINES = 300;
	/// <summary>Commands are asked for this often while the app runs, and whenever it comes to the front.</summary>
	private static readonly TimeSpan CommandInterval = TimeSpan.FromMinutes(5);
	/// <summary>Kept if the server cannot be reached for a long time: the newest, up to this size.</summary>
	private const long MAX_PENDING_BYTES = 8 * 1024 * 1024;
	/// <summary>Files the server can ask for. Never the Audible sign-in (audible-identity.json).</summary>
	private static readonly string[] UploadableFiles =
		["events.jsonl", "errors.log", "startup.log", "listening-log.json", "listening-elsewhere.json", "experiments.json", "settings.json"];

	private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
	private static readonly Lock Locker = new();
	private static readonly List<Line> Queue = [];
	private static Config? config;

	/// <summary>This build's device key, which the Mac also has: what the book server asks for.</summary>
	public static string? DeviceKey => config?.DeviceKey;
	private static string dataDirectory = "";
	private static string pendingPath = "";
	private static string deviceId = "";
	private static int sending;
	private static DateTime lastCommandCheck;

	public static bool IsOn => config is not null;

	#region Updates

	/// <summary>A newer build waiting on the server, and where to install it from.</summary>
	public sealed record UpdateInfo(bool Available, long Build, string? Version, string? Notes, string? InstallUrl, string? Hash = null);

	private static string platformName = "";
	/// <summary>This build's number (CFBundleVersion, versionCode), which goes up with every published build.</summary>
	public static long CurrentBuild { get; private set; }

	/// <summary>
	/// The first 12 hex digits of the SHA-256 of this build's own binary (iOS: the app's executable; Android: the APK):
	/// different for every build, and the same as the hash publish-update.sh prints and the server shows. Empty until
	/// worked out, a moment after start.
	/// </summary>
	public static string BinaryHash { get; private set; } = "";

	/// <summary>Worked out off the main thread, and kept beside the data with the file's size and time, so only a new
	/// build is read through (about 85 MB on iOS, a tenth of a second).</summary>
	private static void HashBinary(string? path)
	{
		if (path is null || !File.Exists(path))
			return;
		_ = Task.Run(() =>
		{
			try
			{
				var info = new FileInfo(path);
				var stamp = $"{info.Length} {info.LastWriteTimeUtc.Ticks}";
				var cache = Path.Combine(dataDirectory, "binary-hash");
				if (File.Exists(cache) && File.ReadAllLines(cache) is [var cachedStamp, var cachedHash] && cachedStamp == stamp)
				{
					BinaryHash = cachedHash;
					return;
				}
				using var file = File.OpenRead(path);
				BinaryHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file))[..12];
				File.WriteAllLines(cache, [stamp, BinaryHash]);
				Add("console", $"This build's hash: {BinaryHash}");
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
			}
		});
	}

	/// <summary>This build's version name, as "0.1".</summary>
	public static string CurrentVersion { get; private set; } = "";

	/// <summary>Whether updates can be looked for: this build knows the server and its own number.</summary>
	public static bool CanUpdate => config is not null && CurrentBuild > 0;

	/// <summary>A newer build was found: the app offers it.</summary>
	public static event Action<UpdateInfo>? UpdateAvailable;

	/// <summary>Installs from the update's address: iOS opens Apple's installer, Android downloads and asks to install.</summary>
	public static Func<UpdateInfo, Task>? Installer { get; set; }

	/// <summary>Whether a newer build than this one is waiting. With <paramref name="latest"/>, the newest build whatever
	/// its number: to install it again, or to go back to it.</summary>
	public static async Task<UpdateInfo?> CheckUpdateAsync(bool latest = false)
	{
		if (!CanUpdate)
			return null;
		await UpdateGate.WaitAsync();
		try
		{
			var json = await Http.GetStringAsync($"{config!.Url}/api/v1/update?platform={platformName}&build={(latest ? 0 : CurrentBuild)}");
			var info = JsonSerializer.Deserialize(json, RemoteLogJson.Default.UpdateInfo);
			if (info is { Available: true, InstallUrl: not null } && info.Build > CurrentBuild)
			{
				Add("console", $"Update available: {info.Hash} (build {info.Build}), this is {BinaryHash} (build {CurrentBuild})");
				UpdateAvailable?.Invoke(info);
			}
			return info;
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
		{
			return null;
		}
		finally
		{
			UpdateGate.Release();
		}
	}

	private static readonly SemaphoreSlim UpdateGate = new(1, 1);
	private static DateTime lastInstallPrompt;

	/// <summary>Open the installer, but not again within half a minute: iOS stacks a prompt for every request.</summary>
	public static async Task<bool> PromptInstallAsync(UpdateInfo info)
	{
		if (Installer is not { } install || DateTime.UtcNow - lastInstallPrompt < TimeSpan.FromSeconds(30))
			return false;
		lastInstallPrompt = DateTime.UtcNow;
		await install(info);
		return true;
	}

	/// <summary>Install the newest published build now, newer or not. iOS and Android each still ask before installing.</summary>
	/// <returns>The build being installed, or null if there is none to install.</returns>
	public static async Task<UpdateInfo?> InstallLatestAsync()
	{
		if (await CheckUpdateAsync(latest: true) is not { Available: true, InstallUrl: not null } info)
			return null;
		Add("console", $"Installing build {info.Build} ({info.Version}), this is {CurrentBuild}");
		return await PromptInstallAsync(info) ? info : null;
	}

	/// <summary>A file from the server, with this device's key: the Android update.</summary>
	public static async Task DownloadAsync(string url, string path, CancellationToken token = default)
	{
		using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
		response.EnsureSuccessStatusCode();
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		await using var file = File.Create(path);
		await response.Content.CopyToAsync(file, token);
	}

	#endregion

	private sealed record Config(string Url, string DeviceKey);

	internal sealed record Line(long At, string Kind, string Text);

	/// <summary>Start: capture the console from here on, and send what was left from last time.</summary>
	/// <param name="platform">"ios" or "android", with the model, as "ios iPhone14,2".</param>
	/// <param name="build">This build's number, to tell whether the server has a newer one.</param>
	/// <param name="binaryPath">This build's binary, to hash: the iOS executable, or the Android APK.</param>
	public static void Start(string dataDirectory, string platform, string appVersion, long build = 0, string? binaryPath = null)
	{
		config = LoadConfig();
		if (config is null)
			return;
		platformName = platform.Split(' ')[0];
		CurrentBuild = build;
		CurrentVersion = appVersion;
		RemoteLog.dataDirectory = dataDirectory;
		pendingPath = Path.Combine(dataDirectory, "remote-log-pending.jsonl");
		deviceId = DeviceId(dataDirectory, platform);
		Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.DeviceKey);
		Http.DefaultRequestHeaders.Add("x-device-id", deviceId);
		Http.DefaultRequestHeaders.Add("x-device-platform", platform);
		Http.DefaultRequestHeaders.Add("x-app-version", appVersion);
		Console.SetOut(new TeeWriter(Console.Out));
		Add("console", $"App started ({platform}, {appVersion}, build {build})");
		HashBinary(binaryPath);
		_ = Task.Run(LoopAsync);
		_ = Task.Run(QuickCommandsAsync);
	}

	/// <summary>A line of its own kind: "error", "event", "metric", "diagnostic".</summary>
	public static void Add(string kind, string text)
	{
		if (config is null || string.IsNullOrEmpty(text))
			return;
		var line = new Line(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), kind, text);
		bool full;
		lock (Locker)
		{
			Queue.Add(line);
			full = Queue.Count >= SEND_AT_LINES;
		}
		if (full)
			_ = Task.Run(SendAsync);
	}

	/// <summary>
	/// One line sent at once, apart from the batches, for what must not be lost (feedback notes, kept by the caller
	/// until this says the server has it). Sending the same line again is harmless: the server keeps each
	/// (device, time, kind, text) once. False when there is no log server or it could not be reached.
	/// </summary>
	public static async Task<bool> SendNowAsync(string kind, string text, long atMs)
	{
		if (config is null)
			return false;
		try
		{
			var batch = new Batch([new Line(atMs, kind, text)]);
			using var content = new StringContent(JsonSerializer.Serialize(batch, RemoteLogJson.Default.Batch), Encoding.UTF8, "application/json");
			using var response = await Http.PostAsync(config.Url + "/api/v1/logs", content);
			return response.IsSuccessStatusCode;
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
		{
			return false;
		}
	}

	/// <summary>The app came to the front, or is leaving it: send now, and see if anything is asked.</summary>
	public static void Nudge(bool checkCommands)
	{
		if (config is null)
			return;
		_ = Task.Run(async () =>
		{
			await SendAsync();
			if (checkCommands)
			{
				await CheckCommandsAsync();
				await CheckUpdateAsync();
			}
		});
	}

	/// <summary>
	/// Whether to look for commands every few seconds: debug mode with the app open, so the phone can be left on a
	/// desk as a test machine, running what the server sends (sw cmd) and answering within seconds.
	/// </summary>
	public static Func<bool>? QuickCommands { get; set; }

	/// <summary>The app is on screen: iOS stops it in the background anyway; this keeps it from trying.</summary>
	public static volatile bool IsInForeground = true;

	private static readonly TimeSpan QuickInterval = TimeSpan.FromSeconds(5);

	private static async Task QuickCommandsAsync()
	{
		while (true)
		{
			await Task.Delay(QuickInterval);
			if (IsInForeground && QuickCommands?.Invoke() == true)
				await CheckCommandsAsync();
		}
	}

	private static async Task LoopAsync()
	{
		await UploadHistoryOnceAsync();
		while (true)
		{
			await SendAsync();
			if (DateTime.UtcNow - lastCommandCheck > CommandInterval)
			{
				await CheckCommandsAsync();
				await CheckUpdateAsync();
			}
			await Task.Delay(SendInterval);
		}
	}

	/// <summary>Everything waiting: first to the file, then the file to the server, which is emptied once it has it.</summary>
	private static async Task SendAsync()
	{
		if (config is null || Interlocked.Exchange(ref sending, 1) == 1)
			return;
		try
		{
			SaveQueue();
			if (!File.Exists(pendingPath))
				return;
			var lines = new List<Line>();
			foreach (var text in File.ReadLines(pendingPath))
			{
				try
				{
					if (JsonSerializer.Deserialize(text, RemoteLogJson.Default.Line) is { } line)
						lines.Add(line);
				}
				catch (JsonException)
				{
					// Cut off as the app was closed mid-write: dropped.
				}
			}
			for (var i = 0; i < lines.Count; i += 1000)
			{
				var batch = new Batch(lines.Skip(i).Take(1000).ToList());
				using var content = new StringContent(JsonSerializer.Serialize(batch, RemoteLogJson.Default.Batch), Encoding.UTF8, "application/json");
				using var response = await Http.PostAsync(config.Url + "/api/v1/logs", content);
				if (!response.IsSuccessStatusCode)
					return;
			}
			// Lines added while sending went to the queue, not the file: the file is all sent.
			File.Delete(pendingPath);
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
		{
			// Offline: kept for next time. Not logged, which would only add to what waits.
		}
		finally
		{
			Volatile.Write(ref sending, 0);
		}
	}

	private static void SaveQueue()
	{
		List<Line> lines;
		lock (Locker)
		{
			if (Queue.Count == 0)
				return;
			lines = [.. Queue];
			Queue.Clear();
		}
		var text = new StringBuilder();
		foreach (var line in lines)
			text.Append(JsonSerializer.Serialize(line, RemoteLogJson.Default.Line)).Append('\n');
		try
		{
			// A long time offline: the oldest half goes, rather than filling the phone.
			if (new FileInfo(pendingPath) is { Exists: true, Length: > MAX_PENDING_BYTES } info)
			{
				var kept = File.ReadAllLines(pendingPath);
				File.WriteAllLines(pendingPath, kept.Skip(kept.Length / 2));
			}
			File.AppendAllText(pendingPath, text.ToString());
		}
		catch (IOException)
		{
		}
	}

	#region Commands

	/// <summary>One look for commands at a time: opening the app, refreshing and the timer can all ask at once, and
	/// each ran every command, so an update offered its install prompt over and over (2026-12-18).</summary>
	private static readonly SemaphoreSlim CommandGate = new(1, 1);

	/// <summary>Counts this start of command <paramref name="id"/> (kept in a file, as the app may be killed) and returns the count.</summary>
	private static int CommandStarts(long id)
	{
		var path = Path.Combine(dataDirectory, "command-starts");
		try
		{
			var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : [];
			var count = lines.Count(l => l == id.ToString()) + 1;
			lines.Add(id.ToString());
			File.WriteAllLines(path, lines.TakeLast(200));
			return count;
		}
		catch (IOException)
		{
			return 1;
		}
	}

	private static async Task CheckCommandsAsync()
	{
		if (config is null || !await CommandGate.WaitAsync(0))
			return;
		lastCommandCheck = DateTime.UtcNow;
		try
		{
			var commands = JsonSerializer.Deserialize(await Http.GetStringAsync(config.Url + "/api/v1/commands"), RemoteLogJson.Default.ListRemoteLogCommand) ?? [];
			foreach (var command in commands)
			{
				// A command the app never finishes (killed or sent to the background part way) would start again
				// at every launch: after three starts it is reported done without running.
				var starts = CommandStarts(command.Id);
				var result = starts > 3 ? $"gave up: started {starts - 1} times without finishing" : await RunAsync(command);
				using var content = new StringContent(result, Encoding.UTF8, "text/plain");
				using var _ = await Http.PostAsync($"{config.Url}/api/v1/commands/{command.Id}/done", content);
			}
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
		{
		}
		finally
		{
			CommandGate.Release();
		}
	}

	/// <summary>Things the server can ask for. Each answers in a line, which the server keeps with the command.</summary>
	public static Func<string, JsonElement?, Task<string>>? PlatformCommand { get; set; }

	/// <summary>
	/// Commands the app's own features add, sent as "name:argument" (e.g. "subscribe:FEED-URL"), so what the
	/// argument holds (a private feed address) stays on the server and out of the code.
	/// </summary>
	public static Dictionary<string, Func<string, Task<string>>> AppCommands { get; } = new();

	private static async Task<string> RunAsync(RemoteLogCommand command)
	{
		// add-book's address may hold a secret: the log, which goes to the server, keeps only the command's name.
		Add("console", $"Remote command {command.Id}: {(command.Command.StartsWith("add-book:", StringComparison.Ordinal) ? "add-book:…" : command.Command)}");
		try
		{
			switch (command.Command)
			{
				case "ping":
					return $"pong, build {CurrentBuild}, hash {BinaryHash}";
				case "update":
					return await CheckUpdateAsync() is { Available: true } update ? $"offered build {update.Build}" : $"no newer build than {CurrentBuild}";
				case "phone-tests":
					return PhoneTests.BookPath?.Invoke() is { } testBook
						? await PhoneTests.RunAsync(testBook, _ => { }, CancellationToken.None)
						: "no downloaded book to test with";
				case "force-update":
					return await InstallLatestAsync() is { } forced ? $"installing build {forced.Build} over {CurrentBuild}" : "no build published";
				case "upload-files":
					var sent = new List<string>();
					foreach (var name in UploadableFiles)
						if (await UploadAsync(Path.Combine(dataDirectory, name)))
							sent.Add(name);
					return "sent " + string.Join(", ", sent);
				case "list-files":
					return string.Join("\n", Directory.EnumerateFiles(dataDirectory, "*", SearchOption.AllDirectories)
						.Select(f => $"{Path.GetRelativePath(dataDirectory, f)} {new FileInfo(f).Length}"));
				case var test when test.StartsWith("test:"):
					return await PhoneTests.RunCommandAsync(test["test:".Length..], CancellationToken.None);
				case var named when named.IndexOf(':') is > 0 and var colon && AppCommands.TryGetValue(named[..colon], out var appCommand):
					return await appCommand(named[(colon + 1)..]);
				default:
					return PlatformCommand is { } platform ? await platform(command.Command, command.Args) : $"unknown command {command.Command}";
			}
		}
		catch (Exception ex)
		{
			return $"failed: {ex.Message}";
		}
	}

	/// <summary>
	/// The history kept on the phone (launches, errors, listening events), sent by itself once for each new build, so
	/// what happened before an update reaches the server without being asked for. Small: kilobytes to a few megabytes.
	/// </summary>
	private static async Task UploadHistoryOnceAsync()
	{
		var marker = Path.Combine(dataDirectory, "remote-log-history-sent");
		try
		{
			if (File.Exists(marker) && File.ReadAllText(marker).Trim() == CurrentBuild.ToString())
				return;
			var sent = new List<string>();
			foreach (var name in UploadableFiles)
				if (await UploadAsync(Path.Combine(dataDirectory, name)))
					sent.Add(name);
			Add("console", $"History sent for build {CurrentBuild}: {string.Join(", ", sent)}");
			if (sent.Count > 0)
				File.WriteAllText(marker, CurrentBuild.ToString());
		}
		catch (Exception ex) when (ex is IOException or HttpRequestException or TaskCanceledException or UnauthorizedAccessException)
		{
			// Offline: tried again next launch.
		}
	}

	/// <summary>A whole file, as a log or crash report, to the server's file store.</summary>
	public static async Task<bool> UploadAsync(string path, string? name = null)
	{
		if (config is null || !File.Exists(path) || Path.GetFileName(path) == "audible-identity.json")
			return false;
		await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		using var content = new StreamContent(file);
		using var response = await Http.PutAsync($"{config.Url}/api/v1/files/{Uri.EscapeDataString(name ?? Path.GetFileName(path))}", content);
		return response.IsSuccessStatusCode;
	}

	#endregion

	private static Config? LoadConfig()
	{
		try
		{
			using var stream = typeof(RemoteLog).Assembly.GetManifestResourceStream("LibationMobile.remote-log.json");
			if (stream is null)
				return null;
			using var json = JsonDocument.Parse(stream);
			var url = json.RootElement.GetProperty("url").GetString()?.TrimEnd('/');
			var key = json.RootElement.GetProperty("deviceKey").GetString();
			return string.IsNullOrEmpty(url) || string.IsNullOrEmpty(key) ? null : new Config(url, key);
		}
		catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
		{
			return null;
		}
	}

	/// <summary>This install's id, made once: "ios-" or "android-" and random letters.</summary>
	private static string DeviceId(string dataDirectory, string platform)
	{
		var path = Path.Combine(dataDirectory, "device-id");
		try
		{
			if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: >= 4 } saved)
				return saved;
			var id = $"{platform.Split(' ')[0]}-{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4))}";
			File.WriteAllText(path, id);
			return id;
		}
		catch (IOException)
		{
			return platform.Split(' ')[0] + "-unsaved";
		}
	}

	internal sealed record Batch(List<Line> Lines);

	/// <summary>Writes to the console as before, and each line to the queue.</summary>
	private sealed class TeeWriter(TextWriter original) : TextWriter
	{
		private readonly StringBuilder current = new();
		private readonly Lock writeLocker = new();

		public override Encoding Encoding => original.Encoding;

		public override void Write(char value)
		{
			original.Write(value);
			Feed(value.ToString());
		}

		public override void Write(string? value)
		{
			if (value is null)
				return;
			original.Write(value);
			Feed(value);
		}

		public override void WriteLine(string? value)
		{
			original.WriteLine(value);
			Feed(value + "\n");
		}

		public override void Flush() => original.Flush();

		private void Feed(string text)
		{
			List<string>? lines = null;
			lock (writeLocker)
			{
				foreach (var c in text)
				{
					if (c == '\n')
					{
						(lines ??= []).Add(current.ToString().TrimEnd('\r'));
						current.Clear();
					}
					else if (current.Length < 16000)
						current.Append(c);
				}
			}
			if (lines is not null)
				foreach (var line in lines)
					Add("console", line);
		}
	}
}

/// <summary>Something asked of the app on speechwarp.pebnum.com.</summary>
internal sealed record RemoteLogCommand(long Id, string Command, JsonElement? Args);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(RemoteLog.Line))]
[JsonSerializable(typeof(RemoteLog.Batch))]
[JsonSerializable(typeof(List<RemoteLogCommand>))]
[JsonSerializable(typeof(RemoteLog.UpdateInfo))]
internal partial class RemoteLogJson : JsonSerializerContext
{
}
