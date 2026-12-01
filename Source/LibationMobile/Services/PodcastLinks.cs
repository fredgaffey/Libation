using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace LibationMobile.Services;

/// <summary>What a shared link was found to be: a podcast, and the episode in it if the link was to one.</summary>
public record SharedPodcast(PodcastShow Show, PodcastEpisode? Episode);

/// <summary>
/// A podcast shared from another app, as Apple Podcasts' Share button: the show it is, and the episode if it was one.
/// Apple Podcasts' links carry Apple's IDs, which Apple's free directory turns into the feed; other apps' links are
/// looked through for a feed or an Apple ID, and failing that the text shared with them is searched for.
/// </summary>
public static partial class PodcastLinks
{
	private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
	/// <summary>Apple's lookup lists this many of a show's latest episodes; older ones are found from the episode's page.</summary>
	private const int LOOKUP_EPISODES = 200;
	private const string BROWSER = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1";

	/// <summary>The first web address in what was shared, which is often a title and a link.</summary>
	public static Uri? FindLink(string shared)
		=> WebAddress().Match(shared) is { Success: true } match && Uri.TryCreate(match.Value.TrimEnd('.', ',', ')', '"', '\''), UriKind.Absolute, out var uri) ? uri : null;

	/// <summary>Apple's show ID and episode ID in a link, as "podcasts.apple.com/au/podcast/name/id1200361736?i=1000804665539".</summary>
	public static (long Show, long? Episode)? AppleIds(Uri link)
	{
		var text = link.ToString();
		if (ShowIdIn(text) is not long show)
			return null;
		long? episode = EpisodeParameter().Match(link.Query) is { Success: true } e ? long.Parse(e.Groups[1].Value) : null;
		return (show, episode);
	}

	public static async Task<SharedPodcast?> ResolveAsync(string shared, CancellationToken token = default)
	{
		var link = FindLink(shared);
		var words = (link is null ? shared : shared.Replace(link.ToString(), " ")).Trim();
		if (link is not null)
		{
			if (AppleIds(link) is var (showId, episodeId) && await FromAppleAsync(showId, episodeId, link, token) is { } apple)
				return apple;
			if (await FromPageAsync(link, token) is { } page)
				return page;
		}
		// Only words, or a link that could not be read: search for them, as Pocket Casts shares "Episode - Show".
		return words.Length >= 3 ? await FromSearchAsync(words, token) : null;
	}

	/// <summary>From Apple's directory: the show's feed, and the episode, by its guid, which is the feed's own.</summary>
	private static async Task<SharedPodcast?> FromAppleAsync(long showId, long? episodeId, Uri link, CancellationToken token)
	{
		var url = $"https://itunes.apple.com/lookup?id={showId}" + (episodeId is null ? "" : $"&entity=podcastEpisode&limit={LOOKUP_EPISODES}");
		using var json = JsonDocument.Parse(await Http.GetStringAsync(url, token));
		var results = json.RootElement.GetProperty("results").EnumerateArray().ToList();
		var listing = results.FirstOrDefault(r => Text(r, "wrapperType") == "track");
		if (listing.ValueKind == JsonValueKind.Undefined || Text(listing, "feedUrl") is not { Length: > 0 } feed)
			return null;
		var show = new PodcastShow(PodcastLibrary.ShowId(feed), Text(listing, "collectionName") ?? "Podcast", Text(listing, "artistName"),
			Text(listing, "artworkUrl600") ?? Text(listing, "artworkUrl100"), feed);
		if (episodeId is null)
			return new SharedPodcast(show, null);

		string? guid = null, title = null, audio = null, released = null;
		var listed = results.FirstOrDefault(r => r.TryGetProperty("trackId", out var id) && id.TryGetInt64(out var n) && n == episodeId);
		if (listed.ValueKind != JsonValueKind.Undefined)
			(guid, title, audio, released) = (Text(listed, "episodeGuid"), Text(listed, "trackName"), Text(listed, "episodeUrl"), Text(listed, "releaseDate"));
		else
		{
			// Older than the lookup lists: the episode's page has its guid, title and audio.
			var page = await GetPageAsync(link, token);
			if (page is not null)
				(guid, title, audio, released) = (Json(page, "guid"), Meta(page, "og:title"), Json(page, "streamUrl"), Json(page, "releaseDate"));
		}
		var episode = await FindEpisodeAsync(show, guid, title, audio, token);
		// Gone from the feed, which keeps only the latest of some shows: as Apple has it, with the ID the feed gave it.
		if (episode is null && audio is { Length: > 0 } && title is { Length: > 0 })
			episode = new PodcastEpisode(PodcastLibrary.EpisodeId(show.FeedUrl, guid ?? audio), show.Id, title,
				DateTimeOffset.TryParse(released, out var date) ? date : null, null, audio, "audio/mpeg", null, show.Title);
		return new SharedPodcast(show, episode);
	}

