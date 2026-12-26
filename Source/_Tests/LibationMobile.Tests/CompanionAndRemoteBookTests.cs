using LibationMobile.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace LibationMobile.Tests;

/// <summary>The companion PDF's marks file and feed element, and a remote book's book.json.</summary>
[TestClass]
public class CompanionAndRemoteBookTests
{
	private const string MARKS = """
		{"version":1,"tracks":[
		  {"guid":"ep-2","marks":[{"t":90,"page":3,"y":0.2},{"t":10,"page":1,"y":0.4,"label":"Phase lag"},{"t":50,"page":0,"y":0.5},{"page":4}]},
		  {"guid":"ep-1","marks":[{"t":0,"page":1,"y":1.7,"label":" Start "}]}
		]}
		""";

	[TestMethod]
	public void Marks_are_sorted_by_time_and_bad_ones_dropped()
	{
		var marks = CompanionMarks.Parse(MARKS);
		var ep2 = marks.For("ep-2");
		CollectionAssert.AreEqual(new[] { 10.0, 90.0 }, ep2.Select(m => m.Seconds).ToArray());   // page 0 and no time dropped
		Assert.AreEqual("Phase lag", ep2[0].Label);
		Assert.AreEqual(1.0, marks.For("ep-1")[0].Y);    // clamped
		Assert.AreEqual("Start", marks.For("ep-1")[0].Label);
		Assert.AreEqual(0, marks.For("nope").Count);
	}

	[TestMethod]
	public void Newer_version_is_refused()
		=> Assert.ThrowsExactly<InvalidDataException>(() => CompanionMarks.Parse("""{"version":2,"tracks":[]}"""));

	[TestMethod]
	public void Index_is_the_last_mark_reached()
	{
		var marks = CompanionMarks.Parse(MARKS).For("ep-2");
		Assert.AreEqual(-1, CompanionMarks.IndexAt(marks, 5));
		Assert.AreEqual(0, CompanionMarks.IndexAt(marks, 10));
		Assert.AreEqual(0, CompanionMarks.IndexAt(marks, 89.9));
		Assert.AreEqual(1, CompanionMarks.IndexAt(marks, 5000));
	}

	[TestMethod]
	public void Feed_names_the_companion_relative_to_itself()
	{
		var feed = XDocument.Parse($"""
			<rss version="2.0" xmlns:libation="{PodcastLibrary.LIBATION_NAMESPACE}"><channel><title>Book</title>
			<libation:companion pdf="files/book.pdf" marks="https://other.example/marks.json"/>
			<item><title>One</title><guid>g1</guid><enclosure url="https://h.example/1.m4a" type="audio/mp4"/></item>
			</channel></rss>
			""");
		var (show, episodes) = PodcastLibrary.ParseFeed(feed, PodcastLibrary.FromFeedUrl("https://h.example/feeds/feed.xml"));
		Assert.AreEqual("https://h.example/feeds/files/book.pdf", show.CompanionPdfUrl);
		Assert.AreEqual("https://other.example/marks.json", show.CompanionMarksUrl);
		Assert.AreEqual(PodcastLibrary.EpisodeId(show.FeedUrl, "g1"), episodes.Single().Id);
	}

	[TestMethod]
	public void Feed_without_companion_has_none()
	{
		var feed = XDocument.Parse("<rss><channel><title>T</title></channel></rss>");
		var (show, _) = PodcastLibrary.ParseFeed(feed, PodcastLibrary.FromFeedUrl("https://h.example/feed.xml"));
		Assert.IsNull(show.CompanionPdfUrl);
	}

