using System;
using System.Collections.Generic;
using System.Linq;

namespace LibationMobile.Services;

/// <summary>
/// Where the audio is in the companion PDF.
/// </summary>
/// <param name="PdfPage">The PDF's page, 1 for the first.</param>
/// <param name="Printed">The number printed on that page (the PDF page less the front matter); 0 or less in the front matter.</param>
/// <param name="Fraction">How far down the page, 0 the top, 1 the bottom.</param>
/// <param name="LineTop">The line being read, as fractions of the page height from the top, when the marks have lines.</param>
public record PageSpot(int PdfPage, int Printed, double Fraction, double? LineTop = null, double? LineBottom = null);

/// <summary>
/// The page counter for one voice: from "lines" ([seconds, page, top, bottom] for each printed line) when the marks file
/// has them, else from the voice's page marks ([seconds, page]), with the time split evenly over pages that have no mark
/// of their own (a page holding only a picture) and the last page running to the end of the book.
/// </summary>
public sealed class PageCounter
{
	private readonly List<(double Seconds, int Page, double Top, double Bottom)> lines;
	private readonly List<(double Seconds, int Page)> pages;
	private readonly double endSeconds;

	/// <summary>Pages before printed page 1 (cover, title, contents).</summary>
	public int Front { get; }

	/// <summary>The number of numbered pages, for "of N"; null if not known.</summary>
	public int? Total { get; }

	public bool HasLines => lines.Count > 0;

	public PageCounter(IEnumerable<(double, int, double, double)>? lines, IEnumerable<(double, int)>? pages, double endSeconds, int front, int? total)
	{
		this.lines = lines?.OrderBy(l => l.Item1).ToList() ?? [];
		this.pages = pages?.OrderBy(p => p.Item1).ToList() ?? [];
		this.endSeconds = endSeconds;
		Front = Math.Max(0, front);
		Total = total;
	}

	public bool IsEmpty => lines.Count == 0 && pages.Count == 0;

	/// <summary>Where the audio is at <paramref name="seconds"/>; null before the first mark.</summary>
	public PageSpot? At(double seconds)
	{
		if (lines.Count > 0)
		{
			var i = LastAtOrBefore(lines, l => l.Seconds, seconds);
			if (i < 0)
				return null;
			var line = lines[i];
			var next = i + 1 < lines.Count ? lines[i + 1].Seconds : endSeconds;
			var progress = next > line.Seconds ? Math.Clamp((seconds - line.Seconds) / (next - line.Seconds), 0, 1) : 0;
			return new PageSpot(line.Page, line.Page - Front, Math.Clamp(line.Top + (line.Bottom - line.Top) * progress, 0, 1), line.Top, line.Bottom);
		}
		var p = LastAtOrBefore(pages, m => m.Seconds, seconds);
		if (p < 0)
			return null;
		var (start, page) = pages[p];
		var (end, nextPage) = p + 1 < pages.Count ? pages[p + 1] : (endSeconds, page + 1);
		// Pages between this mark and the next have none of their own: the time is shared evenly among them.
		var span = Math.Max(1, nextPage - page);
		var through = end > start ? Math.Clamp((seconds - start) / (end - start), 0, 0.999999) * span : 0;
		var shown = page + (int)Math.Floor(through);
		return new PageSpot(shown, shown - Front, through - Math.Floor(through));
	}

	/// <summary>"Page 57 of 532", or "Front matter" before printed page 1.</summary>
	public string Text(PageSpot spot)
		=> spot.Printed < 1 ? "Front matter" : Total is { } total ? $"Page {spot.Printed} of {total}" : $"Page {spot.Printed}";

	/// <summary>For the PDF viewer: the time each page starts, so it turns the page when the audio does.</summary>
	public IReadOnlyList<CompanionMark> PageTurns()
	{
		var turns = new List<CompanionMark>();
		if (lines.Count > 0)
		{
			foreach (var l in lines)
				if (turns.Count == 0 || turns[^1].Page != l.Page)
					turns.Add(new CompanionMark(l.Seconds, l.Page, 0, l.Page - Front >= 1 ? $"Page {l.Page - Front}" : null));
		}
		return turns;
	}

	private static int LastAtOrBefore<T>(List<T> list, Func<T, double> time, double seconds)
	{
		int low = 0, high = list.Count - 1, found = -1;
		while (low <= high)
		{
			var middle = (low + high) / 2;
			if (time(list[middle]) <= seconds)
			{
				found = middle;
				low = middle + 1;
			}
			else
				high = middle - 1;
		}
		return found;
	}
}
