using System;
using System.Text.Json;

namespace LibationMobile.Services;

public static class ErrorText
{
	/// <summary>
	/// What went wrong, in words. AudibleApi's errors say only "Exception of type 'ApiErrorException' was thrown": what
	/// Audible (or the network) answered is in their JsonMessage, so that is shown instead.
	/// </summary>
	public static string Explain(this Exception ex)
	{
		if (ex is not AudibleApi.ApiErrorException api || string.IsNullOrWhiteSpace(api.JsonMessage))
			return ex.Message;
		try
		{
			using var json = JsonDocument.Parse(api.JsonMessage);
			var root = json.RootElement;
			string? Field(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
			var said = Field("message") ?? Field("error_message") ?? Field("error");
			var status = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("http_status_code", out var s) && s.ValueKind == JsonValueKind.Number ? $" (HTTP {s.GetInt32()})" : "";
			return said is null ? api.JsonMessage : $"Audible: {said}{status}";
		}
		catch (JsonException)
		{
			return $"Audible: {api.JsonMessage}";
		}
	}
}
