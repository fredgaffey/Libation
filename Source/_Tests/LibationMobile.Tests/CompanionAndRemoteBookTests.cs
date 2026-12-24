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
	public void Whole_book_files_are_voices_eSpeak_first()
	{
		var book = RemoteBookManifest.Parse("""
			{"version":1,"id":"ardu","title":"ArduPilot","seconds":70984,
			 "files":{"bm_george":{"file":"g.m4b","bytes":9,"seconds":136800},"espeak":{"file":"e.m4b","bytes":5,"seconds":70984}}}
			""");
		Assert.IsTrue(book.IsSingleFile);
		Assert.AreEqual("e.m4b", book.Chapters.Single().File);
		Assert.AreEqual("g.m4b", book.ForVoice("bm_george").Chapters.Single().File);
		Assert.AreEqual(136800, book.ForVoice("bm_george").Seconds);
		CollectionAssert.AreEquivalent(new[] { "eSpeak (fast)", "George" }, book.AvailableVoices().Select(v => v.Name).ToArray());
		Assert.AreEqual("Heart", RemoteBookManifest.VoiceName("af_heart"));
	}

	[TestMethod]
	public void Not_uploaded_yet_has_no_file()
	{
		var book = RemoteBookManifest.Parse("""{"version":1,"id":"ardu","title":"A","seconds":10,"files":{}}""");
		Assert.IsTrue(book.IsSingleFile);
		Assert.AreEqual(0, book.Chapters.Count);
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
}
