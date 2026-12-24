using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LibationMobile.Services;

/// <summary>
/// A place in the companion PDF that the audio reaches at a time.
/// </summary>
/// <param name="Seconds">Seconds into the episode's original audio (not sped up).</param>
/// <param name="Page">Page number, 1 for the first page, as a PDF reader shows it.</param>
/// <param name="Y">Where on the page: 0 the top, 1 the bottom.</param>
/// <param name="Label">What is being explained there, shown over the PDF. Optional.</param>
public record CompanionMark(double Seconds, int Page, double Y, string? Label);

/// <summary>
/// A podcast's companion: one PDF for the whole show and the marks that tie each episode's audio to places in it.
/// The marks file is docs/features/pdf-companion.md's format:
/// <c>{"version":1,"tracks":[{"guid":"…","marks":[{"t":83.5,"page":12,"y":0.4,"label":"Phase lag"}]}]}</c>.
/// </summary>
public sealed class CompanionMarks
{
	public const int VERSION = 1;

	private readonly Dictionary<string, IReadOnlyList<CompanionMark>> byGuid;

	private CompanionMarks(Dictionary<string, IReadOnlyList<CompanionMark>> byGuid) => this.byGuid = byGuid;

	public IEnumerable<string> Guids => byGuid.Keys;

	/// <summary>An episode's marks in time order, or none.</summary>
	public IReadOnlyList<CompanionMark> For(string guid) => byGuid.TryGetValue(guid, out var marks) ? marks : [];

	/// <summary>
	/// Read the marks file. Marks with a page below 1 or no time are dropped; y is clamped to 0..1; a guid that appears
	/// twice keeps all its marks. A newer version is refused, so an old app never shows a format it misreads.
	/// </summary>
	public static CompanionMarks Parse(string json)
	{
		using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
		var root = document.RootElement;
		if (root.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("The marks file is not a JSON object.");
		var version = root.TryGetProperty("version", out var v) && v.TryGetInt32(out var n) ? n : 1;
		if (version > VERSION)
			throw new InvalidDataException($"The marks file is version {version}; this app reads version {VERSION}. Update the app.");

		var found = new Dictionary<string, List<CompanionMark>>();
		if (root.TryGetProperty("tracks", out var tracks) && tracks.ValueKind == JsonValueKind.Array)
			foreach (var track in tracks.EnumerateArray())
			{
				if (track.ValueKind != JsonValueKind.Object || Text(track, "guid") is not { } guid)
					continue;
				if (!found.TryGetValue(guid, out var list))
					found[guid] = list = [];
				if (!track.TryGetProperty("marks", out var marks) || marks.ValueKind != JsonValueKind.Array)
					continue;
				foreach (var mark in marks.EnumerateArray())
				{
					if (Number(mark, "t") is not { } t || t < 0 || Number(mark, "page") is not { } page || page < 1)
						continue;
					list.Add(new CompanionMark(t, (int)page, Math.Clamp(Number(mark, "y") ?? 0, 0, 1), Text(mark, "label")));
				}
			}
		return new CompanionMarks(found.ToDictionary(p => p.Key, p => (IReadOnlyList<CompanionMark>)p.Value.OrderBy(m => m.Seconds).ToList()));
	}

	/// <summary>The mark the audio has reached at <paramref name="seconds"/>: the last one at or before it, or -1 before the first.</summary>
	public static int IndexAt(IReadOnlyList<CompanionMark> marks, double seconds)
	{
		int low = 0, high = marks.Count - 1, found = -1;
		while (low <= high)
		{
			var middle = (low + high) / 2;
			if (marks[middle].Seconds <= seconds)
			{
				found = middle;
				low = middle + 1;
			}
			else
				high = middle - 1;
		}
		return found;
	}

	private static string? Text(JsonElement element, string name)
		=> element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
			&& value.GetString() is { Length: > 0 } text ? text.Trim() : null;

	private static double? Number(JsonElement element, string name)
		=> element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
}

/// <summary>
/// What the companion viewer needs from the player while it is open. The viewer calls these on the UI thread.
/// </summary>
/// <param name="PdfPath">The PDF on the device.</param>
/// <param name="Title">The episode, shown at the top.</param>
/// <param name="Marks">This episode's marks, in time order. May be empty: the PDF still opens, without following.</param>
/// <param name="Position">Where the audio is, in seconds of original audio.</param>
/// <param name="IsPlaying">Whether it is playing, for the play button.</param>
/// <param name="PlayPause">The play button.</param>
/// <param name="Seek">Jump the audio to a time (tapping a mark's label goes back to its start).</param>
/// <param name="LineAt">The line being read at a time, for a soft highlight: when the marks have lines. Null otherwise.</param>
public record CompanionSession(string PdfPath, string Title, IReadOnlyList<CompanionMark> Marks,
	Func<double> Position, Func<bool> IsPlaying, Action PlayPause, Action<double> Seek, Func<double, PageSpot?>? LineAt = null);

/// <summary>Shows a PDF that follows the audio, with a small play control over it.</summary>
public interface ICompanionViewer
{
	void Show(CompanionSession session);
}

public static class CompanionViewer
{
	/// <summary>Set by the platform head. Null where there is none: the player then offers no companion.</summary>
	public static ICompanionViewer? Platform { get; set; }
}

/// <summary>
/// Companion files for each podcast that has them, in Podcasts/Companions/SHOW-ID/: companion.pdf, marks.json, and
/// source.txt (the two addresses they came from, so a feed that points somewhere new is fetched again).
/// </summary>
public class PodcastCompanions(string podcastsDirectory)
{
	private readonly string directory = Path.Combine(podcastsDirectory, "Companions");

