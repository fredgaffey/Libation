using Foundation;
using LibationMobile.Services;
using MetricKit;
using System;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;

namespace LibationMobile.iOS;

/// <summary>
/// Apple's MetricKit reports, sent to speechwarp.pebnum.com: crashes and hangs with their stacks, and how often iOS
/// closed the app in the background and why (memory, CPU, watchdog). They arrive about once a day, when iOS
/// decides; the app being closed while paused is what lost the headphones' play button.
/// </summary>
public sealed class AppleDiagnostics : NSObject, IMXMetricManagerSubscriber
{
	private static readonly AppleDiagnostics Instance = new();

	public static void Start()
	{
		if (!RemoteLog.IsOn)
			return;
		MXMetricManager.SharedManager.Add(Instance);
		RemoteLog.PlatformCommand = RunAsync;
		// Ones iOS delivered before the app subscribed this time.
		_ = Task.Run(() => SendPast());
	}

	private static Task<string> RunAsync(string command, JsonElement? args)
		=> Task.FromResult(command == "diagnostics" ? SendPast() : $"unknown command {command}");

	private static string SendPast()
	{
		var diagnostics = MXMetricManager.SharedManager.PastDiagnosticPayloads;
		foreach (var payload in diagnostics)
			RemoteLog.Add("diagnostic", Json(payload.JsonRepresentation));
		return $"sent {diagnostics.Length} diagnostic reports";
	}

	[Export("didReceiveMetricPayloads:")]
	public void DidReceiveMetricPayloads(MXMetricPayload[] payloads)
	{
		foreach (var payload in payloads)
			RemoteLog.Add("metric", Json(payload.JsonRepresentation));
		RemoteLog.Nudge(checkCommands: false);
	}

	[Export("didReceiveDiagnosticPayloads:")]
	public void DidReceiveDiagnosticPayloads(MXDiagnosticPayload[] payloads)
	{
		foreach (var payload in payloads)
			RemoteLog.Add("diagnostic", Json(payload.JsonRepresentation));
		RemoteLog.Nudge(checkCommands: false);
	}

	private static string Json(NSData data) => data.ToString(NSStringEncoding.UTF8) ?? "";

	[DllImport("libc")]
	private static extern int sysctlbyname(string name, byte[]? value, ref nint length, nint newValue, nint newLength);

	/// <summary>The model, as "iPhone14,2", which UIDevice does not give.</summary>
	public static string Model()
	{
		nint length = 0;
		sysctlbyname("hw.machine", null, ref length, 0, 0);
		var value = new byte[length];
		return sysctlbyname("hw.machine", value, ref length, 0, 0) == 0 ? System.Text.Encoding.ASCII.GetString(value).TrimEnd('\0') : "iPhone";
	}
}