	[TestMethod]
	public void Book_json_reads_chapters_and_starts()
	{
		var book = RemoteBookManifest.Parse("""
			{"version":1,"id":"ardu","title":"ArduPilot","author":"A","narrator":"N","seconds":999,
			 "chapters":[{"title":"One","file":"01-a.m4a","seconds":60.5,"bytes":100},{"title":"Two","file":"02-b.m4a","seconds":30}]}
			""");
		Assert.AreEqual("ardu", book.Id);
		Assert.AreEqual(2, book.Chapters.Count);
		Assert.AreEqual(90.5, book.Seconds);   // from the chapters, which the player's timeline uses
		CollectionAssert.AreEqual(new[] { 0, 60.5, 90.5 }, book.Starts());
		Assert.AreEqual(0, book.Chapters[1].Bytes);
	}

	[TestMethod]
	public void Book_json_without_chapters_is_refused()
		=> Assert.ThrowsExactly<InvalidDataException>(() => RemoteBookManifest.Parse("""{"version":1,"id":"x","chapters":[]}"""));

	[TestMethod]
	public void Whole_book_files_are_voices_in_the_listed_order()
	{
		var book = RemoteBookManifest.Parse("""
			{"version":1,"id":"ardu","title":"ArduPilot","seconds":1,
			 "files":{"bm_george":{"file":"g.m4b","bytes":9,"seconds":136800},"espeak_v2":{"file":"e.m4b","bytes":5,"seconds":70984}}}
			""");
		Assert.IsTrue(book.IsSingleFile);
		Assert.AreEqual("g.m4b", book.Chapters.Single().File);    // the first listed plays unless another is chosen
		Assert.AreEqual(136800, book.Seconds);
		Assert.AreEqual("e.m4b", book.ForVoice("espeak_v2").Chapters.Single().File);
		Assert.AreEqual(70984, book.ForVoice("espeak_v2").Seconds);
		CollectionAssert.AreEqual(new[] { "George", "eSpeak" }, book.AvailableVoices().Select(v => v.Name).ToArray());
		Assert.AreEqual("Heart", RemoteBookManifest.VoiceName("af_heart"));
		Assert.AreEqual("eSpeak", RemoteBookManifest.VoiceName("espeak"));
	}

	[TestMethod]
	public void Dropped_connections_are_retried_sooner_than_missing_files()
	{
		var notFound = new System.Net.Http.HttpRequestException("404", null, System.Net.HttpStatusCode.NotFound);
		var stalled = new System.IO.IOException("connection stalled");
		Assert.AreEqual(120, RemoteBooks.RetryDelay(notFound, 1).TotalSeconds);
		Assert.AreEqual(15, RemoteBooks.RetryDelay(stalled, 1).TotalSeconds);
		Assert.AreEqual(60, RemoteBooks.RetryDelay(stalled, 3).TotalSeconds);
		Assert.AreEqual(120, RemoteBooks.RetryDelay(stalled, 10).TotalSeconds);
	}

	[TestMethod]
	public void Not_uploaded_yet_has_no_file()
	{
		var book = RemoteBookManifest.Parse("""{"version":1,"id":"ardu","title":"A","seconds":10,"files":{}}""");
		Assert.IsTrue(book.IsSingleFile);
		Assert.AreEqual(0, book.Chapters.Count);
	}

	[TestMethod]
	public void Conversion_guides_move_along_straight_lines()
	{
		var guide = new System.Collections.Generic.List<(double, double)> { (0, 0), (100, 50), (200, 50), (400, 150) };
		Assert.AreEqual(25, RemoteBookManifest.ConvertPlace(guide, 50));     // half way through the first stretch
		Assert.AreEqual(50, RemoteBookManifest.ConvertPlace(guide, 150));    // a passage that was cut: where it was cut to
		Assert.AreEqual(100, RemoteBookManifest.ConvertPlace(guide, 300));
		Assert.AreEqual(160, RemoteBookManifest.ConvertPlace(guide, 410));   // past the last pair: on at the same pace
	}

	[TestMethod]
	public void Chapter_keys_drop_the_number()
	{
		Assert.AreEqual("phase lag", RemoteBooks.ChapterKey("12. Phase lag"));
		Assert.AreEqual("phase lag", RemoteBooks.ChapterKey("Chapter 12: Phase lag"));
		Assert.AreEqual("phase lag", RemoteBooks.ChapterKey("phase lag"));
	}

