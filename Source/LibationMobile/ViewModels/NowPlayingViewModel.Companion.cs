using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibationMobile.Services;
using System;
using System.Collections.Generic;

namespace LibationMobile.ViewModels;

/// <summary>
/// The companion PDF of a podcast whose feed has one (docs/features/pdf-companion.md): the PDF fills the screen and
/// moves to the place the audio has reached, with a small play control over it.
/// </summary>
public partial class NowPlayingViewModel
{
	private string? companionPdf;
	private IReadOnlyList<CompanionMark> companionMarks = [];

	/// <summary>There is a companion PDF for this episode, and a viewer for it on this platform.</summary>
	[ObservableProperty]
	private bool hasCompanion;

	/// <summary>Give this episode its companion. Null takes it away.</summary>
	public void SetCompanion(string? pdfPath, IReadOnlyList<CompanionMark>? marks)
	{
		companionPdf = pdfPath;
		companionMarks = marks ?? [];
		HasCompanion = pdfPath is not null && CompanionViewer.Platform is not null && System.IO.File.Exists(pdfPath);
	}

	private PageCounter? pageCounter;
	private PageSpot? pageSpot;

	/// <summary>The page counter under the chapter: "Page 57 of 532", for a book whose companion has page marks.</summary>
	[ObservableProperty]
	private string pageCounterText = "";

	/// <summary>How far down the page, 0 to 1, for the thin bar beside the counter.</summary>
	[ObservableProperty]
	private double pageFraction;

	[ObservableProperty]
	private bool hasPageCounter;

	/// <summary>Give the book its page counter (from the companion's marks for the voice playing). Null takes it away.</summary>
	public void SetPageCounter(PageCounter? counter)
	{
		pageCounter = counter;
		HasPageCounter = counter is not null;
		pageSpot = null;
		UpdatePageCounter();
	}

	/// <summary>The place in the PDF now: for the counter and for feedback notes.</summary>
	internal PageSpot? PdfSpot => pageCounter?.At(Position.TotalSeconds);

	private void UpdatePageCounter()
	{
		if (pageCounter is null)
			return;
		var spot = pageCounter.At(Position.TotalSeconds);
		if (spot == pageSpot)
			return;
		pageSpot = spot;
		PageCounterText = spot is null ? "Before the first page" : pageCounter.Text(spot) + $" · {spot.Fraction:P0} down";
		PageFraction = spot?.Fraction ?? 0;
	}

	[RelayCommand]
	private void OpenCompanion()
	{
		if (companionPdf is null || CompanionViewer.Platform is not { } viewer)
			return;
		viewer.Show(new CompanionSession(companionPdf, Title, companionMarks,
			Position: () => Position.TotalSeconds,
			IsPlaying: () => IsPlaying,
			PlayPause: PlayPause,
			Seek: seconds => Seek(TimeSpan.FromSeconds(Math.Clamp(seconds, 0, Math.Max(0, Duration.TotalSeconds - 1)))),
			LineAt: pageCounter is { HasLines: true } counter ? counter.At : null));
	}
}