	private string Folder(string showId) => Path.Combine(directory, showId);
	public string PdfPath(string showId) => Path.Combine(Folder(showId), "companion.pdf");
	private string MarksPath(string showId) => Path.Combine(Folder(showId), "marks.json");
	private string SourcePath(string showId) => Path.Combine(Folder(showId), "source.txt");

	public bool Has(string showId) => File.Exists(PdfPath(showId)) && File.Exists(MarksPath(showId));

	/// <summary>
	/// Fetch the show's companion unless the files here came from the same addresses. The marks are fetched every
	/// time (they are small and get corrected); the PDF only when its address changes or it is missing.
	/// </summary>
	public async Task EnsureAsync(PodcastShow show, Func<string, string, CancellationToken, Task> download, CancellationToken token = default)
	{
		if (show.CompanionPdfUrl is not { } pdfUrl || show.CompanionMarksUrl is not { } marksUrl)
			return;
		Directory.CreateDirectory(Folder(show.Id));
		var source = pdfUrl + "\n" + marksUrl;
		var same = File.Exists(SourcePath(show.Id)) && File.ReadAllText(SourcePath(show.Id)) == source;

		var marksPartial = MarksPath(show.Id) + ".partial";
		File.Delete(marksPartial);    // the downloader resumes a partial file; the marks are always fetched whole
		await download(marksUrl, marksPartial, token);
		CompanionMarks.Parse(File.ReadAllText(marksPartial));    // refuse a broken file before it replaces a good one
		if (!same || !File.Exists(PdfPath(show.Id)))
		{
			var pdfPartial = PdfPath(show.Id) + ".partial";
			if (!same)
				File.Delete(pdfPartial);    // a partial from another address must not be resumed
			await download(pdfUrl, pdfPartial, token);
			File.Move(pdfPartial, PdfPath(show.Id), overwrite: true);
		}
		File.Move(marksPartial, MarksPath(show.Id), overwrite: true);
		File.WriteAllText(SourcePath(show.Id), source);
	}

	/// <summary>The marks for one episode, matched by the guid the feed gives it. Null if the show has no companion here.</summary>
	public IReadOnlyList<CompanionMark>? MarksFor(PodcastShow show, string episodeId)
	{
		if (!Has(show.Id))
			return null;
		var marks = CompanionMarks.Parse(File.ReadAllText(MarksPath(show.Id)));
		foreach (var guid in marks.Guids)
			if (PodcastLibrary.EpisodeId(show.FeedUrl, guid) == episodeId)
				return marks.For(guid);
		return [];
	}

	public void Delete(string showId)
	{
		if (Directory.Exists(Folder(showId)))
			Directory.Delete(Folder(showId), recursive: true);
	}
}
