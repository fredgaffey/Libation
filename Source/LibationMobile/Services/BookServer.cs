using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LibationMobile.Services;

/// <summary>
/// In debug mode, with the app open: the downloaded books served to a computer on the same network (or the same
/// Tailscale network), for training and testing there. Every request needs the app's device key as a bearer token.
///
///     curl -H "Authorization: Bearer KEY" http://PHONE:8788/books
///     curl -H "Authorization: Bearer KEY" -o book.m4b http://PHONE:8788/books/B0BDPL5CQ8.m4b
/// </summary>
public static class BookServer
{
	public const int PORT = 8788;

	/// <summary>Every downloaded book: id, title, author, length and the file.</summary>
	public static Func<IReadOnlyList<(string Id, string Title, string? Author, TimeSpan Length, string Path)>>? Books { get; set; }

	private static HttpListener? listener;
	private static string? key;

	public static bool IsRunning => listener?.IsListening == true;

	/// <summary>Where a computer can reach it: http://address:port for each network the phone is on.</summary>
	public static IReadOnlyList<string> Addresses => NetworkInterface.GetAllNetworkInterfaces()
		.Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
		.SelectMany(n => n.GetIPProperties().UnicastAddresses)
		.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
		.Select(a => $"http://{a.Address}:{PORT}")
		.ToList();

	public static void Start(string deviceKey)
	{
		if (IsRunning)
			return;
		key = deviceKey;
		try
		{
			listener = new HttpListener();
			listener.Prefixes.Add($"http://*:{PORT}/");
			listener.Start();
			Console.WriteLine($"Book server on {string.Join(", ", Addresses)}");
			_ = Task.Run(AcceptAsync);
		}
		catch (Exception ex)
		{
			Console.WriteLine($"Book server could not start: {ex.Message}");
			listener = null;
		}
	}

	public static void Stop()
	{
		try { listener?.Stop(); listener?.Close(); }
		catch (ObjectDisposedException) { }
		listener = null;
	}

	private static async Task AcceptAsync()
	{
		while (listener is { IsListening: true } running)
		{
			HttpListenerContext context;
			try
			{
				context = await running.GetContextAsync();
			}
			catch (Exception) when (!IsRunning)
			{
				return;
			}
			catch (Exception ex)
			{
				Console.WriteLine($"Book server: {ex.Message}");
				continue;
			}
			_ = Task.Run(() => ServeAsync(context));
		}
	}

	private static async Task ServeAsync(HttpListenerContext context)
	{
		var response = context.Response;
		try
		{
			var request = context.Request;
			if (key is null || request.Headers["Authorization"] != $"Bearer {key}")
			{
				response.StatusCode = 404;
				return;
			}
			var path = request.Url?.AbsolutePath.TrimEnd('/') ?? "";
			var books = Books?.Invoke() ?? [];
			if (path == "/books")
			{
				var list = books.Select(b => new Dictionary<string, object?>
				{
					["id"] = b.Id, ["title"] = b.Title, ["author"] = b.Author, ["hours"] = Math.Round(b.Length.TotalHours, 2),
					["bytes"] = new FileInfo(b.Path).Length,
				});
				var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(list));
				response.ContentType = "application/json";
				response.ContentLength64 = json.Length;
				await response.OutputStream.WriteAsync(json);
				return;
			}
			// Tuples are never null, so a missing book is looked for by index, not FirstOrDefault.
			var wanted = path.StartsWith("/books/") && path.EndsWith(".m4b") ? path["/books/".Length..^".m4b".Length] : null;
			var found = wanted is null ? -1 : books.ToList().FindIndex(b => b.Id == wanted);
			if (found >= 0)
			{
				var book = books[found];
				using (StayAwake.Transfer())
					await SendFileAsync(request, response, book.Path);
				Console.WriteLine($"Book server: sent {book.Id} to {request.RemoteEndPoint}");
				return;
			}
			response.StatusCode = 404;
		}
		catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException)
		{
			// The computer went away mid-download: it can ask again for the rest (Range).
		}
		finally
		{
			try { response.Close(); } catch (Exception) { }
		}
	}

	/// <summary>The file, or the part a Range header asks for, so a long download can carry on where it stopped.</summary>
	private static async Task SendFileAsync(HttpListenerRequest request, HttpListenerResponse response, string path)
	{
		await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20, useAsync: true);
		long start = 0, end = file.Length - 1;
		if (request.Headers["Range"] is { } range && range.StartsWith("bytes=") && range[6..].Split('-') is [var from, var to])
		{
			if (long.TryParse(from, out var f))
				start = f;
			if (long.TryParse(to, out var t))
				end = Math.Min(t, file.Length - 1);
			response.StatusCode = 206;
			response.Headers["Content-Range"] = $"bytes {start}-{end}/{file.Length}";
		}
		response.ContentType = "audio/mp4";
		response.Headers["Accept-Ranges"] = "bytes";
		response.ContentLength64 = end - start + 1;
		file.Position = start;
		var buffer = new byte[1 << 20];
		var left = end - start + 1;
		while (left > 0)
		{
			// While a book plays, send slowly (1 MB a second) so reading the file never delays the player's reads.
			if (PhoneTests.IsListening?.Invoke() == true)
				await Task.Delay(1000);
			var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)));
			if (read == 0)
				break;
			await response.OutputStream.WriteAsync(buffer.AsMemory(0, read));
			left -= read;
		}
	}
}
