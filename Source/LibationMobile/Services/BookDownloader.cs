using AAXClean;
using AudibleApi;
using AudibleApi.Common;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace LibationMobile.Services;

/// <summary>Downloads a book from Audible and decrypts it to a plain m4b the player can open.</summary>
public class BookDownloader
{
	// Share of the progress bar given to the network download; decrypting fills the rest.
	/// <summary>The part of the progress that is the download; the rest is making the file playable.</summary>
	public const double DOWNLOAD_SHARE = 0.9;
	private const int BUFFER_SIZE = 1 << 16;

	private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

	/// <summary>How long the app's own download may wait for a byte before trying the connection again.</summary>
	private static readonly TimeSpan ReadStall = TimeSpan.FromSeconds(30);
	private const int ATTEMPTS = 4;
	/// <summary>How long a download goes on trying with no new bytes, as through a patch without signal.</summary>
	private static readonly TimeSpan OfflineWait = TimeSpan.FromMinutes(15);

	/// <summary>
	/// The system's background downloader stalled once since the app started: it tends to stay stuck until the phone
	/// restarts, so later downloads go straight to the app's own.
	/// </summary>
	private static volatile bool systemDownloaderStalled;

	private readonly LibraryCatalog catalog;
	private readonly MobileSettings settings;

	public BookDownloader(LibraryCatalog catalog, MobileSettings settings)
	{
		this.catalog = catalog;
		this.settings = settings;
	}

	/// <summary>Marks a book whose download has started and not finished, so it can be picked up after a restart.</summary>
	private string PendingPath(string asin) => Path.Combine(catalog.BooksDirectory, asin + ".pending");

	/// <summary>Books whose download was interrupted by the app closing.</summary>
	public IEnumerable<string> PendingDownloads()
		=> Directory.EnumerateFiles(catalog.BooksDirectory, "*.pending").Select(Path.GetFileNameWithoutExtension).OfType<string>();

	/// <param name="progress">Reports 0 to 1.</param>
	public async Task DownloadAsync(Api api, CatalogBook book, IProgress<double> progress, CancellationToken token)
	{
		// iOS gives a little time to finish after the app leaves the screen; the file itself downloads in the
		// system's background session, which carries on beyond that.
		using var backgroundWork = FileTransfer.BeginBackgroundWork($"Download {book.Asin}");
		File.WriteAllText(PendingPath(book.Asin), "");
		try
		{
			await DownloadAndDecryptAsync(api, book, progress, token);
			File.Delete(PendingPath(book.Asin));
		}
		catch (OperationCanceledException)
		{
			File.Delete(PendingPath(book.Asin));
			throw;
		}
	}