	/// <summary>A feed, or a web page about a podcast with a feed link, an Apple ID, or at least a title in it.</summary>
	private static async Task<SharedPodcast?> FromPageAsync(Uri link, CancellationToken token)
	{
		var page = await GetPageAsync(link, token);
		if (page is null)
			return null;
		if (page.Contains("<rss", StringComparison.OrdinalIgnoreCase) && page.Contains("<channel", StringComparison.OrdinalIgnoreCase))
			return new SharedPodcast(PodcastLibrary.FromFeedUrl(link.ToString()), null);

		var title = Meta(page, "og:title");
		var audio = Meta(page, "og:audio");
		if (FeedLink().Match(page) is { Success: true } feedLink && Uri.TryCreate(link, System.Net.WebUtility.HtmlDecode(feedLink.Groups[1].Value), out var feed))
		{
			var show = PodcastLibrary.FromFeedUrl(feed.ToString());
			return new SharedPodcast(show, await FindEpisodeAsync(show, null, title, audio, token));
		}
		if (ShowIdIn(page) is long apple && await FromAppleAsync(apple, null, link, token) is { } found)
			return found with { Episode = await FindEpisodeAsync(found.Show, null, title, audio, token) };
		return title is { Length: > 2 } ? await FromSearchAsync(title, token) : null;
	}

	/// <summary>The words shared, as "Episode title - Show", searched for in Apple's directory.</summary>
	private static async Task<SharedPodcast?> FromSearchAsync(string words, CancellationToken token)
	{
		words = Regex.Replace(words, @"\s+", " ").Trim(' ', '-', '–', '|', ':', '"');
		// Each part on its own as well: one is usually the show, another the episode.
		var parts = Regex.Split(words, @"\s+[-–|]\s+|\s+on\s+|\n").Select(p => p.Trim()).Where(p => p.Length > 2).ToList();
		foreach (var term in parts.Count > 1 ? parts.AsEnumerable().Reverse().Prepend(words) : [words])
		{
			var shows = await PodcastLibrary.SearchAsync(term, token);
			if (shows.FirstOrDefault() is not { } show)
				continue;
			var episode = await FindEpisodeAsync(show, null, words, null, token);
			foreach (var part in parts)
				episode ??= await FindEpisodeAsync(show, null, part, null, token);
			return new SharedPodcast(show, episode);
		}
		return null;
	}

	/// <summary>The episode in the show's feed: by guid, then by its audio's address, then by title.</summary>
	private static async Task<PodcastEpisode?> FindEpisodeAsync(PodcastShow show, string? guid, string? title, string? audio, CancellationToken token)
	{
		if (guid is null && title is null && audio is null)
			return null;
		List<PodcastEpisode> episodes;
		try
		{
			await using var stream = await Http.GetStreamAsync(show.FeedUrl, token);
			var document = await XDocument.LoadAsync(stream, LoadOptions.None, token);
			// Every episode: one shared may be older than those the app keeps.
			episodes = PodcastLibrary.ParseFeed(document, show, keep: int.MaxValue).Episodes;
		}
		catch (Exception ex) when (ex is HttpRequestException or System.Xml.XmlException or System.IO.InvalidDataException or TaskCanceledException)
		{
			return null;
		}
		if (guid is not null && episodes.FirstOrDefault(e => e.Id == PodcastLibrary.EpisodeId(show.FeedUrl, guid)) is { } byGuid)
			return byGuid;
		if (audio is not null && episodes.FirstOrDefault(e => SameAudio(e.AudioUrl, audio)) is { } byAudio)
			return byAudio;
		if (title is null)
			return null;
		var wanted = Words(title);
		return episodes.FirstOrDefault(e => Words(e.Title) == wanted)
			?? (wanted.Length >= 12 ? episodes.FirstOrDefault(e => Words(e.Title) is { Length: >= 12 } t && (wanted.Contains(t) || t.Contains(wanted))) : null);
	}

