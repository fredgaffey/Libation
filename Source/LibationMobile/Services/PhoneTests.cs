using AudioPlayer;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LibationMobile.Services;

/// <summary>Writes audio in a compressed format, for the phone tests and later for storing books smaller.</summary>
public interface IAudioEncoder
{
	/// <summary>Encode mono samples to <paramref name="path"/>. <paramref name="codec"/> is "aac" (AAC-LC) or "aach" (HE-AAC).</summary>
	void Encode(ReadOnlySpan<float> mono, int sampleRate, string path, string codec, int bitrate);

	/// <summary>Start a file to write a little at a time, at the sound's own rate (AAC only): for whole books.</summary>
	IAudioWriter Begin(string path, int sampleRate, int bitrate);
}

/// <summary>A file being encoded a piece at a time; finished on Dispose.</summary>
public interface IAudioWriter : IDisposable
{
	void Write(ReadOnlySpan<float> mono);
}

public static class AudioEncoder
{
	public static IAudioEncoder? Platform { get; set; }
}

/// <summary>
/// Measurements made on the phone itself, from Settings → Debug or the server's "phone-tests" command: how fast it
/// decodes, speeds up and encodes, and how much each smaller format loses, at 1× and when sped up. Loss is measured
/// three ways: the difference in sound (dB, over the speech band), whether the phone's speech recognizer still hears
/// the same words, and whether the syllable counter still finds the same rate. Results go to the screen and the server.
/// </summary>
public static class PhoneTests
{
	/// <summary>A format tried, by codec and bit rate (mono).</summary>
	public sealed record Format(string Codec, int Bitrate)
	{
		public string Name => $"{Codec switch { "aach" => "HE-AAC", "opus" => "Opus", _ => "AAC" }} {Bitrate / 1000}k";
		public string FileName => $"{Codec}-{Bitrate / 1000}k.{(Codec == "opus" ? "caf" : "m4a")}";
	}

	public static readonly IReadOnlyList<Format> Formats =
	[
		new("aac", 96000), new("aac", 64000), new("aac", 48000), new("aac", 32000),
		new("aach", 48000), new("aach", 32000), new("aach", 24000), new("aach", 16000),
		new("opus", 48000), new("opus", 32000), new("opus", 24000), new("opus", 16000), new("opus", 12000),
	];

	private const float FAST = 4f;
	private static readonly TimeSpan Excerpt = TimeSpan.FromSeconds(60);

	/// <summary>Where the encoded excerpts are left, to listen to afterwards.</summary>
	public static string SamplesDirectory => Path.Combine(Path.GetTempPath(), "phone-tests");

	/// <summary>Set by the app: the book to test with (the one open, or any downloaded), so the server can start a run.</summary>
	public static Func<string?>? BookPath { get; set; }

	/// <summary>Set by the app: every downloaded book, for tests that choose one.</summary>
	public static Func<IReadOnlyList<(string Id, string Title, string Path, TimeSpan Length)>>? Books { get; set; }

	/// <summary>True while a book or episode is playing. Background work (encoding, uploading) waits while it is, so
	/// it never competes with playback: decoding and encoding at once starved the player and made it crackle.</summary>
	public static Func<bool>? IsListening { get; set; }

	/// <summary>Wait while the listener is listening; says so once.</summary>
	public static async Task GiveWayAsync(Action<string>? say, CancellationToken token)
	{
		var said = false;
		while (IsListening?.Invoke() == true)
		{
			if (!said && say is not null)
				say("Paused while you listen; carries on when playback stops");
			said = true;
			await Task.Delay(2000, token);
		}
	}

	/// <summary>Length of each piece a whole book is sent in: about 7 MB at 64 kbps.</summary>
	private static readonly TimeSpan Piece = TimeSpan.FromMinutes(30);

	private static int running;

	/// <summary>What a test is given: the book to use, a way to report a line (screen and server), and when to stop.</summary>
	public sealed record Context(string BookPath, Action<string> Say, CancellationToken Token);

