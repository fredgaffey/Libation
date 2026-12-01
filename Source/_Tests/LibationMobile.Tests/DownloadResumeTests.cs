using LibationMobile.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace LibationMobile.Tests;

/// <summary>
/// A download cut off part way carries on from the bytes already on disk, not from zero: against a local server that
/// drops the first connection after 2 MB, as a phone losing signal does.
/// </summary>
[TestClass]
public class DownloadResumeTests
{
	private const int SIZE = 6 * 1024 * 1024, CUT = 2 * 1024 * 1024;

	[TestMethod]
	public async Task ResumesFromWhatIsOnDisk()
	{
		var book = new byte[SIZE];
		new Random(7).NextBytes(book);
		var port = FreePort();
		using var listener = new HttpListener();
		listener.Prefixes.Add($"http://127.0.0.1:{port}/");
		listener.Start();
		string? secondRange = null;
		long servedSecond = 0;
		var server = Task.Run(async () =>
		{
			// First request: the start of the file, then the connection drops.
			var first = await listener.GetContextAsync();
			first.Response.SendChunked = false;
			first.Response.ContentLength64 = SIZE;
			await first.Response.OutputStream.WriteAsync(book.AsMemory(0, CUT));
			await first.Response.OutputStream.FlushAsync();
			first.Response.Abort();

			// Second: whatever it asks for.
			var second = await listener.GetContextAsync();
			secondRange = second.Request.Headers["Range"];
			var from = secondRange is null ? 0 : long.Parse(secondRange.Split('=')[1].TrimEnd('-'));
			second.Response.StatusCode = from > 0 ? 206 : 200;
			if (from > 0)
				second.Response.Headers["Content-Range"] = $"bytes {from}-{SIZE - 1}/{SIZE}";
			second.Response.ContentLength64 = SIZE - from;
			await second.Response.OutputStream.WriteAsync(book.AsMemory((int)from));
			servedSecond = SIZE - from;
			second.Response.Close();
		});

		var path = Path.Combine(Path.GetTempPath(), $"resume-{Guid.NewGuid():N}.aaxc");
		try
		{
			var url = $"http://127.0.0.1:{port}/book.aaxc";
			await Assert.ThrowsAsync<Exception>(async () => await BookDownloader.DownloadFileAsync(url, path, _ => { }, CancellationToken.None, "test"), "the dropped connection fails the first try");
			var kept = new FileInfo(path).Length;
			Assert.IsTrue(kept > 0, "what came before the drop is kept");

			await BookDownloader.DownloadFileAsync(url, path, _ => { }, CancellationToken.None, "test");
			await server;

			Assert.AreEqual($"bytes={kept}-", secondRange, "the second try asks only for the rest");
			Assert.AreEqual(SIZE - kept, servedSecond, "only the rest is sent again");
			CollectionAssert.AreEqual(book, File.ReadAllBytes(path), "the joined file is the whole book, byte for byte");
		}
		finally
		{
			File.Delete(path);
		}
	}

	private static int FreePort()
	{
		var l = new TcpListener(IPAddress.Loopback, 0);
		l.Start();
		var port = ((IPEndPoint)l.LocalEndpoint).Port;
		l.Stop();
		return port;
	}
}