	private async Task DownloadAndDecryptAsync(Api api, CatalogBook book, IProgress<double> progress, CancellationToken token)
	{
		var license = await LicenseAsync(api, book.Asin, token);
		// Needed later to report the listening position for this book.
		if (license.Acr is string acr)
			settings.SetContentReference(book.Asin, acr);
		var url = license.ContentMetadata?.ContentUrl?.OfflineUrl
			?? throw new InvalidDataException("Audible did not provide a download link for this book.");
		if (license.Voucher?.Key is not string key || license.Voucher.Iv is not string iv)
			throw new InvalidDataException("Audible did not provide a decryption key for this book.");

		var encrypted = Path.Combine(catalog.BooksDirectory, book.Asin + ".aaxc");
		var decrypted = catalog.BookPath(book.Asin) + ".partial";
		// So the part downloaded plays with no signal, should the download stop part way.
		if (license.ContentMetadata?.ContentReference?.ContentSizeInBytes is long size and > 0)
			catalog.SaveTicket(book.Asin, new StreamTicket(key, iv, size, url, LibraryCatalog.ToSaved(ToChapterInfo(license.ContentMetadata?.ChapterInfo))));

		// Part downloaded by the app's own downloader before: carried on there. The system's would delete it and start over.
		var inAppPartial = File.Exists(encrypted) && !File.Exists(FileTransfer.CompleteMarker(encrypted)) && !File.Exists(FileTransfer.ResumeDataPath(encrypted));
		var transferred = false;
		if (FileTransfer.Platform is { } transfer && !systemDownloaderStalled && !inAppPartial)
		{
			void Report(double p) => progress.Report(p * DOWNLOAD_SHARE);
			var userAgent = DeviceRegistrationProfile.Default.DownloadUserAgent;
			for (var attempt = 1; !transferred; attempt++)
			{
				try
				{
					await transfer.DownloadAsync(new Uri(url), encrypted, userAgent, Report, token);
					transferred = true;
				}
				catch (IOException ex) when (!token.IsCancellationRequested)
				{
					var kept = File.Exists(FileTransfer.ResumeDataPath(encrypted));
					Console.WriteLine($"Background download of {book.Asin} stopped ({(kept ? "kept" : "nothing kept")}): {ex.Message}");
					// No signal: what came is kept, to carry on from. Switching downloader would start it again from nothing.
					if (kept && !await CanReachAsync(url, token))
						throw new IOException("There is no connection. What has downloaded is kept, and the download carries on from there when you tap it again.", ex);
					// Online, so the system's downloader is stuck: once more from where it stopped, as a new download
					// often gets going, then the app's own, which has to start over.
					if (kept && attempt == 1)
						continue;
					if (ex is DownloadStalledException)
						systemDownloaderStalled = true;
					break;
				}
			}
		}
		if (!transferred)
			await DownloadWithRetriesAsync(url, encrypted, p => progress.Report(p * DOWNLOAD_SHARE), token);

		// One book made playable at a time: four at once each crawled, and none finished for over an hour.
		progress.Report(DOWNLOAD_SHARE);
		await Converting.WaitAsync(token);
		var timer = System.Diagnostics.Stopwatch.StartNew();
		try
		{
			LogAesSpeed();
			var chapterInfo = ToChapterInfo(license.ContentMetadata?.ChapterInfo);
			if (await DecryptAsync(encrypted, decrypted, Convert.FromHexString(key), Convert.FromHexString(iv), progress, token))
				catalog.SaveChapters(book.Asin, chapterInfo);
			else
			await using (var input = File.OpenRead(encrypted))
			await using (var output = File.Create(decrypted))
			{
				var aax = new AaxFile(input);
				aax.SetDecryptionKey(Convert.FromHexString(key), Convert.FromHexString(iv));
				// Audible's own chapter list, as Libation desktop writes it: better titles than the file's generic marks.
				var operation = chapterInfo is Mpeg4Lib.ChapterInfo chapters
					? aax.ConvertToMp4aAsync(output, chapters)
					: aax.ConvertToMp4aAsync(output);
				operation.ConversionProgressUpdate += (_, e) => progress.Report(DOWNLOAD_SHARE + e.FractionCompleted * (1 - DOWNLOAD_SHARE));
				using var registration = token.Register(() => _ = operation.CancelAsync());
				await operation;
				token.ThrowIfCancellationRequested();
			}
			File.Move(decrypted, catalog.BookPath(book.Asin), overwrite: true);
			Console.WriteLine($"Made {book.Asin} playable in {timer.Elapsed.TotalSeconds:0} s ({new FileInfo(encrypted).Length / Math.Max(1, timer.Elapsed.TotalSeconds) / 1e6:0.0} MB/s)");
			File.Delete(encrypted);
			catalog.DeleteTicket(book.Asin);
			progress.Report(1);
		}
		catch (Exception ex) when (!token.IsCancellationRequested && !IsDiskFull(ex))
		{
			// The downloaded file will not decode: kept, every try would fail the same way, as a resumed download whose
			// two halves do not match. Start the next one from nothing.
			DeletePartial(book.Asin);
			throw new InvalidDataException($"The download was damaged and has been cleared: tap download to start it again. ({ex.Message})", ex);
		}
		finally
		{
			Converting.Release();
			File.Delete(decrypted);
		}
	}

	/// <summary>
	/// Flatten Audible's chapter tree into one list, the way Libation desktop does with its default settings
	/// (<c>DownloadOptions.flattenChapters</c>, nested titles joined with ": ").
	/// </summary>
	internal static Mpeg4Lib.ChapterInfo? ToChapterInfo(ChapterInfo? chapterInfo)
	{
		var chapters = Flatten(chapterInfo?.Chapters).OrderBy(c => c.StartOffsetMs).ToList();
		if (chapters.Count == 0)
			return null;

		var info = new Mpeg4Lib.ChapterInfo(TimeSpan.FromMilliseconds(chapters[0].StartOffsetMs));
		foreach (var chapter in chapters)
			info.AddChapter(chapter.Title ?? "", TimeSpan.FromMilliseconds(chapter.LengthMs));
		return info;
	}