	[TestMethod]
	public void Place_moves_by_chapter_title_and_fraction()
	{
		static System.Collections.Generic.List<Mpeg4Lib.Chapter> Chapters(params (string Title, double Seconds)[] list)
		{
			var info = new Mpeg4Lib.ChapterInfo();
			foreach (var (t, s) in list)
				info.AddChapter(t, System.TimeSpan.FromSeconds(s));
			return info.Chapters.ToList();
		}
		var espeak = Chapters(("1. Gyro", 100), ("2. Stick", 200), ("3. Phase lag", 100));
		// Version 2: a chapter added before, numbers shifted, everything about twice as long.
		var george = Chapters(("1. Intro", 50), ("2. Gyro", 200), ("3. Stick", 400), ("4. Phase lag", 200));
		// Half way through "Stick" (100 + 100 s) is half way through it in George: 250 + 200 s.
		Assert.AreEqual(450, RemoteBooks.MoveByChapter(espeak, george, System.TimeSpan.FromSeconds(200)).TotalSeconds, 0.01);
		Assert.AreEqual(650, RemoteBooks.MoveByChapter(espeak, george, System.TimeSpan.FromSeconds(300)).TotalSeconds, 0.01);
	}

	[TestMethod]
	public void Book_marks_use_a_voices_times_else_chapter_fractions()
	{
		var marks = BookMarks.Parse("""
			{"pages":3,"chapters":[{"title":"Phase lag","figures":[{"page":2,"at":0.5,"title":"Bode plot"},{"page":3,"at":0.9}]}],
			 "voices":{"bm_george":[[100.0,2],[5.0,1]]}}
			""");
		var info = new Mpeg4Lib.ChapterInfo();
		info.AddChapter("1. Intro", System.TimeSpan.FromSeconds(40));
		info.AddChapter("2. Phase lag", System.TimeSpan.FromSeconds(100));
		var chapters = info.Chapters.ToList();
		var george = marks.Place("bm_george", chapters);
		CollectionAssert.AreEqual(new[] { 5.0, 100.0 }, george.Select(m => m.Seconds).ToArray());
		Assert.AreEqual("Bode plot", george[1].Label);
		var espeak = marks.Place("espeak", chapters);
		CollectionAssert.AreEqual(new[] { 90.0, 130.0 }, espeak.Select(m => m.Seconds).ToArray());
		CollectionAssert.AreEqual(new[] { 2, 3 }, espeak.Select(m => m.Page).ToArray());
	}

	[TestMethod]
	public void Whole_book_json_names_cover_and_companion()
	{
		var book = RemoteBookManifest.Parse("""
			{"version":1,"id":"a","title":"A","seconds":5,"cover":"cover.jpg","companion":{"pdf":"book.pdf","marks":"marks.json"},
			 "files":{"espeak":{"file":"e.m4b","bytes":5,"seconds":5}}}
			""");
		Assert.AreEqual("cover.jpg", book.Cover);
		Assert.AreEqual(("book.pdf", "marks.json"), book.Companion);
	}

