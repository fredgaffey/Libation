using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibationMobile.Services;
using System;
using System.Collections.Generic;
using System.Linq;

namespace LibationMobile.ViewModels;

/// <summary>A voice in the voice list: its name, its length and size, and whether it is the one chosen now.</summary>
public record VoicePickRow(string Id, string Name, string Detail, bool IsCurrent);

/// <summary>
/// The voice list for a book from Fred's server recorded in several voices: shown on Download (then that voice
/// downloads) and over the player on the book's first Play (the first listed plays meanwhile; another one picked takes
/// over). The Speed sheet's Voice menu changes it later. A book in one voice shows no list.
/// </summary>
public partial class MainViewModel
{
	[ObservableProperty]
	private bool isVoicePickerOpen;

	[ObservableProperty]
	private string voicePickerTitle = "";

	[ObservableProperty]
	private string voicePickerHint = "";

	[ObservableProperty]
	private IReadOnlyList<VoicePickRow> voicePickerRows = [];

	private string? voicePickerAsin;
	/// <summary>True for Download (the pick downloads), false for Play (the pick plays).</summary>
	private bool voicePickerDownloads;

	private void ShowVoicePicker(string asin, string title, bool downloads)
	{
		var options = remoteBooks.VoiceOptions(asin);
		if (options.Count < 2)
			return;
		var chosen = remoteBooks.ChosenVoice(asin);
		VoicePickerRows = options.Select(o => new VoicePickRow(o.Id, o.Name, Detail(o), o.Id == chosen)).ToList();
		VoicePickerTitle = downloads ? $"Download {title} in which voice?" : "Which voice?";
		VoicePickerHint = downloads ? "Only the voice you pick is downloaded."
			: $"{options.FirstOrDefault(o => o.Id == chosen)?.Name ?? options[0].Name} is playing. Another voice plays from the same place. Change it later under Speed.";
		voicePickerAsin = asin;
		voicePickerDownloads = downloads;
		IsVoicePickerOpen = true;
	}

	private static string Detail(RemoteBooks.VoiceOption o)
	{
		var length = TimeSpan.FromSeconds(o.Seconds);
		var hours = o.Seconds > 0 ? $"{(int)length.TotalHours}h {length.Minutes}m" : "";
		var size = o.Bytes > 0 ? $"{o.Bytes / 1e6:0} MB" : "";
		return string.Join(" · ", new[] { hours, size }.Where(t => t.Length > 0));
	}

	[RelayCommand]
	private void PickVoice(VoicePickRow row)
	{
		if (voicePickerAsin is not { } asin)
			return;
		IsVoicePickerOpen = false;
		remoteBooks.MarkVoiceAsked(asin);
		if (row.Id != remoteBooks.ChosenVoice(asin))
			remoteBooks.SetVoice(asin, row.Id);
		if (voicePickerDownloads)
			remoteBooks.Download(asin);
		else if (NowPlaying is { } player && player.Book.Id == asin && remoteBooks.SwitchingText(asin) is { } text)
			player.Say(text);
		voicePickerAsin = null;
	}

	/// <summary>Closed without picking: on Play, the voice playing stays (and the list is not shown again); on Download, nothing happens.</summary>
	[RelayCommand]
	private void DismissVoicePicker()
	{
		IsVoicePickerOpen = false;
		if (voicePickerAsin is { } asin && !voicePickerDownloads)
			remoteBooks.MarkVoiceAsked(asin);
		voicePickerAsin = null;
	}
}