	/// <summary>
	/// Every test, by name. To add one: write a method taking a <see cref="Context"/> that reports with Say, and add a
	/// line here. Run it from the Mac with: Server/speechwarp/sw run DEVICE test:NAME
	/// </summary>
	public static readonly IReadOnlyDictionary<string, (string About, Func<Context, Task> Run)> Tests = new Dictionary<string, (string, Func<Context, Task>)>
	{
		["formats"] = ("decode, speed-up and encode speeds, and each smaller format's loss at 1× and 4×", c => Run(c.BookPath, c.Say, c.Token)),
		["decode"] = ("how fast this phone decodes the book", c => Task.Run(() => DecodeOnly(c), c.Token)),
		["books"] = ("uploads every downloaded book, shortest first, as AAC 64k mono in 30-minute pieces, on Wi-Fi only; carries on where it stopped", AllBooks),
		["book"] = ("uploads a whole downloaded book (the one nearest 10 hours) as AAC 64k mono in 30-minute pieces, on Wi-Fi only", WholeBook),
		["clip"] = ("uploads a minute of the book (from 10 min in, mono WAV, about 5 MB) for scoring on the Mac", Clip),
	};

	/// <summary>A server command "test:NAME" (or "test:list"): run it with the book from <see cref="BookPath"/>.</summary>
	public static async Task<string> RunCommandAsync(string name, CancellationToken token)
	{
		if (name is "" or "list")
			return string.Join("\n", Tests.Select(t => $"test:{t.Key} — {t.Value.About}"));
		if (!Tests.ContainsKey(name))
			return $"no test {name}; test:list shows them";
		// Remote tests start only once nothing is playing: they decode and encode flat out.
		await GiveWayAsync(null, token);
		return BookPath?.Invoke() is { } book ? await RunAsync(book, _ => { }, token, name) : "no downloaded book to test with";
	}

	/// <summary>A minute of the book as it decodes, unchanged but mixed to mono, sent to the server's file store.</summary>
	private static async Task Clip(Context c)
	{
		if (MobileData.IsOnMobileData)
		{
			c.Say("Clip: not sent on mobile data");
			return;
		}
		using var source = AudioBackend.OpenSource(c.BookPath);
		var from = TimeSpan.FromSeconds(Math.Min(600, Math.Max(0, source.Duration.TotalSeconds - 70)));
		source.Seek(from);
		var mono = Mono(Read(source, (int)(Excerpt.TotalSeconds * source.SampleRate) * source.Channels, out _), source.Channels,
			(int)(Excerpt.TotalSeconds * source.SampleRate));
		Directory.CreateDirectory(SamplesDirectory);
		var path = Path.Combine(SamplesDirectory, "clip.wav");
		WriteWav(path, mono, source.SampleRate);
		var name = $"clip-{Path.GetFileNameWithoutExtension(c.BookPath)}-{from.TotalSeconds:0}s.wav";
		c.Say(await RemoteLog.UploadAsync(path, name) ? $"Clip sent: {name}, {new FileInfo(path).Length / 1_000_000.0:0.0} MB" : "Clip: upload failed");
		File.Delete(path);
	}

	/// <summary>
	/// A whole book for scoring and training on the Mac: the downloaded one nearest an ordinary 10 hours, re-encoded to
	/// AAC 64k mono (as good as the original to a recognizer) and sent in 30-minute pieces, stopping if Wi-Fi is lost.
	/// </summary>
	private static async Task WholeBook(Context c)
	{
		var books = Books?.Invoke() ?? [];
		if (books.Count == 0)
		{
			c.Say("Book: none downloaded");
			return;
		}
		var book = books.OrderBy(b => Math.Abs((b.Length - TimeSpan.FromHours(10)).TotalMinutes)).First();
		using (StayAwake.Transfer())
			await SendBook(c, book, []);
	}

	/// <summary>
	/// Every downloaded book, shortest first, the same way as <see cref="WholeBook"/>. Pieces already sent are noted
	/// on the phone (Samples/books-sent.txt), so running it again after an interruption carries on where it stopped.
	/// </summary>
	private static async Task AllBooks(Context c)
	{
		var books = (Books?.Invoke() ?? []).OrderBy(b => b.Length).ToList();
		Directory.CreateDirectory(SamplesDirectory);
		var notes = Path.Combine(SamplesDirectory, "books-sent.txt");
		var sent = File.Exists(notes) ? File.ReadAllLines(notes).ToHashSet() : [];
		c.Say($"Books: {books.Count} downloaded, {books.Sum(b => b.Length.TotalHours):0} h");
		using var awake = StayAwake.Transfer();
		foreach (var book in books)
		{
			if (!await SendBook(c, book, sent, notes))
				return;
		}
		c.Say("Books: all sent");
	}

