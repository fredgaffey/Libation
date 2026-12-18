using LibationMobile.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LibationMobile.Tests;

/// <summary>
/// A real private feed (one not in Apple's directory, added by its address) followed, read and an episode downloaded,
/// as the remote "subscribe:URL" command does. The address is private, so it comes from LIBATION_TEST_FEED and the test
/// is skipped without it.
/// </summary>
[TestClass]
public class PrivateFeedTests
{
	[TestMethod]
	public async Task FollowsAFeedByItsAddressAndDownloadsAnEpisode()
	{
		if (Environment.GetEnvironmentVariable("LIBATION_TEST_FEED") is not { Length: > 0 } feed)
		{
			Assert.Inconclusive("LIBATION_TEST_FEED is not set");
			return;
		}
		var folder = Directory.CreateTempSubdirectory("feed-test").FullName;
		try
		{
			var library = new PodcastLibrary(folder);
			var show = await library.SubscribeAsync(PodcastLibrary.FromFeedUrl(feed));
			var episodes = library.Episodes(show.Id);
			Console.WriteLine($"{show.Title} by {show.Author}: {episodes.Count} episodes, art {show.ArtworkUrl}");
			foreach (var e in episodes)
				Console.WriteLine($"  {e.Published:yyyy-MM-dd} {e.Duration} {e.AudioType} {e.Title}");
			Assert.AreNotEqual(feed, show.Title, "the feed's own title replaces the address");
			Assert.IsTrue(episodes.Count > 0);
			Assert.IsTrue(episodes.All(e => e.AudioUrl.StartsWith("https://")));

			Assert.AreEqual(0, await library.RefreshAsync(show.Id), "nothing new on an immediate refresh");

			var first = episodes[^1];
			await library.DownloadAsync(first, _ => { }, CancellationToken.None);
			var path = library.EpisodePath(first);
			Console.WriteLine($"downloaded {path}: {new FileInfo(path).Length} bytes");
			Assert.IsTrue(new FileInfo(path).Length > 10_000);
		}
		finally
		{
			Directory.Delete(folder, true);
		}
	}
}
