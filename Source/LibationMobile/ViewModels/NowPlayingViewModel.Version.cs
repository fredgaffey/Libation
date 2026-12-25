using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LibationMobile.ViewModels;

/// <summary>
/// A new version of a My Books book arrived with no conversion guide: the place cannot be carried over (the book may be
/// cut or rewritten), so the player starts at the beginning, says where the listener was, and lets them choose.
/// </summary>
public partial class NowPlayingViewModel
{
	[ObservableProperty]
	private string? versionNotice;

	public bool HasVersionNotice => VersionNotice is not null;

	partial void OnVersionNoticeChanged(string? value) => OnPropertyChanged(nameof(HasVersionNotice));

	/// <summary>Show the note, paused: nothing plays until the listener has chosen.</summary>
	public void ShowVersionNotice(string text)
	{
		if (IsPlaying)
			PlayPause();
		VersionNotice = text;
	}

	/// <summary>"Choose a chapter": the chapter list, to pick where to carry on.</summary>
	[RelayCommand]
	private void ChooseChapterForNewVersion()
	{
		VersionNotice = null;
		ShowChapters();
	}

	/// <summary>"Start from the beginning": the place is already there.</summary>
	[RelayCommand]
	private void DismissVersionNotice() => VersionNotice = null;
}