	/// <summary>One book as AAC 64k mono pieces of 30 minutes: false if it had to stop (mobile data, upload failed).</summary>
	private static async Task<bool> SendBook(Context c, (string Id, string Title, string Path, TimeSpan Length) book, HashSet<string> sent, string? notes = null)
	{
		using var source = AudioBackend.OpenSource(book.Path);
		var rate = source.SampleRate;
		var pieces = (int)Math.Ceiling(source.Duration / Piece);
		if (Enumerable.Range(0, pieces).All(i => sent.Contains($"{book.Id} {i}")))
			return true;
		c.Say($"Book: {book.Title} ({book.Id}), {book.Length.TotalHours:0.0} h, {pieces} pieces");
		Directory.CreateDirectory(SamplesDirectory);
		var path = Path.Combine(SamplesDirectory, "piece.m4a");
		var bytes = 0L;
		for (var i = 0; i < pieces; i++)
		{
			c.Token.ThrowIfCancellationRequested();
			if (sent.Contains($"{book.Id} {i}"))
				continue;
			if (MobileData.IsOnMobileData)
			{
				c.Say($"Book: stopped at piece {i + 1} of {pieces}: on mobile data. Run again on Wi-Fi to carry on.");
				return false;
			}
			source.Seek(TimeSpan.FromSeconds(i * Piece.TotalSeconds)); // pieces already sent are skipped
			var frames = (long)Math.Min(Piece.TotalSeconds * rate, (source.Duration.TotalSeconds - i * Piece.TotalSeconds) * rate);
			using (var writer = AudioEncoder.Platform!.Begin(path, rate, 64000))
			{
				// Ten seconds at a time: a whole piece at once would be hundreds of MB.
				var step = 10 * rate;
				for (long done = 0; done < frames; done += step)
				{
					await GiveWayAsync(c.Say, c.Token);
					var count = (int)Math.Min(step, frames - done);
					var chunk = Read(source, count * source.Channels, out _);
					if (chunk.Length == 0)
						break;
					writer.Write(Mono(chunk, source.Channels, chunk.Length / source.Channels));
				}
			}
			await GiveWayAsync(c.Say, c.Token);
			var name = $"book-{book.Id}-{i:000}-of-{pieces:000}.m4a";
			if (!await RemoteLog.UploadAsync(path, name))
			{
				c.Say($"Book: piece {i + 1} of {pieces} failed to upload; stopped");
				return false;
			}
			sent.Add($"{book.Id} {i}");
			if (notes is not null)
				File.AppendAllLines(notes, [$"{book.Id} {i}"]);
			bytes += new FileInfo(path).Length;
			if (i % 8 == 7 || i == pieces - 1)
				c.Say($"Book: {book.Id} {i + 1} of {pieces} pieces sent, {bytes / 1_000_000} MB");
		}
		File.Delete(path);
		return true;
	}

	private static void DecodeOnly(Context c)
	{
		using var source = AudioBackend.OpenSource(c.BookPath);
		var seconds = Math.Min(600, source.Duration.TotalSeconds);
		Read(source, (int)(seconds * source.SampleRate) * source.Channels, out var took);
		c.Say($"Decode: {seconds / took.TotalSeconds:0}× real time over {seconds:0} s ({source.SampleRate} Hz, {source.Channels} ch)");
	}

	/// <summary>Run the test <paramref name="name"/> on <paramref name="bookPath"/>. Each line goes to <paramref name="line"/> and the server.</summary>
	public static async Task<string> RunAsync(string bookPath, Action<string> line, CancellationToken token, string name = "formats")
	{
		if (Interlocked.Exchange(ref running, 1) == 1)
			return "Tests already running";
		var report = new StringBuilder();
		void Say(string text)
		{
			report.AppendLine(text);
			RemoteLog.Add("test", text);
			line(text);
		}
		try
		{
			Say($"test:{name} · build {RemoteLog.BinaryHash}");
			await Task.Run(() => Tests[name].Run(new Context(bookPath, Say, token)), token);
		}
		catch (OperationCanceledException)
		{
			Say("Stopped.");
		}
		catch (Exception ex)
		{
			Say($"Failed: {ex.GetType().Name}: {ex.Message}");
		}
		finally
		{
			Volatile.Write(ref running, 0);
		}
		return report.ToString();
	}

