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
}