	[TestMethod]
	public async System.Threading.Tasks.Task A_voice_taken_off_the_server_hands_over_to_the_first_listed()
	{
		// Fred's phone: eSpeak part-downloaded and played, then removed from book.m4b.json; George is listed first.
		var data = Path.Combine(Path.GetTempPath(), "remote-test-" + System.Guid.NewGuid().ToString("N"));
		var folder = Path.Combine(data, "RemoteBooks", "ardu");
		Directory.CreateDirectory(folder);
		try
		{
			File.WriteAllText(Path.Combine(folder, "book.json"), """
				{"version":1,"id":"ardu","title":"ArduPilot","author":"Claude","narrator":"AI voices","seconds":600,"cover":"cover-1.jpg",
				 "files":{"bm_george":{"file":"g.m4b","bytes":4,"seconds":600},"af_heart":{"file":"h.m4b","bytes":4,"seconds":500}}}
				""");
			File.WriteAllText(Path.Combine(folder, "source.txt"), "http://127.0.0.1:9/book.m4b.json");
			File.WriteAllText(Path.Combine(folder, "playing-voice.txt"), "espeak");
			File.WriteAllText(Path.Combine(folder, "voice.txt"), "espeak");
			File.WriteAllBytes(Path.Combine(folder, "e.m4b.partial"), new byte[100]);
			File.WriteAllBytes(Path.Combine(folder, "g.m4b"), new byte[4]);
			File.WriteAllBytes(Path.Combine(folder, "cover-1.jpg"), new byte[] { 1, 2, 3 });
			File.WriteAllBytes(Path.Combine(folder, "cover-0.jpg"), new byte[] { 9 });
			static string Saved(params (string Title, double Seconds)[] list)
			{
				var info = new Mpeg4Lib.ChapterInfo();
				foreach (var (t, sec) in list)
					info.AddChapter(t, System.TimeSpan.FromSeconds(sec));
				return System.Text.Json.JsonSerializer.Serialize(LibraryCatalog.ToSaved(info));
			}
			File.WriteAllText(Path.Combine(folder, "chapters-e.json"), Saved(("1. Gyro", 100), ("2. Stick", 200)));
			// The new recording has a preface first: numbers shift, titles match.
			File.WriteAllText(Path.Combine(folder, "chapters-g.json"), Saved(("1. Preface", 50), ("2. Gyro", 150), ("3. Stick", 400)));

			var settings = new MobileSettings(Path.Combine(data, "settings.json"));
			settings.SetPosition("remote-ardu", System.TimeSpan.FromSeconds(200));    // half way through "Stick" in eSpeak
			var books = new RemoteBooks(data);
			CollectionAssert.AreEqual(new[] { "George", "Heart" }, books.Voices("remote-ardu").Choices.Select(c => c.Name).ToArray());
			Assert.AreEqual("bm_george", books.Voices("remote-ardu").Chosen);
			await books.PrepareOpenAsync("remote-ardu", settings);

			Assert.AreEqual(400, settings.GetPosition("remote-ardu")!.Value.TotalSeconds, 0.01);    // half way through "Stick" in George
			Assert.IsFalse(File.Exists(Path.Combine(folder, "e.m4b.partial")));
			Assert.IsFalse(File.Exists(Path.Combine(folder, "cover-0.jpg")));
			Assert.IsTrue(File.Exists(Path.Combine(folder, "cover-1.jpg")));
			Assert.AreEqual("g.m4b", File.ReadAllText(Path.Combine(folder, "playing-file.txt")));
			var row = books.CatalogBooks().Single();
			Assert.AreEqual("George", row.Narrators);
			Assert.AreEqual("Claude", row.Authors);
			Assert.AreEqual(10, row.LengthMinutes);
			var book = books.ToLocalBook("remote-ardu")!;
			Assert.AreEqual("George", book.Narrator);
			CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, book.Cover);
			CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await books.GetCoverAsync("remote-ardu"));
		}
		finally
		{
			Directory.Delete(data, recursive: true);
		}
	}

	[TestMethod]
	public async System.Threading.Tasks.Task A_new_version_replaces_the_old_once_it_is_here()
	{
		var data = Path.Combine(Path.GetTempPath(), "remote-test-" + System.Guid.NewGuid().ToString("N"));
		var folder = Path.Combine(data, "RemoteBooks", "ardu");
		Directory.CreateDirectory(folder);
		try
		{
			// Version 2 of George is listed; version 1 is on the phone and was playing.
			File.WriteAllText(Path.Combine(folder, "book.json"), """
				{"version":1,"id":"ardu","title":"ArduPilot","seconds":700,"files":{"bm_george":{"file":"g2.m4b","bytes":4,"seconds":700}}}
				""");
			File.WriteAllText(Path.Combine(folder, "source.txt"), "http://127.0.0.1:9/book.m4b.json");
			File.WriteAllText(Path.Combine(folder, "playing-voice.txt"), "bm_george");
			File.WriteAllText(Path.Combine(folder, "playing-file.txt"), "g1.m4b");
			File.WriteAllText(Path.Combine(folder, "download-all"), "");
			File.WriteAllBytes(Path.Combine(folder, "g1.m4b"), new byte[4]);
			static string Saved(params (string Title, double Seconds)[] list)
			{
				var info = new Mpeg4Lib.ChapterInfo();
				foreach (var (t, sec) in list)
					info.AddChapter(t, System.TimeSpan.FromSeconds(sec));
				return System.Text.Json.JsonSerializer.Serialize(LibraryCatalog.ToSaved(info));
			}
			File.WriteAllText(Path.Combine(folder, "chapters-g1.json"), Saved(("1. Gyro", 200), ("2. Stick", 400)));
			File.WriteAllText(Path.Combine(folder, "chapters-g2.json"), Saved(("1. Preface", 100), ("2. Gyro", 200), ("3. Stick", 400)));
			var settings = new MobileSettings(Path.Combine(data, "settings.json"));
			settings.SetPosition("remote-ardu", System.TimeSpan.FromSeconds(400));    // half way through "Stick" in version 1

			var books = new RemoteBooks(data);
			// Until version 2 is here, version 1 plays, offline too, as George.
			Assert.AreEqual("g1.m4b", Path.GetFileName(books.ToLocalBook("remote-ardu")!.Path));
			Assert.AreEqual("George", books.ToLocalBook("remote-ardu")!.Narrator);
			await books.PrepareOpenAsync("remote-ardu", settings);
			Assert.AreEqual(400, settings.GetPosition("remote-ardu")!.Value.TotalSeconds, 0.01);    // not moved yet
			Assert.IsTrue(File.Exists(Path.Combine(folder, "g1.m4b")));

			// Version 2 arrives with no conversion guide: the place is not guessed (it may be cut or rewritten). It starts
			// at the beginning and says where the listener was; version 1 goes.
			File.WriteAllBytes(Path.Combine(folder, "g2.m4b"), new byte[4]);
			Assert.AreEqual("g2.m4b", Path.GetFileName(books.ToLocalBook("remote-ardu")!.Path));
			await books.PrepareOpenAsync("remote-ardu", settings);
			Assert.AreEqual(0, settings.GetPosition("remote-ardu")!.Value.TotalSeconds);
			var notice = books.TakeVersionNotice("remote-ardu")!;
			StringAssert.Contains(notice, "“2. Stick”, 50% of the way through");
			Assert.IsNull(books.TakeVersionNotice("remote-ardu"));    // shown once
			Assert.IsFalse(File.Exists(Path.Combine(folder, "g1.m4b")));
			Assert.AreEqual("g2.m4b", File.ReadAllText(Path.Combine(folder, "playing-file.txt")));

			// Version 3 with a guide from version 2: the place moves by it exactly.
			File.WriteAllText(Path.Combine(folder, "book.json"), """
				{"version":1,"id":"ardu","title":"ArduPilot","seconds":300,"files":{"bm_george":{"file":"g3.m4b","bytes":4,"seconds":300,
				 "convert":{"g2.m4b":[[0,0],[300,0],[700,300]]}}}}
				""");
			File.WriteAllBytes(Path.Combine(folder, "g3.m4b"), new byte[4]);
			settings.SetPosition("remote-ardu", System.TimeSpan.FromSeconds(500));
			books = new RemoteBooks(data);
			await books.PrepareOpenAsync("remote-ardu", settings);
			Assert.AreEqual(150, settings.GetPosition("remote-ardu")!.Value.TotalSeconds, 0.01);    // half way from 300 to 700 is half way from 0 to 300
			Assert.IsNull(books.TakeVersionNotice("remote-ardu"));
		}
		finally
		{
			Directory.Delete(data, recursive: true);
		}
	}
	[TestMethod]
	public async System.Threading.Tasks.Task Refresh_finds_a_new_version_shows_it_on_the_row_and_downloads_it()
	{
		var data = Path.Combine(Path.GetTempPath(), "remote-test-" + System.Guid.NewGuid().ToString("N"));
		var folder = Path.Combine(data, "RemoteBooks", "short");
		Directory.CreateDirectory(folder);
		var served = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>();
		var port = 18000 + System.Random.Shared.Next(2000);
		using var listener = new System.Net.HttpListener();
		listener.Prefixes.Add($"http://127.0.0.1:{port}/");
		listener.Start();
		_ = System.Threading.Tasks.Task.Run(async () =>
		{
			while (listener.IsListening)
			{
				System.Net.HttpListenerContext c;
				try { c = await listener.GetContextAsync(); }
				catch { return; }
				if (served.TryGetValue(c.Request.Url!.AbsolutePath.TrimStart('/'), out var body))
				{
					c.Response.ContentLength64 = body.Length;
					await c.Response.OutputStream.WriteAsync(body);
				}
				else
					c.Response.StatusCode = 404;
				c.Response.Close();
			}
		});
		try
		{
			static byte[] Listing(string file, int bytes) => System.Text.Encoding.UTF8.GetBytes(
				"{\"version\":1,\"id\":\"short\",\"title\":\"ArduPilot short\",\"seconds\":60,\"files\":{\"bm_george\":{\"file\":\"" + file + "\",\"bytes\":" + bytes + ",\"seconds\":60}}}");
			// Version 1 is on the phone, streamed (no download-all) and played.
			served["short.m4b.json"] = Listing("s1.m4b", 4);
			File.WriteAllBytes(Path.Combine(folder, "book.json"), Listing("s1.m4b", 4));
			File.WriteAllText(Path.Combine(folder, "source.txt"), $"http://127.0.0.1:{port}/short.m4b.json");
			File.WriteAllText(Path.Combine(folder, "playing-voice.txt"), "bm_george");
			File.WriteAllText(Path.Combine(folder, "playing-file.txt"), "s1.m4b");
			File.WriteAllBytes(Path.Combine(folder, "s1.m4b"), new byte[4]);
			var books = new RemoteBooks(data);
			Assert.IsNull(books.VersionText("remote-short"));

			// Version 2 is published; the app comes to the front.
			served["short.m4b.json"] = Listing("s2.m4b", 1000);
			await books.RefreshAllAsync();
			var text = books.VersionText("remote-short");
			Assert.IsTrue(text is null || text.StartsWith("New version, "), text);
			Assert.IsTrue(File.Exists(Path.Combine(folder, "download-all")));    // streamed before, but it comes down now

			// The file is uploaded: it downloads by itself, the row says "Updated" until the book is opened.
			served["s2.m4b"] = new byte[1000];
			await books.RefreshAllAsync();    // within the minute: not read again, but the download is woken
			for (var i = 0; i < 100 && !File.Exists(Path.Combine(folder, "s2.m4b")); i++)
				await System.Threading.Tasks.Task.Delay(100);
			Assert.IsTrue(File.Exists(Path.Combine(folder, "s2.m4b")));
			for (var i = 0; i < 20 && books.VersionText("remote-short") != "Updated"; i++)
				await System.Threading.Tasks.Task.Delay(50);
			Assert.AreEqual("Updated", books.VersionText("remote-short"));
			await books.PrepareOpenAsync("remote-short", new MobileSettings(Path.Combine(data, "settings.json")));
			Assert.IsNull(books.VersionText("remote-short"));

			// add-book again names the book, so it can come back from the Archive.
			string? added = null;
			books.Added += id => added = id;
			await books.AddAsync($"http://127.0.0.1:{port}/short.m4b.json");
			Assert.AreEqual("remote-short", added);
		}
		finally
		{
			listener.Stop();
			Directory.Delete(data, recursive: true);
		}
	}
}