	private static async Task Run(string bookPath, Action<string> say, CancellationToken token)
	{
		var started = Stopwatch.StartNew();
		say($"Phone tests, build {RemoteLog.BinaryHash} · {Path.GetFileName(bookPath)}");
		Directory.CreateDirectory(SamplesDirectory);

		// Decoding: five minutes of the book, straight from the file.
		using var source = AudioBackend.OpenSource(bookPath);
		var rate = source.SampleRate;
		var channels = source.Channels;
		say($"Book: {rate} Hz, {channels} channel(s), {new FileInfo(bookPath).Length * 8 / source.Duration.TotalSeconds / 1000:0} kbps, {source.Duration:h\\:mm\\:ss}");
		var from = TimeSpan.FromSeconds(Math.Min(600, Math.Max(0, source.Duration.TotalSeconds - 400)));
		source.Seek(from);
		var decodeSeconds = Math.Min(300, source.Duration.TotalSeconds - from.TotalSeconds);
		var all = Read(source, (int)(decodeSeconds * rate), out var decodeTime);
		say($"Decode: {decodeSeconds / decodeTime.TotalSeconds:0}× real time");
		token.ThrowIfCancellationRequested();

		var original = Mono(all, channels, (int)(Excerpt.TotalSeconds * rate));

		// Speeding up: the same minute at the speeds used most.
		foreach (var speed in new[] { 1f, 3f, 4.5f })
		{
			var watch = Stopwatch.StartNew();
			Stretch(original, rate, speed);
			say($"Speed up to {speed}×: {Excerpt.TotalSeconds / watch.Elapsed.TotalSeconds:0}× real time");
		}
		token.ThrowIfCancellationRequested();

		var originalFast = Stretch(original, rate, FAST);
		var originalPath = Path.Combine(SamplesDirectory, "original.m4a");
		File.Delete(originalPath);

		// Speech recognition of the original, as the words each format is held to.
		var words = new Dictionary<string, string?>();
		var canHear = Transcriber.Platform is { IsAvailable: true } && !MobileData.IsOnMobileData;
		if (canHear)
		{
			words["1x"] = await HearAsync(original, rate, "original-1x", token);
			words["fast"] = await HearAsync(originalFast, rate, "original-fast", token);
			say($"Speech recognition, original at {FAST}× vs 1×: {Agreement(words["1x"], words["fast"]):P0} of words the same");
		}
		else
			say("Speech recognition: skipped (not available, or on mobile data)");

		var syllablesOriginal = SyllableRate(original, rate);
		say($"Syllables: original {syllablesOriginal:0.0}/s");
		say("Format | size/hour | encode | decode | sound diff 1× / 4× | words 1× / 4× | syllables");

		foreach (var format in Formats)
		{
			token.ThrowIfCancellationRequested();
			var path = Path.Combine(SamplesDirectory, format.FileName);
			try
			{
				var encodeWatch = Stopwatch.StartNew();
				AudioEncoder.Platform!.Encode(original, rate, path, format.Codec, format.Bitrate);
				var encode = Excerpt.TotalSeconds / encodeWatch.Elapsed.TotalSeconds;
				var mbPerHour = new FileInfo(path).Length / Excerpt.TotalHours / 1_000_000;

				using var back = AudioBackend.OpenSource(path);
				// Opus is made at 48 kHz and HE-AAC at 44 kHz or more: back to the book's rate to compare.
				var backFrames = (int)((long)original.Length * back.SampleRate / rate);
				var decoded = ToRate(Mono(Read(back, backFrames * back.Channels, out var decodeBack), back.Channels, backFrames), back.SampleRate, rate);
				var decode = Excerpt.TotalSeconds / Math.Max(decodeBack.TotalSeconds, 0.001);

				var diff = SoundDifference(original, decoded, rate);
				var decodedFast = Stretch(decoded, rate, FAST);
				var diffFast = SoundDifference(originalFast, decodedFast, rate);

				var heard = "–";
				if (canHear)
				{
					var at1 = Agreement(words["1x"], await HearAsync(decoded, rate, format.Codec + "-1x", token));
					var atFast = Agreement(words["fast"], await HearAsync(decodedFast, rate, format.Codec + "-fast", token));
					heard = $"{at1:P0} / {atFast:P0}";
				}
				var syllables = SyllableRate(decoded, rate);
				say($"{format.Name} | {mbPerHour:0.0} MB | {encode:0}× | {decode:0}× | {diff:0.0} / {diffFast:0.0} dB | {heard} | {syllables:0.0}/s");
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				say($"{format.Name} | failed: {ex.Message}");
			}
		}
		say($"Done in {started.Elapsed.TotalSeconds:0} s. Sound diff: lower is closer (under ~2 dB is hard to hear). Words: how many the recognizer hears the same as in the original.");
	}

