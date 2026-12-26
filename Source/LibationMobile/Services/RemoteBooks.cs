using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LibationMobile.Services;

/// <summary>One chapter of a book hosted as separate audio files.</summary>
/// <param name="File">Its file name beside book.json. Changes when the chapter is recorded again.</param>
/// <param name="Bytes">Its size, to check a download; 0 if not given.</param>
public record RemoteChapter(string Title, string File, double Seconds, long Bytes)
{
	/// <summary>Recordings in other voices already uploaded, by voice id. <see cref="File"/> is the best one so far.</summary>
	public IReadOnlyDictionary<string, RemoteChapter> Voices { get; init; } = new Dictionary<string, RemoteChapter>();

	/// <summary>
	/// A whole-book file's conversion guide from earlier versions, given by whoever made the book: by old file name,
	/// [old seconds, new seconds] pairs. A place moves along straight lines between them; old passages that were cut
	/// all map to the one new place they give.
	/// </summary>
	public IReadOnlyDictionary<string, IReadOnlyList<(double From, double To)>> ConvertFrom { get; init; } = new Dictionary<string, IReadOnlyList<(double, double)>>();
}

/// <summary>A voice the book is (being) recorded in, best first in book.json.</summary>
public record RemoteVoice(string Id, string Name);

/// <summary>
/// A book's book.json: <c>{"version":1,"id","title","author","narrator","seconds","chapters":[{"title","file","seconds","bytes"}]}</c>.
/// </summary>
public record RemoteBookManifest(string Id, string Title, string? Author, string? Narrator, double Seconds, IReadOnlyList<RemoteChapter> Chapters)
{
	public IReadOnlyList<RemoteVoice> Voices { get; init; } = [];

	/// <summary>
	/// One whole-book file (book.m4b.json), played and downloaded like an Audible book once it is on the phone: its
	/// chapter marks come from the file. Its one entry in <see cref="Chapters"/> is that file; none listed yet is a book
	/// still being uploaded, tried again later.
	/// </summary>
	public bool IsSingleFile { get; init; }

	/// <summary>A whole-book file's recordings, by voice id: each is another voice of the same book.</summary>
	public IReadOnlyDictionary<string, RemoteChapter> Files { get; init; } = new Dictionary<string, RemoteChapter>();

	/// <summary>book.m4b.json's "cover": a picture beside it. Optional.</summary>
	public string? Cover { get; init; }

	/// <summary>book.m4b.json's "companion": {"pdf","marks"}, files beside it (docs/features/pdf-companion.md). Optional.</summary>
	public (string Pdf, string Marks)? Companion { get; init; }

	/// <summary>A voice id as a name in the menu: "bm_george" is George.</summary>
	public static string VoiceName(string id) => id switch
	{
		_ when id.StartsWith("espeak", StringComparison.OrdinalIgnoreCase) => "eSpeak",
		_ when id.IndexOf('_') is > 0 and var u && u < id.Length - 1 => char.ToUpperInvariant(id[u + 1]) + id[(u + 2)..],
		_ => id,
	};

	/// <summary>The voices at least one chapter has, in book.json's order.</summary>
	public IReadOnlyList<RemoteVoice> AvailableVoices()
		=> IsSingleFile ? Files.Keys.Select(k => new RemoteVoice(k, VoiceName(k))).ToList()
			: Voices.Where(v => Chapters.Any(c => c.Voices.ContainsKey(v.Id))).ToList();

	/// <summary>
	/// The book in one voice: each chapter's recording in it where there is one, else the chapter's best so far. Null
	/// or an unknown voice is the best of each. Lengths differ between voices, so the timeline does too.
	/// </summary>
	public RemoteBookManifest ForVoice(string? voice)
	{
		if (voice is null)
			return this;
		if (IsSingleFile)
			return Files.TryGetValue(voice, out var whole) ? this with { Chapters = [whole], Seconds = whole.Seconds } : this;
		var chapters = Chapters.Select(c => c.Voices.TryGetValue(voice, out var v) ? c with { File = v.File, Seconds = v.Seconds, Bytes = v.Bytes } : c).ToList();
		return this with { Chapters = chapters, Seconds = chapters.Sum(c => c.Seconds) };
	}

	public const int VERSION = 1;

	public static RemoteBookManifest Parse(string json)
	{
		using var document = JsonDocument.Parse(json);
		var root = document.RootElement;
		if (root.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("book.json is not a JSON object.");
		if (Number(root, "version") is { } version && version > VERSION)
			throw new InvalidDataException($"book.json is version {version}; this app reads version {VERSION}. Update the app.");
		var id = Text(root, "id") ?? throw new InvalidDataException("book.json has no id.");
		// book.m4b.json: {"version":1,"id","title","seconds","files":{"espeak":{"file","bytes","seconds"},…}}, listing a
		// voice only once its file is all uploaded, best first: the first listed is the one played unless another is chosen.
		if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Object)
		{
			var title = Text(root, "title") ?? id;
			var listed = files.EnumerateObject()
				.Where(f => Text(f.Value, "file") is not null)
				.Select(f => (Voice: f.Name, Chapter: new RemoteChapter(title, Text(f.Value, "file")!, Number(f.Value, "seconds") ?? Number(root, "seconds") ?? 0, (long)(Number(f.Value, "bytes") ?? 0))
				{ ConvertFrom = Conversions(f.Value) }))
				.ToList();
			return new RemoteBookManifest(id, title, Text(root, "author"), Text(root, "narrator"),
				listed.FirstOrDefault().Chapter?.Seconds ?? Number(root, "seconds") ?? 0, listed.Take(1).Select(f => f.Chapter).ToList())
			{
				IsSingleFile = true,
				Files = listed.ToDictionary(f => f.Voice, f => f.Chapter),
				Cover = Text(root, "cover"),
				Companion = root.TryGetProperty("companion", out var companion) && Text(companion, "pdf") is { } pdf && Text(companion, "marks") is { } marks ? (pdf, marks) : null,
			};
		}
		var chapters = new List<RemoteChapter>();
		if (root.TryGetProperty("chapters", out var list) && list.ValueKind == JsonValueKind.Array)
			foreach (var c in list.EnumerateArray())
				if (Text(c, "file") is { } file && Number(c, "seconds") is { } seconds && seconds > 0)
				{
					var title = Text(c, "title") ?? $"Chapter {chapters.Count + 1}";
					var voices = new Dictionary<string, RemoteChapter>();
					if (c.TryGetProperty("voices", out var vs) && vs.ValueKind == JsonValueKind.Object)
						foreach (var v in vs.EnumerateObject())
							if (Text(v.Value, "file") is { } vf && Number(v.Value, "seconds") is { } vsec && vsec > 0)
								voices[v.Name] = new RemoteChapter(title, vf, vsec, (long)(Number(v.Value, "bytes") ?? 0));
					chapters.Add(new RemoteChapter(title, file, seconds, (long)(Number(c, "bytes") ?? 0)) { Voices = voices });
				}
		if (chapters.Count == 0)
			throw new InvalidDataException("book.json lists no chapters.");
		var voiceList = new List<RemoteVoice>();
		if (root.TryGetProperty("voices", out var vl) && vl.ValueKind == JsonValueKind.Array)
			foreach (var v in vl.EnumerateArray())
				if (Text(v, "id") is { } vid)
					voiceList.Add(new RemoteVoice(vid, Text(v, "name") ?? vid));
		return new RemoteBookManifest(id, Text(root, "title") ?? id, Text(root, "author"), Text(root, "narrator"),
			chapters.Sum(c => c.Seconds), chapters) { Voices = voiceList };
	}

	/// <summary>"convert": {"old-file.m4b": [[old seconds, new seconds], …]} in a file's entry.</summary>
	private static Dictionary<string, IReadOnlyList<(double, double)>> Conversions(JsonElement file)
	{
		var guides = new Dictionary<string, IReadOnlyList<(double, double)>>();
		if (file.ValueKind != JsonValueKind.Object || !file.TryGetProperty("convert", out var convert) || convert.ValueKind != JsonValueKind.Object)
			return guides;
		foreach (var old in convert.EnumerateObject())
		{
			if (old.Value.ValueKind != JsonValueKind.Array)
				continue;
			var pairs = new List<(double, double)>();
			foreach (var pair in old.Value.EnumerateArray())
				if (pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() >= 2 && pair[0].ValueKind == JsonValueKind.Number && pair[1].ValueKind == JsonValueKind.Number)
					pairs.Add((pair[0].GetDouble(), pair[1].GetDouble()));
			if (pairs.Count > 0)
				guides[old.Name] = pairs.OrderBy(p => p.Item1).ToList();
		}
		return guides;
	}

	/// <summary>A place in an old version moved by a conversion guide: along the straight line between the pairs around it.</summary>
	public static double ConvertPlace(IReadOnlyList<(double From, double To)> guide, double seconds)
	{
		if (seconds <= guide[0].From)
			return Math.Max(0, guide[0].To);
		for (var i = 0; i + 1 < guide.Count; i++)
		{
			var (a, b) = (guide[i], guide[i + 1]);
			if (seconds < b.From)
				return b.From > a.From ? a.To + (seconds - a.From) * (b.To - a.To) / (b.From - a.From) : a.To;
		}
		// Past the last pair: on at the same pace.
		return guide[^1].To + (seconds - guide[^1].From);
	}

	/// <summary>Where each chapter starts on the book's timeline, in seconds, and the end as a last entry.</summary>
	public double[] Starts()
	{
		var starts = new double[Chapters.Count + 1];
		for (var i = 0; i < Chapters.Count; i++)
			starts[i + 1] = starts[i] + Chapters[i].Seconds;
		return starts;
	}

	private static string? Text(JsonElement e, string name)
		=> e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s.Trim() : null;

	private static double? Number(JsonElement e, string name)
		=> e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}

