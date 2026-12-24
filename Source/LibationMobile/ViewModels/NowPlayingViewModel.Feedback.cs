using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibationMobile.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LibationMobile.ViewModels;

/// <summary>A note in the feedback sheet's list.</summary>
public record FeedbackRow(FeedbackNote Note, string Place, string Text);

/// <summary>
/// Feedback on the book for its next version (Services/FeedbackNotes.cs): the note button takes the place at once and
/// pauses; the sheet's text box is for typing or the keyboard's dictation. Closing the sheet plays on if it was playing.
/// </summary>
public partial class NowPlayingViewModel
{
	/// <summary>The recorded voice playing, for a book from Fred's server (set by the main view model); else the narrator is used.</summary>
	public string? PlayingVoiceId { get; set; }

	public bool IsFeedbackSheet => Sheet == "feedback";

	/// <summary>The note being written: a new one with its place taken at the tap, or one opened from the list to edit.</summary>
	private FeedbackNote? draft;
	private bool playAfterFeedback;

	[ObservableProperty]
	private string feedbackText = "";

	[ObservableProperty]
	private string feedbackPlace = "";

	[ObservableProperty]
	private IReadOnlyList<FeedbackRow> feedbackRows = [];

	public bool HasFeedbackRows => FeedbackRows.Count > 0;

	partial void OnFeedbackRowsChanged(IReadOnlyList<FeedbackRow> value) => OnPropertyChanged(nameof(HasFeedbackRows));

	/// <summary>The note button: the place now, before any typing, and a pause so nothing more goes by meanwhile.</summary>
	[RelayCommand]
	private void StartFeedback()
	{
		var at = Position;
		var chapter = CurrentChapter;
		draft = new FeedbackNote(Guid.NewGuid().ToString("N")[..12], DateTimeOffset.Now, Book.Id, Book.Title, Path.GetFileName(Book.Path),
			PlayingVoiceId ?? Book.Narrator, at.TotalSeconds, chapter?.Title, chapter is null ? null : Math.Max(0, (at - chapter.StartOffset).TotalSeconds),
			Speed, "") { Page = PdfSpot?.Printed, PdfPage = PdfSpot?.PdfPage, PagePosition = PdfSpot?.Fraction };
		FeedbackText = "";
		FeedbackPlace = PlaceText(draft);
		playAfterFeedback = IsPlaying;
		if (IsPlaying)
			PlayPause();
		FeedbackRows = Rows();
		Sheet = "feedback";
	}

	/// <summary>Open a note from the list to change it: it keeps its place.</summary>
	[RelayCommand]
	private void EditFeedback(FeedbackRow row)
	{
		draft = row.Note;
		FeedbackText = row.Note.Text;
		FeedbackPlace = PlaceText(row.Note) + " (editing)";
	}

	[RelayCommand]
	private void DeleteFeedback(FeedbackRow row)
	{
		FeedbackNotes.Current?.Delete(row.Note.Id);
		if (draft?.Id == row.Note.Id)
			StartNewDraftAtSamePlace();
		FeedbackRows = Rows();
	}

	[RelayCommand]
	private void SaveFeedback()
	{
		var text = FeedbackText.Trim();
		if (draft is not null && text.Length > 0 && FeedbackNotes.Current is { } notes)
		{
			notes.Save(draft with { Text = text });
			ShowStatus($"Note saved at {FormatTime(TimeSpan.FromSeconds(draft.Position))}.");
		}
		Sheet = "";
	}

	private void StartNewDraftAtSamePlace()
	{
		if (draft is null)
			return;
		draft = draft with { Id = Guid.NewGuid().ToString("N")[..12], Text = "", Edited = null };
		FeedbackText = "";
		FeedbackPlace = PlaceText(draft);
	}

	/// <summary>The sheet closed (saved, or tapped away): carry on playing if it was.</summary>
	private void FeedbackSheetClosed()
	{
		draft = null;
		if (playAfterFeedback && !IsPlaying)
			PlayPause();
		playAfterFeedback = false;
	}

	private IReadOnlyList<FeedbackRow> Rows()
		=> (FeedbackNotes.Current?.For(Book.Id) ?? []).Select(n => new FeedbackRow(n, PlaceText(n), n.Text)).ToList();

	private static string PlaceText(FeedbackNote n)
	{
		var at = FormatTime(TimeSpan.FromSeconds(n.Position));
		if (n.Page is { } page && page >= 1)
			at += $" · page {page}";
		return n.Chapter is { } chapter ? $"{at} · {chapter} · {n.Speed:0.#}×" : $"{at} · {n.Speed:0.#}×";
	}
}