	/// <summary>The same file, though tracking redirects in front of it and the query after it differ.</summary>
	private static bool SameAudio(string a, string b)
	{
		static string Core(string url)
		{
			var path = url.Split('?', '#')[0];
			var host = path.IndexOf("://", StringComparison.Ordinal) is var at and >= 0 ? path[(at + 3)..] : path;
			// Redirects put the real address after their own: "dts.podtrac.com/redirect.mp3/real.host/file.mp3".
			var parts = host.Split('/');
			return string.Join('/', parts.Skip(Math.Max(0, parts.Length - 3))).ToLowerInvariant();
		}
		return Core(a) == Core(b);
	}

	private static string Words(string text)
		=> Regex.Replace(System.Net.WebUtility.HtmlDecode(text).ToLowerInvariant().Replace('‘', '\'').Replace('’', '\''), @"[^\p{L}\p{N}]+", " ").Trim();

	private static async Task<string?> GetPageAsync(Uri link, CancellationToken token)
	{
		try
		{
			using var request = new HttpRequestMessage(HttpMethod.Get, link);
			request.Headers.TryAddWithoutValidation("User-Agent", BROWSER);
			using var response = await Http.SendAsync(request, token);
			return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(token) : null;
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
		{
			return null;
		}
	}

	private static string? Meta(string page, string property)
		=> Regex.Match(page, $"<meta[^>]+(?:property|name)=\"{Regex.Escape(property)}\"[^>]+content=\"([^\"]*)\"", RegexOptions.IgnoreCase) is { Success: true } m
			? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value) : null;

	/// <summary>The first "name":"value" in the page's embedded data.</summary>
	private static string? Json(string page, string name)
		=> Regex.Match(page, $"\"{Regex.Escape(name)}\":\"((?:[^\"\\\\]|\\\\.)*)\"") is { Success: true } m
			? Regex.Unescape(m.Groups[1].Value) : null;

	private static string? Text(JsonElement element, string name)
		=> element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

	[GeneratedRegex(@"https?://[^\s<>""]+", RegexOptions.IgnoreCase)]
	private static partial Regex WebAddress();

	/// <summary>Apple's show ID: "/id1200361736" in Apple's links, "itunes1200361736" in Overcast's.</summary>
	[GeneratedRegex(@"(?:podcasts\.apple\.com|itunes\.apple\.com)[^\s""]*?/id(\d{5,})|overcast\.fm/itunes(\d{5,})|/itunes(\d{5,})", RegexOptions.IgnoreCase)]
	private static partial Regex AppleShowIdRaw();

	private static long? ShowIdIn(string text)
		=> AppleShowIdRaw().Match(text) is { Success: true } m && m.Groups.Values.Skip(1).FirstOrDefault(g => g.Success) is { } id ? long.Parse(id.Value) : null;

	[GeneratedRegex(@"[?&]i=(\d+)")]
	private static partial Regex EpisodeParameter();

	[GeneratedRegex(@"<link[^>]+type=""application/(?:rss|atom)\+xml""[^>]+href=""([^""]+)""", RegexOptions.IgnoreCase)]
	private static partial Regex FeedLink();
}

/// <summary>Links and text shared to the app, as a podcast from Apple Podcasts: kept until the app is ready for them.</summary>
public static class SharedLinks
{
	private static readonly System.Threading.Lock Locker = new();
	private static string? pending;
	private static Action<string>? handler;

	public static void Receive(string shared)
	{
		if (string.IsNullOrWhiteSpace(shared))
			return;
		Console.WriteLine($"Shared with the app: {shared}");
		Action<string>? open;
		lock (Locker)
		{
			open = handler;
			if (open is null)
				pending = shared;
		}
		if (open is not null)
			Avalonia.Threading.Dispatcher.UIThread.Post(() => open(shared));
	}

	/// <summary>Shared links from now on go to <paramref name="open"/>, and so does one that came before it was ready.</summary>
	public static void Handle(Action<string> open)
	{
		string? waiting;
		lock (Locker)
		{
			handler = open;
			(waiting, pending) = (pending, null);
		}
		if (waiting is not null)
			open(waiting);
	}
}