/// <summary>
/// Books hosted as one audio file per chapter beside a book.json (added with the remote "add-book:ADDRESS" command), shown
/// in My Books with the Audible ones. Each is kept in RemoteBooks/ID/: book.json, source.txt (its address, which may hold
/// a secret: never logged), and the chapters by file name. Chapters download one after another in the background, the
/// one being played first; one not there yet (a 404 while it is still being uploaded) is tried again later, and book.json
/// is read again now and then, since a chapter recorded again gets a new file name.
/// </summary>
public class RemoteBooks
{
	public const string ASIN_PREFIX = "remote-";
	private const string USER_AGENT = "Libation/1.0 (book download)";
	private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(2);
	private static readonly TimeSpan ManifestEvery = TimeSpan.FromMinutes(30);
	/// <summary>Coming to the front and the refresh button reread every listing, but not more often than this.</summary>
	private static readonly TimeSpan RereadAtMostEvery = TimeSpan.FromMinutes(1);
	private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

	private readonly string root;
	private readonly Lock locker = new();
	private readonly Dictionary<string, Entry> books = new();

	/// <summary>A book was added or changed, or a chapter arrived. Raised on a background thread.</summary>
	public event Action? Changed;

	/// <summary>add-book named this book (its library id): it comes back from the Archive if it was there.</summary>
	public event Action<string>? Added;

	private sealed class Entry(RemoteBookManifest manifest, string folder, string source, DateTimeOffset added)
	{
		public RemoteBookManifest Manifest = manifest;
		public readonly string Folder = folder;
		public readonly string Source = source;
		public readonly DateTimeOffset Added = added;
		public DateTimeOffset ManifestRead = DateTimeOffset.MinValue;
		/// <summary>The chapter the player wants next; downloaded before the rest.</summary>
		public volatile int Wanted = -1;
		public DateTime WantedAt;
		public Task? Worker;
		/// <summary>The voice chosen in the player (voice.txt); null is the best recording of each chapter.</summary>
		public string? Voice
		{
			get => File.Exists(Path.Combine(Folder, "voice.txt")) && File.ReadAllText(Path.Combine(Folder, "voice.txt")).Trim() is { Length: > 0 } v
				// A voice taken off the server is no longer a choice: the first one listed plays instead.
				&& (!Manifest.IsSingleFile || Manifest.Files.ContainsKey(v)) ? v : null;
			set { if (value is null) File.Delete(Path.Combine(Folder, "voice.txt")); else File.WriteAllText(Path.Combine(Folder, "voice.txt"), value); }
		}
		/// <summary>The book in the chosen voice: what is downloaded.</summary>
		public RemoteBookManifest Target => Manifest.ForVoice(Voice);
		/// <summary>
		/// The book as it plays. A whole-book file: the chosen voice once it is all here; until then the voice played before
		/// (playing-voice.txt), if its file is still here, so a new voice takes over only when it has finished downloading.
		/// </summary>
		public RemoteBookManifest Playing
		{
			get
			{
				var target = Target;
				if (!target.IsSingleFile || target.Chapters is not [var file] || File.Exists(ChapterPath(this, file)))
					return target;
				if (PlayingVoice is { } before && Manifest.Files.TryGetValue(before, out var old) && File.Exists(ChapterPath(this, old)))
					return Manifest.ForVoice(before);
				// A new version published under a new name (or the voice taken off the server): the copy on the phone
				// plays, as an Audible download does, until the new one is all here and takes over.
				if (PlayingFile is { } kept && kept != file.File && File.Exists(ChapterPath(this, new RemoteChapter("", kept, 0, 0))))
				{
					var chapter = new RemoteChapter(target.Title, kept, 0, 0);
					var seconds = CachedChapters(this, chapter)?.Sum(c => c.Duration.TotalSeconds) ?? target.Seconds;
					return target with { Chapters = [chapter with { Seconds = seconds }], Seconds = seconds };
				}
				return target;
			}
		}
		/// <summary>The voice the saved place belongs to: the one last opened in the player.</summary>
		public string? PlayingVoice
		{
			get => File.Exists(Path.Combine(Folder, "playing-voice.txt")) && File.ReadAllText(Path.Combine(Folder, "playing-voice.txt")).Trim() is { Length: > 0 } v ? v : null;
			set { if (value is null) File.Delete(Path.Combine(Folder, "playing-voice.txt")); else File.WriteAllText(Path.Combine(Folder, "playing-voice.txt"), value); }
		}
		/// <summary>
		/// The file the saved place belongs to (playing-file.txt): with <see cref="PlayingVoice"/>, so the place can still be
		/// moved after that voice is taken off the server, from its chapter list kept here.
		/// </summary>
		public string? PlayingFile
		{
			get => File.Exists(Path.Combine(Folder, "playing-file.txt")) && File.ReadAllText(Path.Combine(Folder, "playing-file.txt")).Trim() is { Length: > 0 } v ? v : null;
			set { if (value is null) File.Delete(Path.Combine(Folder, "playing-file.txt")); else File.WriteAllText(Path.Combine(Folder, "playing-file.txt"), value); }
		}
		/// <summary>When each file that failed may be tried again, and how many times in a row it has failed.</summary>
		public readonly Dictionary<string, (DateTimeOffset RetryAt, int Failures)> Retry = new();
		/// <summary>The cover and the companion are on the phone (or the book has none), else when to try again.</summary>
		public bool ExtrasDone;
		public DateTimeOffset ExtrasRetryAt;
		public int ExtrasFailures;
		/// <summary>The voice id of a single-file manifest's one file.</summary>
		public string? VoiceOf(RemoteBookManifest m)
			=> m.IsSingleFile && m.Chapters is [var f]
				? Manifest.Files.FirstOrDefault(p => p.Value.File == f.File).Key ?? (f.File == PlayingFile ? PlayingVoice : null)
				: null;
		/// <summary>Download every chapter (the Download button, and add-book), not only the ones played.</summary>
		public bool DownloadAll => File.Exists(Path.Combine(Folder, "download-all"));
		public readonly SemaphoreSlim Wake = new(0);
		/// <summary>One companion fetch at a time: the player and the downloads both ask, and share the .partial files.</summary>
		public readonly SemaphoreSlim CompanionLock = new(1, 1);
		/// <summary>The file being downloaded now, and how to stop it: another voice chosen meanwhile goes first.</summary>
		public volatile string? Downloading;
		public CancellationTokenSource? DownloadCancel;
	}

	public RemoteBooks(string dataDirectory)
	{
		root = Path.Combine(dataDirectory, "RemoteBooks");
		Directory.CreateDirectory(root);
		foreach (var folder in Directory.GetDirectories(root))
			try
			{
				var manifest = RemoteBookManifest.Parse(File.ReadAllText(Path.Combine(folder, "book.json")));
				var source = File.ReadAllText(Path.Combine(folder, "source.txt")).Trim();
				books[manifest.Id] = new Entry(manifest, folder, source, Directory.GetCreationTimeUtc(folder));
			}
			catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
			{
				Console.WriteLine($"Remote book in {Path.GetFileName(folder)} could not be read: {ex.Message}");
			}
	}

	/// <summary>The book's own files in its folder, beside the chapters.</summary>
	private static readonly HashSet<string> Metadata = ["book.json", "source.txt", "download-all", "voice.txt", "timeline.json", "playing-voice.txt",
		"playing-file.txt", "voice-asked", "version-notice.txt", "updated", "companion.pdf", "companion-marks.json", "companion-source.txt"];

	public static bool Owns(string asin) => asin.StartsWith(ASIN_PREFIX, StringComparison.Ordinal);

	/// <summary>The books, as library rows.</summary>
	public IReadOnlyList<CatalogBook> CatalogBooks()
	{
		List<Entry> all;
		lock (locker)
			all = books.Values.ToList();
		// The cover's address is not given (it holds the server's secret): the row asks GetCoverAsync, which keeps it here.
		return all.Select(e =>
		{
			var shown = Shown(e);
			return new CatalogBook(ASIN_PREFIX + e.Manifest.Id, shown.Title, null, shown.Author ?? "", shown.Narrator,
				(int)Math.Round(shown.Seconds / 60), e.Manifest.Cover, e.Added);
		}).ToList();
	}

	/// <summary>
	/// The book as the row, the player and the lock screen show it: a whole-book file's narrator is the voice playing
	/// ("George"), and its length that voice's, since voices read at different speeds.
	/// </summary>
	private static RemoteBookManifest Shown(Entry e)
	{
		var playing = e.Playing;
		return e.VoiceOf(playing) is { } voice ? playing with { Narrator = RemoteBookManifest.VoiceName(voice) } : playing;
	}

	private static string? CoverPath(Entry e)
		=> e.Manifest.Cover is { } cover ? Path.Combine(e.Folder, string.Concat(cover.Split(Path.GetInvalidFileNameChars()))) : null;

	/// <summary>The cover on the phone, or null until it has been fetched (in the background, with the downloads).</summary>
	public async Task<byte[]?> GetCoverAsync(string asin)
	{
		if (Find(asin) is not { } e || CoverPath(e) is not { } path)
			return null;
		if (File.Exists(path))
			try { return await File.ReadAllBytesAsync(path); }
			catch (IOException) { return null; }
		Start(e);
		return null;
	}

	private byte[]? CoverBytes(Entry e)
	{
		try { return CoverPath(e) is { } path && File.Exists(path) ? File.ReadAllBytes(path) : null; }
		catch (IOException) { return null; }
	}

	/// <summary>Chapters on the phone, and how many there are.</summary>
	public (int Have, int Total) Progress(string asin)
	{
		if (Find(asin) is not { } e)
			return (0, 0);
		var manifest = e.Target;
		// A whole-book file not uploaded yet is one file still to come.
		return (manifest.Chapters.Count(c => File.Exists(ChapterPath(e, c))), Math.Max(1, manifest.Chapters.Count));
	}

