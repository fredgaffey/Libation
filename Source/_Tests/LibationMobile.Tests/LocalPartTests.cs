using LibationMobile.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace LibationMobile.Tests;

/// <summary>A streamed book reads what is downloaded from the phone, and only the rest from the server.</summary>
[TestClass]
public class LocalPartTests
{
	private const int BLOCK = HttpRangeStream.BLOCK_SIZE;
	private const int SIZE = 12 * BLOCK + 1000;

	private sealed class Server : IDisposable
	{
		private readonly HttpListener listener = new();
		private readonly byte[] file;
		public readonly ConcurrentBag<long> Starts = new();
		public string Url { get; }

		public Server(byte[] file)
		{
			this.file = file;
			var l = new TcpListener(IPAddress.Loopback, 0);
			l.Start();
			var port = ((IPEndPoint)l.LocalEndpoint).Port;
			l.Stop();
			Url = $"http://127.0.0.1:{port}/";
			listener.Prefixes.Add(Url);
			listener.Start();
			_ = Task.Run(Serve);
		}

		private async Task Serve()
		{
			while (listener.IsListening)
			{
				HttpListenerContext c;
				try { c = await listener.GetContextAsync(); } catch { return; }
				var range = c.Request.Headers["Range"]!.Split('=')[1].Split('-');
				long from = long.Parse(range[0]), to = Math.Min(file.Length - 1, long.Parse(range[1]));
				Starts.Add(from);
				c.Response.StatusCode = 206;
				c.Response.Headers["Content-Range"] = $"bytes {from}-{to}/{file.Length}";
				c.Response.ContentLength64 = to - from + 1;
				await c.Response.OutputStream.WriteAsync(file.AsMemory((int)from, (int)(to - from + 1)));
				c.Response.Close();
			}
		}

		public void Dispose() => listener.Close();
	}

	private static byte[] Book()
	{
		var book = new byte[SIZE];
		new Random(3).NextBytes(book);
		return book;
	}

	private static async Task<HttpRangeStream> Open(Server server)
		=> await HttpRangeStream.OpenAsync(new Uri(server.Url), "test", _ => Task.FromResult(new Uri(server.Url)), CancellationToken.None);

	[TestMethod]
	public async Task DownloadedPartIsReadFromThePhone()
	{
		var book = Book();
		using var server = new Server(book);
		var partial = Path.GetTempFileName();
		File.WriteAllBytes(partial, book.AsSpan(0, 7 * BLOCK + 123).ToArray());
		try
		{
			using var stream = await Open(server);
			stream.ReadAheadEnabled = false;
			Assert.IsTrue(stream.UseLocalFile(partial));
			var all = new byte[SIZE];
			Assert.AreEqual(SIZE, stream.ReadAt(0, all));
			CollectionAssert.AreEqual(book, all, "the whole book, from both places, byte for byte");
			var fetched = server.Starts.Where(s => s > 0).OrderBy(s => s).ToList();
			Assert.AreEqual(7L * BLOCK, fetched.First(), "nothing the phone has is fetched again");
			Assert.AreEqual(SIZE / BLOCK - 7 + 1, fetched.Count, "every block past it is fetched");
		}
		finally
		{
			File.Delete(partial);
		}
	}

	[TestMethod]
	public async Task ADifferentFileIsNotUsed()
	{
		var book = Book();
		using var server = new Server(book);
		var other = Path.GetTempFileName();
		var wrong = book.AsSpan(0, 4 * BLOCK).ToArray();
		wrong[100] ^= 0xFF;
		File.WriteAllBytes(other, wrong);
		try
		{
			using var stream = await Open(server);
			Assert.IsFalse(stream.UseLocalFile(other), "a file whose start differs is someone else's");
			var all = new byte[SIZE];
			stream.ReadAt(0, all);
			CollectionAssert.AreEqual(book, all);
		}
		finally
		{
			File.Delete(other);
		}
	}

	/// <summary>With the licence saved, the part on the phone plays before, and without, any request.</summary>
	[TestMethod]
	public void SavedLicenceOpensWithoutAsking()
	{
		var book = Book();
		using var server = new Server(book);
		var partial = Path.GetTempFileName();
		File.WriteAllBytes(partial, book.AsSpan(0, 7 * BLOCK + 123).ToArray());
		try
		{
			using var stream = HttpRangeStream.OpenLocal(partial, SIZE, new Uri(server.Url), "test", _ => Task.FromResult(new Uri(server.Url)));
			Assert.IsNotNull(stream);
			stream.ReadAheadEnabled = false;
			var here = new byte[7 * BLOCK];
			Assert.AreEqual(here.Length, stream.ReadAt(0, here));
			CollectionAssert.AreEqual(book.AsSpan(0, here.Length).ToArray(), here);
			Assert.AreEqual(0, server.Starts.Count, "nothing asked of the server for what the phone has");
			var all = new byte[SIZE];
			Assert.AreEqual(SIZE, stream.ReadAt(0, all));
			CollectionAssert.AreEqual(book, all, "the rest from the server");
		}
		finally
		{
			File.Delete(partial);
		}
	}

	[TestMethod]
	public void SavedLicenceOfTheWrongSizeIsNotTrusted()
	{
		var book = Book();
		using var server = new Server(book);
		var partial = Path.GetTempFileName();
		File.WriteAllBytes(partial, book.AsSpan(0, 3 * BLOCK).ToArray());
		try
		{
			Assert.IsNull(HttpRangeStream.OpenLocal(partial, 2 * BLOCK, new Uri(server.Url), "test", _ => Task.FromResult(new Uri(server.Url))), "more on the phone than the whole file");
			using var stream = HttpRangeStream.OpenLocal(partial, SIZE + BLOCK, new Uri(server.Url), "test", _ => Task.FromResult(new Uri(server.Url)));
			Assert.IsNotNull(stream);
			stream.ReadAheadEnabled = false;
			var past = new byte[BLOCK];
			var failed = false;
			try { failed = stream.ReadAt(5 * BLOCK, past) < past.Length; }
			catch (Exception) { failed = true; }
			Assert.IsTrue(failed, "a server's file of another size is not read as this one");
		}
		finally
		{
			File.Delete(partial);
		}
	}
}