	private static float[] Read(IPcmSource source, int samples, out TimeSpan took)
	{
		var all = new float[samples];
		var watch = Stopwatch.StartNew();
		var filled = 0;
		while (filled < samples)
		{
			var read = source.Read(all.AsSpan(filled, Math.Min(16384, samples - filled)));
			if (read <= 0)
				break;
			filled += read;
		}
		took = watch.Elapsed;
		return filled == samples ? all : all[..filled];
	}

	/// <summary>Linear resampling, enough for comparing the speech band; no change when the rates match.</summary>
	private static float[] ToRate(float[] mono, int from, int to)
	{
		if (from == to)
			return mono;
		var output = new float[(int)((long)mono.Length * to / from)];
		var step = from / (double)to;
		for (var i = 0; i < output.Length; i++)
		{
			var x = i * step;
			var j = (int)x;
			var t = (float)(x - j);
			output[i] = j + 1 < mono.Length ? mono[j] * (1 - t) + mono[j + 1] * t : mono[Math.Min(j, mono.Length - 1)];
		}
		return output;
	}

	private static float[] Mono(float[] interleaved, int channels, int frames)
	{
		frames = Math.Min(frames, interleaved.Length / channels);
		var mono = new float[frames];
		for (var f = 0; f < frames; f++)
		{
			var sum = 0f;
			for (var c = 0; c < channels; c++)
				sum += interleaved[f * channels + c];
			mono[f] = sum / channels;
		}
		return mono;
	}

	private static float[] Stretch(float[] mono, int rate, float speed)
	{
		using var stretcher = AudioBackend.CreateStretcher(rate, 1);
		stretcher.Speed = speed;
		var output = new List<float>(mono.Length);
		var chunk = new float[8192];
		for (var i = 0; i < mono.Length; i += 4096)
		{
			stretcher.Write(mono.AsSpan(i, Math.Min(4096, mono.Length - i)));
			int read;
			while ((read = stretcher.Read(chunk)) > 0)
				output.AddRange(chunk.AsSpan(0, read));
		}
		stretcher.Flush();
		int rest;
		while ((rest = stretcher.Read(chunk)) > 0)
			output.AddRange(chunk.AsSpan(0, rest));
		return output.ToArray();
	}

	private static double? SyllableRate(float[] mono, int rate)
	{
		var counter = new SyllableCounter(rate, 1);
		counter.Reset(0);
		counter.Write(mono);
		return counter.Rate(TimeSpan.FromSeconds(mono.Length / (double)rate), TimeSpan.FromSeconds(10));
	}

	/// <summary>
	/// How different two recordings sound, in dB: the speech band's spectrum (100 Hz to 8 kHz, in 32 bands) averaged
	/// over each second, compared second by second. Averaging over a second makes it blind to the codec's small delay.
	/// </summary>
	private static double SoundDifference(float[] a, float[] b, int rate)
	{
		var seconds = Math.Min(a.Length, b.Length) / rate;
		if (seconds == 0)
			return double.NaN;
		double total = 0;
		var count = 0;
		for (var s = 0; s < seconds; s++)
		{
			var sa = BandLevels(a.AsSpan(s * rate, rate), rate);
			var sb = BandLevels(b.AsSpan(s * rate, rate), rate);
			for (var i = 0; i < sa.Length; i++)
			{
				// Silence is not compared: below this, neither is heard.
				if (sa[i] < -70 && sb[i] < -70)
					continue;
				var d = sa[i] - sb[i];
				total += d * d;
				count++;
			}
		}
		return count == 0 ? 0 : Math.Sqrt(total / count);
	}