	/// <summary>How much is on the phone, 0 to 1: by bytes for a whole-book file, by chapters otherwise.</summary>
	public double Fraction(string asin)
	{
		if (Find(asin) is not { } e)
			return 0;
		var manifest = e.Target;
		if (manifest.IsSingleFile && manifest.Chapters is [var file] && file.Bytes > 0 && !File.Exists(ChapterPath(e, file)))
		{
			var partial = ChapterPath(e, file) + ".partial";
			return File.Exists(partial) ? Math.Clamp(new FileInfo(partial).Length / (double)file.Bytes, 0, 0.99) : 0;
		}
		var (have, total) = Progress(asin);
		return have / (double)total;
	}

	/// <summary>A whole-book file: played only once downloaded, like an Audible download.</summary>
	public bool IsSingleFile(string asin) => Find(asin)?.Manifest.IsSingleFile == true;

	private Entry? Find(string asin)
	{
		lock (locker)
			return Owns(asin) && books.TryGetValue(asin[ASIN_PREFIX.Length..], out var e) ? e : null;
	}

	private static string ChapterPath(Entry e, RemoteChapter c) => Path.Combine(e.Folder, string.Concat(c.File.Split(Path.GetInvalidFileNameChars())));

	private static Uri ChapterUrl(Entry e, RemoteChapter c) => new(new Uri(e.Source), Uri.EscapeDataString(c.File));

	/// <summary>Register the book at <paramref name="manifestUrl"/> (its book.json) and start downloading it. Returns what was added, without the address.</summary>
	public async Task<string> AddAsync(string manifestUrl, CancellationToken token = default)
	{
		if (!Uri.TryCreate(manifestUrl.Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http"))
			throw new ArgumentException("add-book needs the address of a book.json.");
		var json = await Http.GetStringAsync(url, token);
		var manifest = RemoteBookManifest.Parse(json);
		var folder = Path.Combine(root, string.Concat(manifest.Id.Split(Path.GetInvalidFileNameChars())));
		Directory.CreateDirectory(folder);
		File.WriteAllText(Path.Combine(folder, "book.json"), json);
		File.WriteAllText(Path.Combine(folder, "source.txt"), url.ToString());
		Entry entry;
		lock (locker)
		{
			var added = books.TryGetValue(manifest.Id, out var old) ? old.Added : DateTimeOffset.UtcNow;
			books[manifest.Id] = entry = new Entry(manifest, folder, url.ToString(), added) { ManifestRead = DateTimeOffset.UtcNow };
		}
		Added?.Invoke(ASIN_PREFIX + manifest.Id);
		Changed?.Invoke();
		Start(entry);
		File.WriteAllText(Path.Combine(folder, "download-all"), "");
		var (have, total) = Progress(ASIN_PREFIX + manifest.Id);
		return $"added {manifest.Title}: {total} chapters, {manifest.Seconds / 3600:0.0} h, {have} on the phone already; downloading the rest";
	}

	/// <summary>Start (or wake) every book's downloads: at launch, and when the app comes back.</summary>
	public void ResumeAll()
	{
		List<Entry> all;
		lock (locker)
			all = books.Values.ToList();
		foreach (var e in all)
			Start(e);
	}

	/// <summary>
	/// Read every book's listing again now (the app coming to the front, the refresh button), whatever
	/// <see cref="ManifestEvery"/> says but at most once a minute each, then start what it needs downloading.
	/// </summary>
	public async Task RefreshAllAsync()
	{
		List<Entry> all;
		lock (locker)
			all = books.Values.ToList();
		foreach (var e in all)
		{
			if (DateTimeOffset.UtcNow - e.ManifestRead >= RereadAtMostEvery)
				await RereadManifestAsync(e);
			// Asked for now: a file that was missing or failed is tried again at once, not after its wait.
			lock (e.Retry)
				e.Retry.Clear();
			Start(e);
		}
	}

	/// <summary>
	/// For the library row: "New version, 40%" while a new version comes down and the old one plays on,
	/// "Updated" once it is here, until the book is next opened. Null otherwise.
	/// </summary>
	public string? VersionText(string asin)
	{
		if (Find(asin) is not { Manifest.IsSingleFile: true } e || e.Target.Chapters is not [var file])
			return null;
		if (File.Exists(ChapterPath(e, file)))
			return File.Exists(Path.Combine(e.Folder, "updated")) ? "Updated" : null;
		var kept = e.PlayingFile;
		var oldHere = kept is not null && kept != file.File && !e.Manifest.Files.Values.Any(f => f.File == kept)
			&& File.Exists(ChapterPath(e, new RemoteChapter("", kept, 0, 0)));
		return oldHere ? $"New version, {Fraction(asin):P0}" : null;
	}

	private void Start(Entry e)
	{
		lock (locker)
		{
			if (e.Worker is { IsCompleted: false })
			{
				e.Wake.Release();
				return;
			}
			e.Worker = Task.Run(() => DownloadAllAsync(e));
		}
	}

	/// <summary>The voices to choose from in the player (first: the best of each chapter), and the one chosen.</summary>
	public (IReadOnlyList<VoiceChoice> Choices, string Chosen) Voices(string asin)
	{
		if (Find(asin) is not { } e)
			return ([], "");
		var recorded = e.Manifest.AvailableVoices().Select(v => new VoiceChoice(v.Id, v.Name, "Default", "recorded")).ToList();
		// A whole-book file: each file is a voice, and the one chosen is the one downloaded.
		if (e.Manifest.IsSingleFile)
			return (recorded, e.Voice ?? e.VoiceOf(e.Target) ?? "");
		var choices = new List<VoiceChoice> { new(BEST_VOICE, "Best so far", "Default", "recorded") };
		choices.AddRange(recorded);
		return (choices, e.Voice ?? BEST_VOICE);
	}

	public const string BEST_VOICE = "best";

	/// <summary>A voice in the list shown on Download and on the first Play: its id, name, length and size.</summary>
	public record VoiceOption(string Id, string Name, double Seconds, long Bytes);

	/// <summary>A whole-book file's voices, in the listed order; empty for a book in one voice (no list is shown).</summary>
	public IReadOnlyList<VoiceOption> VoiceOptions(string asin)
	{
		if (Find(asin) is not { Manifest.IsSingleFile: true } e || e.Manifest.Files.Count < 2)
			return [];
		return e.Manifest.Files.Select(f => new VoiceOption(f.Key, RemoteBookManifest.VoiceName(f.Key), f.Value.Seconds, f.Value.Bytes)).ToList();
	}

	/// <summary>The voice chosen, or else the one playing (the first listed).</summary>
	public string? ChosenVoice(string asin) => Find(asin) is { } e ? e.Voice ?? e.VoiceOf(e.Target) : null;

	/// <summary>Whether the voice list has been shown on Play and answered (a voice picked, or the list closed).</summary>
	public bool VoiceAsked(string asin) => Find(asin) is not { } e || File.Exists(Path.Combine(e.Folder, "voice-asked"));

	public void MarkVoiceAsked(string asin)
	{
		if (Find(asin) is { } e)
			File.WriteAllText(Path.Combine(e.Folder, "voice-asked"), "");
	}

	/// <summary>Choose a voice. The next open plays it, keeping the place by the fraction of the chapter.</summary>
	public void SetVoice(string asin, string voice)
	{
		if (Find(asin) is not { } e)
			return;
		e.Voice = voice == BEST_VOICE ? null : voice;
		e.Wanted = -1;
		// A file of the old voice half-way down: stopped, so the new one starts now (the part fetched stays for later).
		if (e.Downloading is { } busy && !e.Target.Chapters.Any(c => c.File == busy))
			e.DownloadCancel?.Cancel();
		// A whole-book file in a new voice downloads at once; the old voice plays until it is all here.
		if (e.Manifest.IsSingleFile)
			File.WriteAllText(Path.Combine(e.Folder, "download-all"), "");
		Changed?.Invoke();
		Start(e);
	}

	/// <summary>
	/// A place saved against the timeline the book last opened with, moved to the timeline it opens with now: the same
	/// chapter, the same fraction of it. Voices differ in length, and chapters recorded again do too.
	/// </summary>
	public TimeSpan MapPosition(string asin, TimeSpan saved)
	{
		if (Find(asin) is not { } e)
			return saved;
		var now = e.Playing.Starts();
		var path = Path.Combine(e.Folder, "timeline.json");
		double[]? before = null;
		try { before = File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), RemoteJsonContext.Default.DoubleArray) : null; }
		catch (JsonException) { }
		File.WriteAllText(path, JsonSerializer.Serialize(now, RemoteJsonContext.Default.DoubleArray));
		return before is null || before.Length != now.Length ? saved : TimeSpan.FromSeconds(MoveAcross(before, now, saved.TotalSeconds));
	}

	/// <summary>Seconds on one timeline (chapter starts, end last) to the same chapter and fraction on another.</summary>
	public static double MoveAcross(double[] from, double[] to, double seconds)
	{
		var chapter = Math.Clamp(Array.FindLastIndex(from, s => s <= seconds), 0, from.Length - 2);
		var fraction = Math.Clamp((seconds - from[chapter]) / Math.Max(0.001, from[chapter + 1] - from[chapter]), 0, 1);
		return to[chapter] + fraction * (to[chapter + 1] - to[chapter]);
	}

	/// <summary>Read book.m4b.json (or book.json) again now, so voices added since show in the menu.</summary>
	public async Task RefreshAsync(string asin)
	{
		if (Find(asin) is not { } e)
			return;
		await RereadManifestAsync(e);
		Start(e);
	}

	/// <summary>The chosen voice's name and how much of it is here, while it downloads and another plays. Null otherwise.</summary>
	public string? SwitchingText(string asin)
	{
		if (Find(asin) is not { } e || !e.Manifest.IsSingleFile || e.VoiceOf(e.Target) is not { } target || e.VoiceOf(e.Playing) is not { } playing || target == playing)
			return null;
		return $"{RemoteBookManifest.VoiceName(target)} is downloading ({Fraction(asin):P0}); {RemoteBookManifest.VoiceName(playing)} plays until it is all here.";
	}

