using CommunityToolkit.Mvvm.Input;
using LibationMobile.Services;
using System;
using System.Collections.Generic;
using System.Linq;

namespace LibationMobile.ViewModels;

/// <summary>A book read aloud as it plays: which voice reads it, changed while listening.</summary>
public partial class NowPlayingViewModel
{
	private IVoicedSource? voicedSource;

	/// <summary>The voice was changed; the main view model keeps it with the book.</summary>
	public event Action<VoiceChoice>? VoiceChanged;

	public bool IsVoiced => voicedSource is not null;

	/// <summary>A book from Fred's server in several recorded voices (Services/RemoteBooks.cs): the voices, and the one chosen.</summary>
	private IReadOnlyList<VoiceChoice>? recordedVoices;
	private string? recordedVoice;

	/// <summary>A recorded voice was chosen; the main view model downloads it and switches when it is here.</summary>
	public event Action<VoiceChoice>? RecordedVoiceChosen;

	/// <summary>The voice menu shows: a book read aloud on the phone, or one recorded in more than one voice.</summary>
	public bool HasVoiceMenu => IsVoiced || recordedVoices is { Count: > 1 };

	public void SetRecordedVoices(IReadOnlyList<VoiceChoice> choices, string chosen)
	{
		recordedVoices = choices;
		recordedVoice = chosen;
		OnPropertyChanged(nameof(VoiceChoices));
		OnPropertyChanged(nameof(CurrentVoice));
		OnPropertyChanged(nameof(HasVoiceMenu));
	}

	/// <summary>A line on screen for a moment, as for a bookmark added.</summary>
	public void Say(string message) => ShowStatus(message);

	/// <summary>A sheet was opened ("speed" holds the voice menu), so its lists can be brought up to date.</summary>
	public event Action<string>? SheetOpened;

	partial void OnSheetChanged(string value)
	{
		if (value.Length > 0)
			SheetOpened?.Invoke(value);
	}

	public IReadOnlyList<VoiceChoice> VoiceChoices => IsVoiced ? BookVoice.Platform?.Voices() ?? [] : recordedVoices ?? [];

	public VoiceChoice? CurrentVoice
	{
		get => VoiceChoices.FirstOrDefault(v => v.Id == (IsVoiced ? voicedSource?.VoiceId : recordedVoice));
		set
		{
			if (!IsVoiced)
			{
				if (value is null || recordedVoices is null || value.Id == recordedVoice)
					return;
				recordedVoice = value.Id;
				LogEvent("voice", detail: value.Name);
				OnPropertyChanged();
				RecordedVoiceChosen?.Invoke(value);
				return;
			}
			if (value is null || voicedSource is null || value.Id == voicedSource.VoiceId)
				return;
			voicedSource.SetVoice(value.Id);
			LogEvent("voice", detail: value.Name);
			OnPropertyChanged();
			VoiceChanged?.Invoke(value);
		}
	}
}