	/// <summary>Average level in dB of 32 bands, log-spaced from 100 Hz to 8 kHz, over <paramref name="samples"/>.</summary>
	private static double[] BandLevels(ReadOnlySpan<float> samples, int rate)
	{
		const int N = 2048;
		const int BANDS = 32;
		var power = new double[N / 2];
		var re = new double[N];
		var im = new double[N];
		var frames = 0;
		for (var start = 0; start + N <= samples.Length; start += N / 2)
		{
			for (var i = 0; i < N; i++)
			{
				re[i] = samples[start + i] * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (N - 1)));
				im[i] = 0;
			}
			Fft(re, im);
			for (var i = 0; i < N / 2; i++)
				power[i] += re[i] * re[i] + im[i] * im[i];
			frames++;
		}
		var levels = new double[BANDS];
		for (var band = 0; band < BANDS; band++)
		{
			var lo = 100 * Math.Pow(80, band / (double)BANDS);
			var hi = 100 * Math.Pow(80, (band + 1) / (double)BANDS);
			int first = (int)(lo * N / rate), last = Math.Max(first + 1, (int)(hi * N / rate));
			double sum = 0;
			for (var i = first; i < last && i < N / 2; i++)
				sum += power[i];
			levels[band] = 10 * Math.Log10(sum / Math.Max(1, frames) / (last - first) + 1e-12);
		}
		return levels;
	}

	private static void Fft(double[] re, double[] im)
	{
		var n = re.Length;
		for (int i = 1, j = 0; i < n; i++)
		{
			var bit = n >> 1;
			for (; (j & bit) != 0; bit >>= 1)
				j ^= bit;
			j ^= bit;
			if (i < j)
			{
				(re[i], re[j]) = (re[j], re[i]);
				(im[i], im[j]) = (im[j], im[i]);
			}
		}
		for (var len = 2; len <= n; len <<= 1)
		{
			var angle = -2 * Math.PI / len;
			double wr = Math.Cos(angle), wi = Math.Sin(angle);
			for (var i = 0; i < n; i += len)
			{
				double cr = 1, ci = 0;
				for (var k = 0; k < len / 2; k++)
				{
					int a = i + k, b = a + len / 2;
					var tr = re[b] * cr - im[b] * ci;
					var ti = re[b] * ci + im[b] * cr;
					re[b] = re[a] - tr; im[b] = im[a] - ti;
					re[a] += tr; im[a] += ti;
					(cr, ci) = (cr * wr - ci * wi, cr * wi + ci * wr);
				}
			}
		}
	}

	/// <summary>The words the phone's speech recognizer hears in <paramref name="mono"/>; null if it could not.</summary>
	private static async Task<string?> HearAsync(float[] mono, int rate, string name, CancellationToken token)
	{
		var path = Path.Combine(SamplesDirectory, name + ".wav");
		WriteWav(path, mono, rate);
		var language = System.Globalization.CultureInfo.CurrentUICulture.Name is { Length: > 0 } culture ? culture : "en-US";
		var text = new StringBuilder();
		try
		{
			await Transcriber.Platform!.TranscribeAsync(path, 0, language, l => text.Append(' ').Append(l.Text), _ => { }, token);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			Console.WriteLine($"Phone tests: speech recognition of {name} failed: {ex.Message}");
			return null;
		}
		finally
		{
			File.Delete(path);
		}
		return text.ToString();
	}

	/// <summary>The share of <paramref name="reference"/>'s words that <paramref name="heard"/> has, in order (1 − word error rate).</summary>
	public static double? Agreement(string? reference, string? heard)
	{
		if (reference is null || heard is null)
			return null;
		static string[] Words(string text) => text.ToLowerInvariant()
			.Split((char[])[' ', '\n', '\t', '.', ',', '!', '?', ';', ':', '"', '“', '”'], StringSplitOptions.RemoveEmptyEntries);
		var r = Words(reference);
		var h = Words(heard);
		if (r.Length == 0)
			return null;
		var previous = new int[h.Length + 1];
		var current = new int[h.Length + 1];
		for (var j = 0; j <= h.Length; j++)
			previous[j] = j;
		for (var i = 1; i <= r.Length; i++)
		{
			current[0] = i;
			for (var j = 1; j <= h.Length; j++)
				current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + (r[i - 1] == h[j - 1] ? 0 : 1));
			(previous, current) = (current, previous);
		}
		return Math.Max(0, 1 - previous[h.Length] / (double)r.Length);
	}

	private static void WriteWav(string path, float[] mono, int rate)
	{
		using var file = new BinaryWriter(File.Create(path));
		file.Write("RIFF"u8);
		file.Write(36 + mono.Length * 2);
		file.Write("WAVEfmt "u8);
		file.Write(16);
		file.Write((short)1);
		file.Write((short)1);
		file.Write(rate);
		file.Write(rate * 2);
		file.Write((short)2);
		file.Write((short)16);
		file.Write("data"u8);
		file.Write(mono.Length * 2);
		foreach (var sample in mono)
			file.Write((short)Math.Clamp(sample * 32767f, -32768f, 32767f));
	}
}
