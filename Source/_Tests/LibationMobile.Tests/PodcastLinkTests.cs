using LibationMobile.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Threading.Tasks;

namespace LibationMobile.Tests;

/// <summary>Links shared from podcast apps, resolved against Apple's directory and the real feeds: needs the internet.</summary>
[TestClass]
public class PodcastLinkTests
{
	private const string DAILY_FEED = "https://feeds.simplecast.com/Sl5CSM3S";

	[TestMethod]
	public void FindsTheLinkInSharedText()
	{
		Assert.AreEqual("https://pca.st/episode/abc", PodcastLinks.FindLink("Great episode - The Daily https://pca.st/episode/abc.")?.ToString());
		Assert.AreEqual((1200361736L, (long?)1000804665539L), PodcastLinks.AppleIds(new Uri("https://podcasts.apple.com/au/podcast/the-daily/id1200361736?i=1000804665539")));
		Assert.AreEqual((1200361736L, (long?)null), PodcastLinks.AppleIds(new Uri("https://overcast.fm/itunes1200361736/the-daily")));
		Assert.IsNull(PodcastLinks.AppleIds(new Uri("https://example.com/podcast")));
	}

	[TestMethod]
	public async Task AppleEpisodeLink()
	{
		var found = await PodcastLinks.ResolveAsync("https://podcasts.apple.com/au/podcast/the-daily/id1200361736?i=1000804665539");
		Assert.IsNotNull(found);
		Assert.AreEqual(DAILY_FEED, found.Show.FeedUrl);
		StringAssert.Contains(found.Episode?.Title, "Isabel Allende");
		Console.WriteLine($"{found.Show.Title}: {found.Episode?.Title} {found.Episode?.Id}");
	}

	[TestMethod]
	public async Task EpisodeOlderThanAppleLists()
	{
		// September 2025: Apple's lookup lists only the latest 48, so this is found from the episode's page.
		var found = await PodcastLinks.ResolveAsync("https://podcasts.apple.com/us/podcast/sunday-special-the-books-we-read-in-school/id1200361736?i=1000725368564");
		StringAssert.Contains(found?.Episode?.Title, "Books We Read in School");
		Console.WriteLine($"-> {found!.Episode!.Title} ({found.Episode.Published}) {found.Episode.Id}");
	}

	[TestMethod]
	public async Task AppleShowLink()
	{
		var found = await PodcastLinks.ResolveAsync("https://podcasts.apple.com/au/podcast/the-daily/id1200361736");
		Assert.AreEqual(DAILY_FEED, found?.Show.FeedUrl);
		Assert.IsNull(found!.Episode);
	}

	[TestMethod]
	public async Task OvercastShowLink()
		=> Assert.AreEqual(DAILY_FEED, (await PodcastLinks.ResolveAsync("https://overcast.fm/itunes1200361736/the-daily"))?.Show.FeedUrl);

	[TestMethod]
	public async Task FeedLink()
		=> Assert.AreEqual(DAILY_FEED, (await PodcastLinks.ResolveAsync(DAILY_FEED))?.Show.FeedUrl);

	[TestMethod]
	public async Task WordsOnly()
	{
		var found = await PodcastLinks.ResolveAsync("The Daily");
		Assert.AreEqual(DAILY_FEED, found?.Show.FeedUrl);
	}

	[TestMethod]
	public async Task EpisodeTitleAndShowWithAnUnreadableLink()
	{
		// As Pocket Casts shares, whose pages turn away anything but a browser.
		var found = await PodcastLinks.ResolveAsync("Why A.I. Is Pitting Schools Against Google - The Daily https://pca.st/episode/00000000-0000-0000-0000-000000000000");
		Assert.AreEqual(DAILY_FEED, found?.Show.FeedUrl);
		StringAssert.Contains(found!.Episode?.Title, "Pitting Schools");
	}
}