	/// <summary>
	/// Before the player opens a whole-book file: if it is another voice than the saved place belongs to, move the place
	/// to the same chapter (by title, without its number) and the same fraction of it, since voices differ in length and
	/// in their chapters' times. Then the voice played before is deleted, once the new one has replaced it.
	/// </summary>
	public async Task PrepareOpenAsync(string asin, MobileSettings settings)
	{
		if (Find(asin) is { } opened && File.Exists(ChapterPath(opened, opened.Playing.Chapters.FirstOrDefault() ?? new RemoteChapter("", "-", 0, 0))))
			File.Delete(Path.Combine(opened.Folder, "updated"));
		if (Find(asin) is not { } e || !e.Manifest.IsSingleFile || e.VoiceOf(e.Playing) is not { } voice)
			return;
		var before = e.PlayingVoice;
		// The copy on the phone may be the old version, no longer listed: it plays on until the new one is here.
		if (!e.Manifest.Files.TryGetValue(voice, out var newFile) || e.Playing.Chapters is not [var playingFile] || playingFile.File != newFile.File)
			return;
		// The file the place belongs to. Another voice of the same version (still listed) reads the same text: the place
		// moves by chapter. A new version may be cut or rewritten: only its conversion guide can move the place; without
		// one the listener is told where they were and chooses where to carry on.
		var oldFile = e.PlayingFile ?? (before is not null && e.Manifest.Files.TryGetValue(before, out var listedBefore) ? listedBefore.File : null);
		var sameVersion = oldFile is not null && e.Manifest.Files.Values.Any(f => f.File == oldFile);
		if (before is not null && oldFile is not null && oldFile != newFile.File && !sameVersion && settings.GetPosition(asin) is { } earlier)
		{
			if (newFile.ConvertFrom.TryGetValue(oldFile, out var guide))
			{
				var converted = TimeSpan.FromSeconds(Math.Clamp(RemoteBookManifest.ConvertPlace(guide, earlier.TotalSeconds), 0, Math.Max(0, newFile.Seconds - 1)));
				Console.WriteLine($"Remote book {e.Manifest.Id}: new version {newFile.File}, place {earlier:hh\\:mm\\:ss} to {converted:hh\\:mm\\:ss} by its conversion guide");
				settings.SetPosition(asin, converted);
			}
			else
			{
				var oldChapters = await ChaptersBeforeAsync(e, before);
				File.WriteAllText(Path.Combine(e.Folder, "version-notice.txt"), VersionNotice(e, oldChapters, earlier, newFile));
				Console.WriteLine($"Remote book {e.Manifest.Id}: new version {newFile.File} with no conversion guide from {oldFile}; the listener chooses where to carry on (was {earlier:hh\\:mm\\:ss})");
				settings.SetPosition(asin, TimeSpan.Zero);
			}
		}
		else if (before is not null && before != voice && settings.GetPosition(asin) is { } saved)
		{
			var from = await ChaptersBeforeAsync(e, before);
			// The new voice's index comes first in its download: read the chapters from the phone once it is here.
			if (!File.Exists(ChapterPath(e, newFile)) && CachedChapters(e, newFile) is null)
			{
				Download(asin);
				await WaitForHeaderAsync(ChapterPath(e, newFile) + ".partial", newFile.Bytes, CancellationToken.None);
			}
			var to = await ChaptersOfAsync(e, newFile);
			TimeSpan moved;
			if (from.Count > 0 && to.Count > 0)
				moved = MoveByChapter(from, to, saved);
			else
			{
				// No chapter lists: the same fraction of the whole book, as near as can be had.
				var oldSeconds = e.Manifest.Files.TryGetValue(before, out var old) ? old.Seconds : from.Sum(c => c.Duration.TotalSeconds);
				moved = oldSeconds > 0 && newFile.Seconds > 0 ? TimeSpan.FromSeconds(saved.TotalSeconds * newFile.Seconds / oldSeconds) : saved;
			}
			Console.WriteLine($"Remote book {e.Manifest.Id}: {(before == voice ? $"new version of {voice} ({newFile.File})" : $"{before} to {voice}")}, place {saved:hh\\:mm\\:ss} to {moved:hh\\:mm\\:ss}{(from.Count > 0 && to.Count > 0 ? "" : " (by the whole book's length: no chapter list)")}");
			settings.SetPosition(asin, moved);
		}
		e.PlayingVoice = voice;
		e.PlayingFile = newFile.File;
		// The new voice has taken over: the files of the others go (the one being downloaded stays).
		Tidy(e, keepOtherVoices: false);
	}

	/// <summary>What the listener is told when a new version arrives with no conversion guide: where they were in the old one.</summary>
	private static string VersionNotice(Entry e, IReadOnlyList<Mpeg4Lib.Chapter> oldChapters, TimeSpan place, RemoteChapter newFile)
	{
		static string Hours(double s) => TimeSpan.FromSeconds(s) is var t && t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m"
			: t.TotalMinutes >= 1 ? $"{t.Minutes}m" : $"{t.Seconds}s";
		var oldLength = oldChapters.Count > 0 ? oldChapters[^1].EndOffset.TotalSeconds : 0;
		var length = oldLength > 0 ? $" ({Hours(oldLength)} before, {Hours(newFile.Seconds)} now)" : "";
		var where = $"{Hours(place.TotalSeconds)} in";
		if (oldChapters.LastOrDefault(c => c.StartOffset <= place) is { } chapter)
		{
			var through = chapter.Duration > TimeSpan.Zero ? Math.Clamp((place - chapter.StartOffset) / chapter.Duration, 0, 1) : 0;
			where = $"in “{chapter.Title}”, {through:P0} of the way through ({Hours(place.TotalSeconds)} into the book)";
		}
		return $"This is a new version of {e.Manifest.Title}{length}. In the old version you were {where}. It may have been cut or rewritten, so choose where to carry on.";
	}

	/// <summary>The note to show once, after a new version took over without a conversion guide; null if there is none.</summary>
	public string? TakeVersionNotice(string asin)
	{
		if (Find(asin) is not { } e || !File.Exists(Path.Combine(e.Folder, "version-notice.txt")))
			return null;
		var text = File.ReadAllText(Path.Combine(e.Folder, "version-notice.txt"));
		File.Delete(Path.Combine(e.Folder, "version-notice.txt"));
		return text;
	}

	/// <summary>
	/// The chapters of the voice played before: from the server's list if it is still there, else from its chapter list
	/// kept here (a voice taken off the server). Empty if neither.
	/// </summary>
	private async Task<IReadOnlyList<Mpeg4Lib.Chapter>> ChaptersBeforeAsync(Entry e, string voice)
	{
		try
		{
			// The file the place belongs to, from its chapter list kept here: exact even when a new version of the
			// same voice is now listed under another name.
			if (e.PlayingFile is { } placeFile && CachedChapters(e, new RemoteChapter("", placeFile, 0, 0)) is { Count: > 0 } kept)
				return kept;
			if (e.Manifest.Files.TryGetValue(voice, out var listed))
				return await ChaptersOfAsync(e, listed);
			// Its file name, if it was recorded; else the one kept chapter list that belongs to no file listed now.
			var listedFiles = e.Manifest.Files.Values.Select(f => Path.GetFileName(ChaptersFile(e, f))).ToHashSet();
			var saved = e.PlayingFile is { } file ? [ChaptersFile(e, new RemoteChapter("", file, 0, 0))]
				: Directory.GetFiles(e.Folder, "chapters-*.json").Where(f => !listedFiles.Contains(Path.GetFileName(f))).ToArray();
			if (saved is [var only] && File.Exists(only)
				&& JsonSerializer.Deserialize(File.ReadAllText(only), RemoteJsonContext.Default.ListSavedChapter) is { Count: > 0 } list)
				return LibraryCatalog.FromSaved(list) ?? [];
		}
		catch (Exception ex) when (ex is IOException or JsonException or HttpRequestException)
		{
			Console.WriteLine($"Remote book {e.Manifest.Id}: the chapters of {voice} could not be read: {Redact(e, ex.Message)}");
		}
		return [];
	}

	/// <summary>
	/// Delete what the book no longer needs, part-downloaded files too: a voice taken off the server, a recording replaced
	/// under a new name, an old cover. Kept: the book's own files, every chapter list (small, and they move the place
	/// between voices), the cover, the file the place belongs to, and the voices chosen and playing; the other listed
	/// voices too unless <paramref name="keepOtherVoices"/> is false (once a new voice has taken over).
	/// </summary>
	private static void Tidy(Entry e, bool keepOtherVoices)
	{
		var keep = new[] { e.Playing, e.Target }.SelectMany(m => m.Chapters).Select(c => Path.GetFileName(ChapterPath(e, c))).ToHashSet();
		if (keepOtherVoices)
			keep.UnionWith(e.Manifest.Chapters.SelectMany(c => c.Voices.Values.Prepend(c)).Concat(e.Manifest.Files.Values).Select(c => Path.GetFileName(ChapterPath(e, c))));
		if (e.PlayingFile is { } playing)
			keep.Add(Path.GetFileName(ChapterPath(e, new RemoteChapter("", playing, 0, 0))));
		if (CoverPath(e) is { } cover)
			keep.Add(Path.GetFileName(cover));
		keep.UnionWith(Metadata);
		foreach (var file in Directory.GetFiles(e.Folder))
		{
			var name = Path.GetFileName(file);
			var whole = name.EndsWith(".partial", StringComparison.Ordinal) ? name[..^".partial".Length] : name;
			if (keep.Contains(whole) || name.StartsWith("chapters-", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal)
				|| Metadata.Contains(whole))
				continue;
			try
			{
				File.Delete(file);
				Console.WriteLine($"Remote book {e.Manifest.Id}: removed {name}, no longer needed");
			}
			catch (IOException) { /* in use: next time */ }
		}
	}

	/// <summary>A whole-book file's chapters: saved beside it, else from the file on the phone, else from the server.</summary>
	private async Task<IReadOnlyList<Mpeg4Lib.Chapter>> ChaptersOfAsync(Entry e, RemoteChapter file)
	{
		var path = ChapterPath(e, file);
		if (File.Exists(path) && CachedChapters(e, file) is null)
		{
			var read = (IReadOnlyList<Mpeg4Lib.Chapter>?)ChaptersOfFile(e, file) ?? await AudioPlayer.AudioFileChapters.ReadAsync(path);
			if (read.Count > 0)
			{
				var info = new Mpeg4Lib.ChapterInfo(read[0].StartOffset);
				foreach (var c in read)
					info.AddChapter(c.Title, c.Duration);
				File.WriteAllText(ChaptersFile(e, file), JsonSerializer.Serialize(LibraryCatalog.ToSaved(info), RemoteJsonContext.Default.ListSavedChapter));
				return read;
			}
		}
		var url = ChapterUrl(e, file);
		return await ReadChaptersAsync(e, file, url, _ => Task.FromResult(url), CancellationToken.None);
	}

	/// <summary>
	/// The chapter list kept for a file, unless it is plainly wrong: one that covers under 90% of the file's length was
	/// read with the wrong clock by an older version of the app, and is read again.
	/// </summary>
	private static List<Mpeg4Lib.Chapter>? CachedChapters(Entry e, RemoteChapter file)
	{
		var saved = ChaptersFile(e, file);
		try
		{
			if (!File.Exists(saved) || JsonSerializer.Deserialize(File.ReadAllText(saved), RemoteJsonContext.Default.ListSavedChapter) is not { Count: > 0 } list)
				return null;
			var chapters = LibraryCatalog.FromSaved(list);
			if (chapters is null || file.Seconds > 0 && chapters.Sum(c => c.Duration.TotalSeconds) < 0.9 * file.Seconds)
				return null;
			return chapters;
		}
		catch (Exception ex) when (ex is IOException or JsonException)
		{
			return null;
		}
	}

	private static void SaveChapters(Entry e, RemoteChapter file, IReadOnlyList<Mpeg4Lib.Chapter> chapters)
	{
		var info = new Mpeg4Lib.ChapterInfo(chapters[0].StartOffset);
		foreach (var c in chapters)
			info.AddChapter(c.Title, c.Duration);
		File.WriteAllText(ChaptersFile(e, file), JsonSerializer.Serialize(LibraryCatalog.ToSaved(info), RemoteJsonContext.Default.ListSavedChapter));
	}

	/// <summary>A downloaded whole-book file's chapters from its Nero chapter box, kept for next time; null if it has none.</summary>
	private static List<Mpeg4Lib.Chapter>? ChaptersOfFile(Entry e, RemoteChapter file)
	{
		try
		{
			using var stream = new FileStream(ChapterPath(e, file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			if (Mp4Chapters.Read(stream) is not { Count: > 0 } chapters)
				return null;
			SaveChapters(e, file, chapters);
			return chapters;
		}
		catch (IOException)
		{
			return null;
		}
	}

	private static string ChaptersFile(Entry e, RemoteChapter file)
		=> Path.Combine(e.Folder, "chapters-" + Path.GetFileNameWithoutExtension(ChapterPath(e, file)) + ".json");

	/// <summary>A chapter's title without its number ("12. Phase lag", "Chapter 12: Phase lag" are "phase lag").</summary>
	public static string ChapterKey(string title)
		=> System.Text.RegularExpressions.Regex.Replace(title, @"^\s*(chapter\s*)?\d+\s*[.:)\-–—]?\s*", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim().ToLowerInvariant();

	/// <summary>A place in one recording moved to another: the same chapter by title (else by its place in the list), the same fraction of it.</summary>
	public static TimeSpan MoveByChapter(IReadOnlyList<Mpeg4Lib.Chapter> from, IReadOnlyList<Mpeg4Lib.Chapter> to, TimeSpan place)
	{
		var index = 0;
		for (var i = 0; i < from.Count; i++)
			if (from[i].StartOffset <= place)
				index = i;
		var chapter = from[index];
		var fraction = chapter.Duration > TimeSpan.Zero ? Math.Clamp((place - chapter.StartOffset) / chapter.Duration, 0, 1) : 0;
		var key = ChapterKey(chapter.Title);
		var target = to.FirstOrDefault(c => ChapterKey(c.Title) == key)
			?? to[Math.Clamp((int)Math.Round(index * (to.Count - 1) / (double)Math.Max(1, from.Count - 1)), 0, to.Count - 1)];
		return target.StartOffset + target.Duration * fraction;
	}

	/// <summary>The voice id of the whole-book file playing ("bm_george"), for notes on the book.</summary>
	public string? PlayingVoice(string asin) => Find(asin) is { } e ? e.VoiceOf(e.Playing) : null;

	/// <summary>Where the whole-book file being played is, to tell when another voice has taken over.</summary>
	public string? PlayingPath(string asin)
		=> Find(asin) is { } e && e.Playing is { IsSingleFile: true, Chapters: [var f] } ? ChapterPath(e, f) : null;

	/// <summary>
	/// Fetch the book's companion PDF and marks if book.m4b.json names them (companion.pdf, companion-marks.json beside
	/// the book): the PDF once per file name, the marks every time, as they get corrected. Failures are logged; the book
	/// plays without.
	/// </summary>
	public async Task FetchCompanionAsync(string asin)
	{
		if (Find(asin) is { } e)
			await FetchCompanionAsync(e);
	}

	private async Task<bool> FetchCompanionAsync(Entry e)
	{
		if (e.Manifest.Companion is not { } companion)
			return true;
		await e.CompanionLock.WaitAsync();
		try
		{
			var pdf = Path.Combine(e.Folder, "companion.pdf");
			var source = Path.Combine(e.Folder, "companion-source.txt");
			var marksPartial = Path.Combine(e.Folder, "companion-marks.json.partial");
			// Fetched fresh every time (the phone's web cache could otherwise hand back the old marks under the same name).
			File.WriteAllText(marksPartial, await GetFreshAsync(new Uri(new Uri(e.Source), companion.Marks)));
			BookMarks.Parse(File.ReadAllText(marksPartial));    // a broken file never replaces a good one
			if (!File.Exists(pdf) || !File.Exists(source) || File.ReadAllText(source) != companion.Pdf)
			{
				var pdfPartial = pdf + ".partial";
				File.Delete(pdfPartial);
				await BookDownloader.DownloadFileAsync(new Uri(new Uri(e.Source), companion.Pdf).ToString(), pdfPartial, _ => { }, CancellationToken.None, USER_AGENT);
				File.Move(pdfPartial, pdf, overwrite: true);
				File.WriteAllText(source, companion.Pdf);
			}
			File.Move(marksPartial, Path.Combine(e.Folder, "companion-marks.json"), overwrite: true);
			return true;
		}
		catch (Exception ex)
		{
			// Tried again by itself with the downloads (FetchExtrasAsync); the book plays without it meanwhile.
			Console.WriteLine($"Remote book {e.Manifest.Id}: companion not fetched yet: {Redact(e, ex.Message)}");
			return false;
		}
		finally
		{
			e.CompanionLock.Release();
		}
	}

	/// <summary>
	/// The companion PDF and its marks for the voice playing, placed on <paramref name="chapters"/> (the file's own):
	/// the voice's exact times if the marks file has them, else each figure at its fraction through the chapter of the
	/// same title. Null if the book has no companion on the phone.
	/// </summary>
	public (string PdfPath, IReadOnlyList<CompanionMark> Marks)? CompanionFor(string asin, IReadOnlyList<Mpeg4Lib.Chapter> chapters)
	{
		if (Find(asin) is not { } e)
			return null;
		var pdf = Path.Combine(e.Folder, "companion.pdf");
		var marksFile = Path.Combine(e.Folder, "companion-marks.json");
		if (!File.Exists(pdf) || !File.Exists(marksFile))
			return null;
		try
		{
			var marks = BookMarks.Parse(File.ReadAllText(marksFile));
			return (pdf, marks.Place(e.VoiceOf(e.Playing), chapters));
		}
		catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
		{
			Console.WriteLine($"Remote book {e.Manifest.Id}: companion marks could not be read: {ex.Message}");
			return null;
		}
	}

	/// <summary>The page counter for the voice playing, or null if the companion's marks have no pages for it.</summary>
	public PageCounter? PageCounterFor(string asin, double bookSeconds)
	{
		if (Find(asin) is not { } e || !File.Exists(Path.Combine(e.Folder, "companion-marks.json")))
			return null;
		try
		{
			return BookMarks.Parse(File.ReadAllText(Path.Combine(e.Folder, "companion-marks.json"))).Counter(e.VoiceOf(e.Playing), bookSeconds);
		}
		catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
		{
			return null;
		}
	}

	/// <summary>Whether all of the book is to be on the phone (downloaded or downloading), as a row's download state.</summary>
	public bool IsDownloading(string asin) => Find(asin)?.DownloadAll == true;

	/// <summary>The Download button: fetch every chapter, one after another.</summary>
	public void Download(string asin)
	{
		if (Find(asin) is not { } e)
			return;
		File.WriteAllText(Path.Combine(e.Folder, "download-all"), "");
		Changed?.Invoke();
		Start(e);
	}

	/// <summary>Cancel the download: chapters already here stay; only the ones played are fetched from now on.</summary>
	public void CancelDownload(string asin)
	{
		if (Find(asin) is not { } e)
			return;
		File.Delete(Path.Combine(e.Folder, "download-all"));
		Changed?.Invoke();
	}

	/// <summary>Free the space: the chapter files go; the book stays in My Books, played from the cloud.</summary>
	public void RemoveDownload(string asin)
	{
		if (Find(asin) is not { } e)
			return;
		File.Delete(Path.Combine(e.Folder, "download-all"));
		foreach (var file in Directory.GetFiles(e.Folder).Where(f => !Metadata.Contains(Path.GetFileName(f))))
			try { File.Delete(file); }
			catch (IOException) { /* playing: stays until next time */ }
		Changed?.Invoke();
	}

	/// <summary>The player has reached (or jumped to) a chapter that is not here: fetch it next.</summary>
	public void Want(string asin, int chapter)
	{
		if (Find(asin) is not { } e)
			return;
		// The player asks on every read while it waits: act on a new wish, or again only after a while.
		if (e.Wanted == chapter && DateTime.UtcNow - e.WantedAt < TimeSpan.FromSeconds(20))
			return;
		e.Wanted = chapter;
		e.WantedAt = DateTime.UtcNow;
		if (e.Playing.Chapters.Count > 0)
			lock (e.Retry)
				e.Retry.Remove(e.Playing.Chapters[Math.Clamp(chapter, 0, e.Playing.Chapters.Count - 1)].File);
		Start(e);
	}

	/// <summary>
	/// How long to wait after a file failed: a 404 is a file still being uploaded, tried every 2 minutes; a dropped or
	/// stalled connection is tried again soon, then less often (15 s, 30 s, 1 min, 2 min). The download resumes where it stopped.
	/// </summary>
	internal static TimeSpan RetryDelay(Exception ex, int failures)
		=> ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } || ex is InvalidDataException
			? RetryAfter
			: TimeSpan.FromSeconds(Math.Min(RetryAfter.TotalSeconds, 15 * Math.Pow(2, Math.Max(0, failures - 1))));

	private async Task DownloadAllAsync(Entry e)
	{
		using var backgroundWork = FileTransfer.BeginBackgroundWork($"Download remote book {e.Manifest.Id}");
		while (true)
		{
			if (DateTimeOffset.UtcNow - e.ManifestRead > ManifestEvery)
				await RereadManifestAsync(e);
			// The cover and the companion first: small, and the row and the player show them.
			if (!e.ExtrasDone && DateTimeOffset.UtcNow >= e.ExtrasRetryAt)
				await FetchExtrasAsync(e);
			var manifest = e.Target;
			var next = NextToFetch(e, manifest);
			if (next is null)
			{
				// Everything here, or the rest failing for now: wait for a retry, a wish from the player, or a new book.json.
				var allHere = manifest.Chapters.Count > 0 && manifest.Chapters.All(c => File.Exists(ChapterPath(e, c)));
				if (allHere)
					Tidy(e, keepOtherVoices: true);
				if ((allHere || !e.DownloadAll && e.Wanted < 0) && e.ExtrasDone)
					return;
				await e.Wake.WaitAsync(NextRetry(e));
				if (!allHere && !e.Retry.Values.Any(r => r.RetryAt > DateTimeOffset.UtcNow.AddSeconds(1)))
					await RereadManifestAsync(e);
				continue;
			}
			var (index, chapter) = next.Value;
			var path = ChapterPath(e, chapter);
			var partial = path + ".partial";
			using var cancel = new CancellationTokenSource();
			e.DownloadCancel = cancel;
			e.Downloading = chapter.File;
			try
			{
				await BookDownloader.DownloadFileAsync(ChapterUrl(e, chapter).ToString(), partial, _ => { }, cancel.Token, USER_AGENT);
				var length = new FileInfo(partial).Length;
				if (chapter.Bytes > 0 && length != chapter.Bytes)
				{
					File.Delete(partial);
					throw new InvalidDataException($"got {length} bytes, book.json says {chapter.Bytes}");
				}
				File.Move(partial, path, overwrite: true);
				Console.WriteLine($"Remote book {e.Manifest.Id}: {chapter.File} complete, {length / 1e6:0} MB");
				// A new version of a whole-book file, the old one on the phone: the row says "Updated" until it is opened.
				if (manifest.IsSingleFile && e.PlayingFile is { } kept && kept != chapter.File && !e.Manifest.Files.Values.Any(f => f.File == kept))
					File.WriteAllText(Path.Combine(e.Folder, "updated"), "");
				lock (e.Retry)
					e.Retry.Remove(chapter.File);
				if (e.Wanted == index)
					e.Wanted = -1;
				Changed?.Invoke();
			}
			catch (Exception ex) when (cancel.IsCancellationRequested)
			{
				Console.WriteLine($"Remote book {e.Manifest.Id}, {chapter.File}: stopped for another voice ({Redact(e, ex.Message)})");
			}
			catch (Exception ex)
			{
				// Not uploaded yet (404), recorded again under a new name, or no signal: later, by itself.
				int failures;
				lock (e.Retry)
				{
					failures = (e.Retry.TryGetValue(chapter.File, out var r) ? r.Failures : 0) + 1;
					e.Retry[chapter.File] = (DateTimeOffset.UtcNow + RetryDelay(ex, failures), failures);
				}
				var have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
				Console.WriteLine($"Remote book {e.Manifest.Id}, {chapter.File}: {Redact(e, ex.Message)} ({have / 1e6:0} of {chapter.Bytes / 1e6:0} MB here, try {failures}; again in {RetryDelay(ex, failures).TotalSeconds:0} s)");
				if (e.Wanted == index)
					e.Wanted = -1;
			}
			finally
			{
				e.Downloading = null;
				e.DownloadCancel = null;
			}
		}
	}

	/// <summary>Until the soonest retry, at least 5 s, at most <see cref="RetryAfter"/>.</summary>
	private static TimeSpan NextRetry(Entry e)
	{
		var now = DateTimeOffset.UtcNow;
		var soonest = now + RetryAfter;
		lock (e.Retry)
			foreach (var (at, _) in e.Retry.Values)
				if (at < soonest)
					soonest = at;
		if (!e.ExtrasDone && e.ExtrasRetryAt < soonest)
			soonest = e.ExtrasRetryAt;
		return TimeSpan.FromSeconds(Math.Clamp((soonest - now).TotalSeconds, 5, RetryAfter.TotalSeconds));
	}

	/// <summary>The cover and the companion, tried again by themselves (30 s, then less often) until they are here.</summary>
	private async Task FetchExtrasAsync(Entry e)
	{
		var ok = await FetchCoverAsync(e) & await FetchCompanionAsync(e);
		e.ExtrasDone = ok;
		e.ExtrasFailures = ok ? 0 : e.ExtrasFailures + 1;
		e.ExtrasRetryAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(Math.Min(RetryAfter.TotalSeconds, 30 * Math.Pow(2, e.ExtrasFailures - 1)));
	}

	/// <summary>The cover named in book.m4b.json, kept under its own name, so a new name is a new picture.</summary>
	private async Task<bool> FetchCoverAsync(Entry e)
	{
		if (CoverPath(e) is not { } path || File.Exists(path))
			return true;
		try
		{
			await BookDownloader.DownloadFileAsync(new Uri(new Uri(e.Source), Uri.EscapeDataString(e.Manifest.Cover!)).ToString(), path + ".partial", _ => { }, CancellationToken.None, USER_AGENT);
			File.Move(path + ".partial", path, overwrite: true);
			Console.WriteLine($"Remote book {e.Manifest.Id}: cover {e.Manifest.Cover} fetched, {new FileInfo(path).Length / 1024} KB");
			Changed?.Invoke();
			return true;
		}
		catch (Exception ex)
		{
			Console.WriteLine($"Remote book {e.Manifest.Id}: cover not fetched yet: {Redact(e, ex.Message)}");
			return false;
		}
	}

	/// <summary>The chapter the player wants, else the first missing one in order, skipping those waiting to be tried again.</summary>
	private static (int, RemoteChapter)? NextToFetch(Entry e, RemoteBookManifest manifest)
	{
		bool Ready(int i)
		{
			var c = manifest.Chapters[i];
			if (File.Exists(ChapterPath(e, c)))
				return false;
			lock (e.Retry)
				return !e.Retry.TryGetValue(c.File, out var r) || DateTimeOffset.UtcNow >= r.RetryAt;
		}
		var wanted = e.Wanted;
		if (wanted >= 0 && wanted < manifest.Chapters.Count && Ready(wanted))
			return (wanted, manifest.Chapters[wanted]);
		// Streaming, as a cloud book not downloaded: only what is being played (the source asks for the next one too).
		if (!e.DownloadAll)
			return null;
		// From the wanted chapter on first (the listener is there), then from the start.
		var from = Math.Max(0, wanted);
		foreach (var i in Enumerable.Range(from, manifest.Chapters.Count - from).Concat(Enumerable.Range(0, from)))
			if (Ready(i))
				return (i, manifest.Chapters[i]);
		return null;
	}

	private async Task RereadManifestAsync(Entry e)
	{
		try
		{
			var json = await GetFreshAsync(new Uri(e.Source));
			var manifest = RemoteBookManifest.Parse(json);
			if (manifest.Id != e.Manifest.Id)
				throw new InvalidDataException("book.json now has another id");
			File.WriteAllText(Path.Combine(e.Folder, "book.json"), json);
			static IEnumerable<string> Names(RemoteBookManifest m) => m.Chapters.SelectMany(c => c.Voices.Values.Prepend(c)).Concat(m.Files.Values)
				.Select(c => c.File).Append(m.Cover ?? "").Append(m.Companion?.Pdf ?? "").Append(m.Companion?.Marks ?? "")
				.Append(m.Title).Append(m.Author ?? "").Append(m.Narrator ?? "");
			var changed = !Names(manifest).SequenceEqual(Names(e.Manifest));
			var extrasChanged = manifest.Cover != e.Manifest.Cover || manifest.Companion != e.Manifest.Companion;
			var before = Names(e.Manifest).ToHashSet();
			e.Manifest = manifest;
			if (extrasChanged)
				(e.ExtrasDone, e.ExtrasFailures, e.ExtrasRetryAt) = (false, 0, DateTimeOffset.MinValue);
			if (changed)
			{
				var added = manifest.Chapters.Concat(manifest.Files.Values).Select(c => c.File).Where(f => !before.Contains(f)).Distinct().ToList();
				Console.WriteLine($"Remote book {manifest.Id}: listing changed{(added.Count > 0 ? $", new files {string.Join(", ", added)}" : "")}");
				// A book with something already on the phone takes its new version down at once, as an Audible download does.
				if (!e.DownloadAll && Directory.EnumerateFiles(e.Folder).Select(Path.GetFileName).Any(n => n is not null && before.Contains(n)
						&& n != manifest.Cover && n != manifest.Companion?.Pdf && n != manifest.Companion?.Marks))
					File.WriteAllText(Path.Combine(e.Folder, "download-all"), "");
				Tidy(e, keepOtherVoices: true);
				Changed?.Invoke();
			}
		}
		catch (Exception ex)
		{
			Console.WriteLine($"Remote book {e.Manifest.Id}: book.json could not be read again: {Redact(e, ex.Message)}");
		}
		e.ManifestRead = DateTimeOffset.UtcNow;
	}

	/// <summary>A small file from the server, never from a cache: book.m4b.json and the marks change under the same name.</summary>
	private static async Task<string> GetFreshAsync(Uri url)
	{
		using var request = new HttpRequestMessage(HttpMethod.Get, url);
		request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
		request.Headers.UserAgent.ParseAdd(USER_AGENT);
		using var response = await Http.SendAsync(request);
		response.EnsureSuccessStatusCode();
		return await response.Content.ReadAsStringAsync();
	}

	/// <summary>An error's text with the book's address taken out: it may hold a secret, and logs go to the server.</summary>
	private static string Redact(Entry e, string text)
	{
		var folder = new Uri(new Uri(e.Source), ".").ToString();
		return text.Replace(e.Source, "BASE/book.json").Replace(folder, "BASE/").Replace(new Uri(e.Source).Host, "HOST");
	}

	/// <summary>The book for the player: its chapters on one timeline, played from the files as they arrive.</summary>
	public LocalBook? ToLocalBook(string asin)
	{
		if (Find(asin) is not { } e)
			return null;
		var manifest = Shown(e);
		if (manifest.IsSingleFile)
		{
			// An ordinary downloaded audiobook file: the player reads its chapter marks itself.
			if (manifest.Chapters is not [var file] || !File.Exists(ChapterPath(e, file)))
				return null;
			return new LocalBook(asin, ChapterPath(e, file), manifest.Title, manifest.Author, manifest.Narrator, TimeSpan.FromSeconds(manifest.Seconds), CoverBytes(e),
				CachedChapters(e, file) ?? ChaptersOfFile(e, file));
		}
		var info = new Mpeg4Lib.ChapterInfo();
		foreach (var c in manifest.Chapters)
			info.AddChapter(c.Title, TimeSpan.FromSeconds(c.Seconds));
		return new LocalBook(asin, Path.Combine(e.Folder, "book.json"), manifest.Title, manifest.Author, manifest.Narrator,
			TimeSpan.FromSeconds(manifest.Seconds), CoverBytes(e), info.Chapters.ToList(),
			() => new ChapteredFileSource(manifest, c => ChapterPath(e, c), i => Want(asin, i)));
	}

	/// <summary>
	/// A whole-book file not all on the phone yet, played from the server as it is heard: Audible's streaming
	/// (<see cref="HttpRangeStream"/>, reading what the download already has from the phone), with no decryption, since
	/// the file is plain AAC. The download goes on meanwhile; once it is done the player moves to the file.
	/// </summary>
	public async Task<LocalBook?> ToStreamedBookAsync(string asin, CancellationToken token)
	{
		if (Find(asin) is not { } e || Shown(e) is not { IsSingleFile: true, Chapters: [var file] } manifest)
			return null;
		var url = ChapterUrl(e, file);
		Task<Uri> Renew(CancellationToken _) => Task.FromResult(url);
		var partial = ChapterPath(e, file) + ".partial";
		// The file's header (its index, 6 MB for 20 hours) comes first in the download, fetched in one request: wait for
		// it on the phone rather than reading it over the network a block at a time, which took minutes.
		Download(asin);
		await WaitForHeaderAsync(partial, file.Bytes, token);
		var http = file.Bytes > 0 ? HttpRangeStream.OpenLocal(partial, file.Bytes, url, USER_AGENT, Renew) : null;
		if (http is null)
		{
			http = await HttpRangeStream.OpenAsync(url, USER_AGENT, Renew, token);
			http.UseLocalFile(partial);
		}
		var chapters = await ReadChaptersAsync(e, file, url, Renew, token);
		if (chapters.Count == 0)
		{
			var whole = new Mpeg4Lib.ChapterInfo();
			whole.AddChapter(manifest.Title, TimeSpan.FromSeconds(manifest.Seconds));
			chapters = whole.Chapters.ToList();
		}
		// Only the header while opening; then read ahead as it plays.
		http.ReadAheadEnabled = false;
		var opened = false;
		return new LocalBook(asin, ChapterPath(e, file), manifest.Title, manifest.Author, manifest.Narrator, TimeSpan.FromSeconds(manifest.Seconds), CoverBytes(e), chapters,
			OpenSource: () =>
			{
				if (opened)
					throw new InvalidOperationException("This stream has already been opened.");
				opened = true;
				http.ReadAheadEnabled = true;
				var source = AudioBackend.OpenStream(http);
				http.ReadWait = HttpRangeStream.PlayingReadWait;
				return source;
			})
		{ IsStreamed = true };
	}

	/// <summary>
	/// Until the download in progress at <paramref name="partial"/> holds everything before the audio (the MPEG-4 boxes
	/// before mdat), at most a minute: after that the stream reads the rest over the network.
	/// </summary>
	private static async Task WaitForHeaderAsync(string partial, long length, CancellationToken token)
	{
		var until = DateTime.UtcNow + TimeSpan.FromMinutes(1);
		while (DateTime.UtcNow < until)
		{
			var have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
			if (have >= length && length > 0)
				return;
			if (HeaderEnd(partial, have) is { } end && have >= end)
				return;
			await Task.Delay(250, token);
		}
	}

	/// <summary>Where the audio starts (the end of the box before mdat, plus its header), from the top-level box sizes; null until known.</summary>
	internal static long? HeaderEnd(string path, long have)
	{
		try
		{
			using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			Span<byte> box = stackalloc byte[16];
			long at = 0;
			while (at + 16 <= have)
			{
				file.Position = at;
				file.ReadExactly(box);
				long size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(box);
				var type = System.Text.Encoding.ASCII.GetString(box.Slice(4, 4));
				if (size == 1)
					size = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(box.Slice(8, 8));
				if (type == "mdat")
					return at + 16;
				if (size < 8)
					return null;
				at += size;
			}
		}
		catch (IOException) { }
		return null;
	}

	/// <summary>The chapter marks of a whole-book file, read from the server once and kept beside it (chapters-FILE.json).</summary>
	private static async Task<List<Mpeg4Lib.Chapter>> ReadChaptersAsync(Entry e, RemoteChapter file, Uri url, Func<CancellationToken, Task<Uri>> renew, CancellationToken token)
	{
		var saved = ChaptersFile(e, file);
		if (CachedChapters(e, file) is { } cached)
			return cached;
		try
		{
			var partial = ChapterPath(e, file) + ".partial";
			using var http = (file.Bytes > 0 ? HttpRangeStream.OpenLocal(partial, file.Bytes, url, USER_AGENT, renew) : null)
				?? await HttpRangeStream.OpenAsync(url, USER_AGENT, renew, token);
			http.UseLocalFile(partial);
			// The file's Nero chapter box first (exact times); the general reader if it has none.
			var own = await Task.Run(() => Mp4Chapters.Read(http), token).WaitAsync(TimeSpan.FromSeconds(30), token);
			if (own is { Count: > 0 })
			{
				SaveChapters(e, file, own);
				return own;
			}
			var read = Task.Run(async () =>
			{
				using var mp4 = new AAXClean.Mp4File(http, http.Length);
				return await mp4.GetChapterInfoAsync();
			}, token);
			var info = await read.WaitAsync(TimeSpan.FromSeconds(30), token);
			if (info is null || !info.Chapters.Any())
				return [];
			File.WriteAllText(saved, JsonSerializer.Serialize(LibraryCatalog.ToSaved(info), RemoteJsonContext.Default.ListSavedChapter));
			return info.Chapters.ToList();
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			Console.WriteLine($"Chapters of {e.Manifest.Id} could not be read from the server: {Redact(e, ex.Message)}");
			return [];
		}
	}

	public void Delete(string asin)
	{
		if (Find(asin) is not { } e)
			return;
		lock (locker)
			books.Remove(e.Manifest.Id);
		try { Directory.Delete(e.Folder, recursive: true); }
		catch (IOException) { }
		Changed?.Invoke();
	}
}

/// <summary>
/// A book's chapter files played as one timeline. A chapter not downloaded yet is asked for and waited on (silence, not
/// the end); the timeline follows book.json's lengths, so each chapter starts where the book's chapter list says, even if
/// its file runs a little longer or shorter.
/// </summary>
public sealed class ChapteredFileSource : AudioPlayer.ILiveSource
{
	/// <summary>The longest opening waits for the first chapter to arrive before giving up.</summary>
	private static readonly TimeSpan OpenWait = TimeSpan.FromSeconds(90);

	private readonly RemoteBookManifest manifest;
	private readonly Func<RemoteChapter, string> pathOf;
	private readonly Action<int> want;
	private readonly double[] starts;

	private AudioPlayer.IPcmSource? current;
	private int chapter;
	/// <summary>Where the current chapter is to start once it is here (seconds into it), when it is still on its way.</summary>
	private double pendingOffset;
	/// <summary>Frames handed out since the last seek, and where on the timeline each chapter's first frame of them is.</summary>
	private long frames;
	private readonly List<(long Frame, double Time)> segments = [];

	public int SampleRate { get; }
	public int Channels { get; }
	public TimeSpan Duration => TimeSpan.FromSeconds(manifest.Seconds);
	public bool IsWaiting { get; private set; }

	public ChapteredFileSource(RemoteBookManifest manifest, Func<RemoteChapter, string> pathOf, Action<int> want)
	{
		this.manifest = manifest;
		this.pathOf = pathOf;
		this.want = want;
		starts = manifest.Starts();
		// The format comes from the first chapter on the phone; with none yet, from chapter 1 once it arrives.
		var probe = Enumerable.Range(0, manifest.Chapters.Count).FirstOrDefault(i => File.Exists(pathOf(manifest.Chapters[i])), -1);
		if (probe < 0)
		{
			want(0);
			var until = DateTime.UtcNow + OpenWait;
			while (!File.Exists(pathOf(manifest.Chapters[0])))
			{
				if (DateTime.UtcNow > until)
					throw new TimeoutException("The first chapter has not arrived yet. Try again in a minute.");
				Thread.Sleep(250);
			}
			probe = 0;
		}
		using (var first = AudioBackend.OpenSource(pathOf(manifest.Chapters[probe])))
		{
			SampleRate = first.SampleRate;
			Channels = first.Channels;
		}
		Seek(TimeSpan.Zero);
	}

	public long Seek(TimeSpan position)
	{
		var seconds = Math.Clamp(position.TotalSeconds, 0, manifest.Seconds);
		var index = Math.Max(0, Array.FindLastIndex(starts, s => s <= seconds));
		index = Math.Min(index, manifest.Chapters.Count - 1);
		current?.Dispose();
		current = null;
		chapter = index;
		pendingOffset = seconds - starts[index];
		frames = 0;
		segments.Clear();
		segments.Add((0, seconds));
		TryOpen();
		return 0;
	}

	/// <summary>Open the current chapter if it is here, at the place wanted; otherwise ask for it.</summary>
	private bool TryOpen()
	{
		var path = pathOf(manifest.Chapters[chapter]);
		if (!File.Exists(path))
		{
			want(chapter);
			return false;
		}
		try
		{
			current = AudioBackend.OpenSource(path);
		}
		catch (Exception ex)
		{
			Console.WriteLine($"Chapter {chapter + 1} could not be opened: {ex.Message}");
			want(chapter);
			return false;
		}
		if (pendingOffset > 0.05)
			current.Seek(TimeSpan.FromSeconds(pendingOffset));
		pendingOffset = 0;
		// Have the next one fetched while this one plays.
		if (chapter + 1 < manifest.Chapters.Count && !File.Exists(pathOf(manifest.Chapters[chapter + 1])))
			want(chapter + 1);
		return true;
	}

	public int Read(Span<float> samples)
	{
		while (true)
		{
			if (current is null && !TryOpen())
			{
				IsWaiting = true;
				return 0;
			}
			IsWaiting = false;
			var read = current!.Read(samples);
			if (read > 0)
			{
				frames += read / Channels;
				return read;
			}
			// This chapter is done: on to the next, which starts where book.json says.
			current.Dispose();
			current = null;
			if (chapter + 1 >= manifest.Chapters.Count)
				return 0;
			chapter++;
			pendingOffset = 0;
			segments.Add((frames, starts[chapter]));
		}
	}

	public TimeSpan TimeAt(long frame)
	{
		var segment = segments[0];
		for (var i = segments.Count - 1; i >= 0; i--)
			if (segments[i].Frame <= frame)
			{
				segment = segments[i];
				break;
			}
		var seconds = segment.Time + (frame - segment.Frame) / (double)SampleRate;
		return TimeSpan.FromSeconds(Math.Min(seconds, manifest.Seconds));
	}

	public void Dispose()
	{
		current?.Dispose();
		current = null;
	}
}

[System.Text.Json.Serialization.JsonSerializable(typeof(double[]))]
[System.Text.Json.Serialization.JsonSerializable(typeof(List<SavedChapter>))]
internal partial class RemoteJsonContext : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>
/// A My Books book's companion marks: <c>{"pages":400,"chapters":[{"title","figures":[{"page","at","title"}]}],
/// "voices":{"bm_george":[[seconds,page],…]}}</c>. "at" is the fraction through the chapter of that title; a voice's own
/// list, when there is one, gives the exact seconds in its whole file.
/// </summary>
public sealed class BookMarks
{
	private readonly List<(string Key, List<(int Page, double At, string? Title)> Figures)> chapters = [];
	private readonly Dictionary<string, List<(double Seconds, int Page)>> voices = new();
	private readonly Dictionary<int, string> pageTitles = new();
	private readonly Dictionary<string, List<(double Seconds, int Page, double Top, double Bottom)>> lines = new();

	/// <summary>"pages": the PDF's pages; "front": pages before printed page 1; "printed": the numbered pages.</summary>
	public int? Pages { get; private set; }
	public int Front { get; private set; }
	public int? Printed { get; private set; }

	/// <summary>The page counter for a voice, or null if the marks have no pages for it.</summary>
	public PageCounter? Counter(string? voice, double endSeconds)
	{
		var counter = new PageCounter(voice is not null && lines.TryGetValue(voice, out var l) ? l : null,
			voice is not null && voices.TryGetValue(voice, out var v) ? v : null, endSeconds, Front, Printed ?? (Pages is { } p ? p - Front : null));
		return counter.IsEmpty ? null : counter;
	}

	public static BookMarks Parse(string json)
	{
		using var document = JsonDocument.Parse(json);
		var root = document.RootElement;
		if (root.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("The marks file is not a JSON object.");
		var marks = new BookMarks();
		static int? Int(JsonElement root, string name) => root.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : null;
		marks.Pages = Int(root, "pages");
		marks.Front = Int(root, "front") ?? 0;
		marks.Printed = Int(root, "printed");
		if (root.TryGetProperty("lines", out var ls) && ls.ValueKind == JsonValueKind.Object)
			foreach (var v in ls.EnumerateObject())
			{
				if (v.Value.ValueKind != JsonValueKind.Array)
					continue;
				var list = new List<(double, int, double, double)>();
				foreach (var e in v.Value.EnumerateArray())
					if (e.ValueKind == JsonValueKind.Array && e.GetArrayLength() >= 4 && e[0].ValueKind == JsonValueKind.Number && e[1].TryGetInt32(out var page) && page >= 1
						&& e[2].ValueKind == JsonValueKind.Number && e[3].ValueKind == JsonValueKind.Number)
					{
						var top = Math.Clamp(e[2].GetDouble(), 0, 1);
						list.Add((e[0].GetDouble(), page, top, Math.Clamp(e[3].GetDouble(), top, 1)));
					}
				marks.lines[v.Name] = list.OrderBy(x => x.Item1).ToList();
			}
		if (root.TryGetProperty("chapters", out var cs) && cs.ValueKind == JsonValueKind.Array)
			foreach (var c in cs.EnumerateArray())
			{
				if (c.ValueKind != JsonValueKind.Object || !c.TryGetProperty("title", out var t) || t.GetString() is not { } title)
					continue;
				var figures = new List<(int, double, string?)>();
				if (c.TryGetProperty("figures", out var fs) && fs.ValueKind == JsonValueKind.Array)
					foreach (var f in fs.EnumerateArray())
						if (f.ValueKind == JsonValueKind.Object && f.TryGetProperty("page", out var p) && p.TryGetInt32(out var page) && page >= 1)
						{
							var at = f.TryGetProperty("at", out var a) && a.ValueKind == JsonValueKind.Number ? Math.Clamp(a.GetDouble(), 0, 1) : 0;
							var name = f.TryGetProperty("title", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
							figures.Add((page, at, name));
							if (name is not null)
								marks.pageTitles.TryAdd(page, name);
						}
				marks.chapters.Add((RemoteBooks.ChapterKey(title), figures));
			}
		if (root.TryGetProperty("voices", out var vs) && vs.ValueKind == JsonValueKind.Object)
			foreach (var v in vs.EnumerateObject())
			{
				if (v.Value.ValueKind != JsonValueKind.Array)
					continue;
				var list = new List<(double, int)>();
				foreach (var pair in v.Value.EnumerateArray())
					if (pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() >= 2 && pair[0].ValueKind == JsonValueKind.Number && pair[1].TryGetInt32(out var page) && page >= 1)
						list.Add((pair[0].GetDouble(), page));
				marks.voices[v.Name] = list.OrderBy(x => x.Item1).ToList();
			}
		return marks;
	}

	/// <summary>The marks in time order for a voice, on its file's chapters.</summary>
	public IReadOnlyList<CompanionMark> Place(string? voice, IReadOnlyList<Mpeg4Lib.Chapter> fileChapters)
	{
		// Lines: the viewer turns the page when the first line of the next page is reached.
		if (voice is not null && lines.TryGetValue(voice, out var read) && read.Count > 0)
			return new PageCounter(read, null, 0, Front, null).PageTurns();
		if (voice is not null && voices.TryGetValue(voice, out var exact) && exact.Count > 0)
			return exact.Select(x => new CompanionMark(x.Seconds, x.Page, 0, pageTitles.GetValueOrDefault(x.Page))).ToList();
		var byKey = new Dictionary<string, Mpeg4Lib.Chapter>();
		foreach (var c in fileChapters)
			byKey.TryAdd(RemoteBooks.ChapterKey(c.Title), c);
		var placed = new List<CompanionMark>();
		foreach (var (key, figures) in chapters)
			if (byKey.TryGetValue(key, out var chapter))
				foreach (var (page, at, title) in figures)
					placed.Add(new CompanionMark((chapter.StartOffset + chapter.Duration * at).TotalSeconds, page, 0, title));
		return placed.OrderBy(m => m.Seconds).ToList();
	}
}