	private static List<Chapter> Flatten(IList<Chapter>? chapters)
	{
		List<Chapter> flat = [];
		foreach (var c in chapters ?? [])
		{
			if (c.Chapters is null)
			{
				flat.Add(c);
				continue;
			}

			// A parent under ten seconds is just a heading: fold it into its first child.
			if (c.LengthMs < 10000)
			{
				c.Chapters[0].StartOffsetMs = c.StartOffsetMs;
				c.Chapters[0].StartOffsetSec = c.StartOffsetSec;
				c.Chapters[0].LengthMs += c.LengthMs;
			}
			else
				flat.Add(c);

			var children = Flatten(c.Chapters);
			foreach (var child in children)
				child.Title = $"{c.Title}: {child.Title}";
			flat.AddRange(children);
		}
		return flat;
	}

	/// <summary>Whether the download's server answers at all: no answer means no signal, not a stuck downloader.</summary>
	private static async Task<bool> CanReachAsync(string url, CancellationToken token)
	{
		try
		{
			using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
			probe.CancelAfter(TimeSpan.FromSeconds(10));
			using var request = new HttpRequestMessage(HttpMethod.Get, url);
			request.Headers.TryAddWithoutValidation("User-Agent", DeviceRegistrationProfile.Default.DownloadUserAgent);
			request.Headers.Range = new RangeHeaderValue(0, 0);
			using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, probe.Token);
			return true;
		}
		catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException && !token.IsCancellationRequested)
		{
			return false;
		}
	}

	/// <summary>
	/// The download's licence: tried again while there is no connection, as when Android has the app off the network
	/// for a moment or a VPN reconnects, rather than ending the download at its first step.
	/// </summary>
	private async Task<AudibleApi.Common.ContentLicense> LicenseAsync(Api api, string asin, CancellationToken token)
	{
		var started = DateTime.UtcNow;
		for (var attempt = 1; ; attempt++)
		{
			try
			{
				return await api.GetDownloadLicenseAsync(asin, settings.HighQualityDownloads ? DownloadQuality.High : DownloadQuality.Normal);
			}
			catch (AudibleApi.ApiErrorException ex) when (!token.IsCancellationRequested && DateTime.UtcNow - started < OfflineWait
				&& ex.JsonMessage?.Contains("\"http_status_code\":null") == true)
			{
				var wait = TimeSpan.FromSeconds(Math.Min(30, 2 * attempt));
				Console.WriteLine($"Licence for {asin} not fetched, no connection: trying again in {wait.TotalSeconds:0} s");
				await Task.Delay(wait, token);
			}
		}
	}

	private static readonly SemaphoreSlim Converting = new(1, 1);

	/// <summary>
	/// Make the downloaded file playable by decrypting each audio frame where it lies, with the processor's AES: the
	/// same file as the streaming player reads, written out. AAXClean's conversion, which rebuilds the whole file and
	/// decrypts through .NET's AES (on Android, a call into Java per frame), took over an hour for a book there.
	/// </summary>
	/// <returns>False if the file could not be read this way, for AAXClean to try.</returns>
	private static async Task<bool> DecryptAsync(string encrypted, string decrypted, byte[] key, byte[] iv, IProgress<double> progress, CancellationToken token)
	{
		DecryptedAudibleStream plain;
		try
		{
			plain = DecryptedAudibleStream.Open(new FileByteSource(encrypted), key, iv);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			Console.WriteLine($"Fast decryption not possible, using AAXClean: {ex.Message}");
			return false;
		}
		Console.WriteLine($"Decrypting {Path.GetFileName(encrypted)} with {plain.DecryptMethod}");
		using (plain)
		await using (var output = new FileStream(decrypted, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
		{
			var buffer = new byte[4 << 20];
			long at = 0;
			var lastPercent = -1;
			await Task.Run(async () =>
			{
				while (at < plain.Length)
				{
					token.ThrowIfCancellationRequested();
					var n = plain.ReadAt(at, buffer);
					if (n <= 0)
						throw new IOException("The download ended early.");
					await output.WriteAsync(buffer.AsMemory(0, n), token);
					at += n;
					var percent = (int)(100 * at / plain.Length);
					if (percent != lastPercent)
					{
						lastPercent = percent;
						progress.Report(DOWNLOAD_SHARE + (double)at / plain.Length * (1 - DOWNLOAD_SHARE));
					}
				}
			}, token);
		}
		return true;
	}

	/// <summary>How fast AES decrypts here, a frame at a time as AAXClean does it, for the log: on Android it goes through Java.</summary>
	private static void LogAesSpeed()
	{
		using var aes = System.Security.Cryptography.Aes.Create();
		aes.Key = new byte[16];
		var frame = new byte[512];
		var iv = new byte[16];
		var timer = System.Diagnostics.Stopwatch.StartNew();
		const int FRAMES = 2000;
		for (var i = 0; i < FRAMES; i++)
			aes.DecryptCbc(frame, iv, System.Security.Cryptography.PaddingMode.None);
		Console.WriteLine($"AES: {timer.Elapsed.TotalMilliseconds * 1000 / FRAMES:0} µs a frame, {FRAMES * 512 / timer.Elapsed.TotalSeconds / 1e6:0.0} MB/s");
	}

	/// <summary>Out of space: the download is fine, and kept, to carry on once there is room.</summary>
	private static bool IsDiskFull(Exception ex)
		=> ex is IOException { HResult: var h } && ((h & 0xFFFF) is 0x70 or 0x27 || h == 28);

	/// <summary>Everything kept of a download that stopped part way: deleted with the book, so a download starts afresh.</summary>
	public void DeletePartial(string asin)
	{
		var encrypted = Path.Combine(catalog.BooksDirectory, asin + ".aaxc");
		foreach (var file in new[] { encrypted, FileTransfer.ResumeDataPath(encrypted), FileTransfer.CompleteMarker(encrypted), PendingPath(asin) })
			File.Delete(file);
		catalog.DeleteTicket(asin);
	}

	/// <summary>A dropped or stalled connection is tried again from where it stopped, a few times, before giving up.</summary>
	private static async Task DownloadWithRetriesAsync(string url, string path, Action<double> progress, CancellationToken token)
	{
		var had = File.Exists(path) ? new FileInfo(path).Length : 0;
		var lastProgress = DateTime.UtcNow;
		for (var attempt = 1; ; attempt++)
		{
			try
			{
				await DownloadFileAsync(url, path, progress, token);
				return;
			}
			catch (Exception ex) when (ex is IOException or HttpRequestException && !token.IsCancellationRequested
				&& (attempt < ATTEMPTS || DateTime.UtcNow - lastProgress < OfflineWait))
			{
				// A connection that drops, or a VPN reconnecting, is waited out: what has come is kept, and each try
				// carries on from it. Given up on only after a quarter of an hour with nothing new.
				if (File.Exists(path) && new FileInfo(path).Length is var have && have > had)
				{
					(had, lastProgress) = (have, DateTime.UtcNow);
				}
				var wait = TimeSpan.FromSeconds(Math.Min(30, 2 * attempt));
				Console.WriteLine($"Download attempt {attempt} failed, trying again in {wait.TotalSeconds:0} s: {ex.Message}");
				await Task.Delay(wait, token);
			}
		}
	}

	/// <summary>
	/// Download to <paramref name="path"/>, resuming from what is already there. A phone connection can drop
	/// halfway through a book, and restarting a 500 MB download from zero would be wasteful.
	/// </summary>
	internal static async Task DownloadFileAsync(string url, string path, Action<double> progress, CancellationToken token, string? userAgent = null)
	{
		var existing = File.Exists(path) ? new FileInfo(path).Length : 0;

		using var request = new HttpRequestMessage(HttpMethod.Get, url);
		request.Headers.TryAddWithoutValidation("User-Agent", userAgent ?? DeviceRegistrationProfile.Default.DownloadUserAgent);
		if (existing > 0)
			request.Headers.Range = new RangeHeaderValue(existing, null);

		// A connection that goes quiet is given up on, rather than left at the same percentage for ever.
		using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
		stall.CancelAfter(ReadStall);
		using var response = await StalledAsIOException(Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token), token);
		if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
		{
			// Already complete.
			progress(1);
			return;
		}
		response.EnsureSuccessStatusCode();

		// The server may ignore the range and send the whole file again.
		var resuming = response.StatusCode == System.Net.HttpStatusCode.PartialContent;
		if (!resuming)
			existing = 0;
		var total = existing + (response.Content.Headers.ContentLength ?? 0);

		await using var source = await response.Content.ReadAsStreamAsync(token);
		await using var target = new FileStream(path, resuming ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, BUFFER_SIZE);

		var buffer = new byte[BUFFER_SIZE];
		var written = existing;
		int read;
		while (true)
		{
			stall.CancelAfter(ReadStall);
			if ((read = await StalledAsIOException(source.ReadAsync(buffer, stall.Token).AsTask(), token)) <= 0)
				break;
			await target.WriteAsync(buffer.AsMemory(0, read), token);
			written += read;
			if (total > 0)
				progress((double)written / total);
		}
	}

	private static async Task<T> StalledAsIOException<T>(Task<T> task, CancellationToken token)
	{
		try
		{
			return await task;
		}
		catch (OperationCanceledException) when (!token.IsCancellationRequested)
		{
			throw new IOException("The connection stalled.");
		}
	}
}
