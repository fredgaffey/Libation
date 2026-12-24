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

	[RelayCommand]
	private void OpenCompanion()
	{
		if (companionPdf is null || CompanionViewer.Platform is not { } viewer)
			return;
		viewer.Show(new CompanionSession(companionPdf, Title, companionMarks,
			Position: () => Position.TotalSeconds,
			IsPlaying: () => IsPlaying,
			PlayPause: PlayPause,
			Seek: seconds => Seek(TimeSpan.FromSeconds(Math.Clamp(seconds, 0, Math.Max(0, Duration.TotalSeconds - 1))))));
	}
}
