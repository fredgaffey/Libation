using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibationMobile.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace LibationMobile.ViewModels;

/// <summary>A place to go back to: what it was, when, and where in the book.</summary>
/// <param name="label">What happened there, as "Started 11:06 pm".</param>
/// <param name="place">Where in the book, as "Chapter 15 · 12:13:56".</param>
/// <param name="asleep">Where the listener probably fell asleep: lit, as the place to go back to.</param>
public class HistoryPointViewModel(string label, string place, TimeSpan position, bool asleep = false)
{
	public TimeSpan Position { get; } = position;
	public string Label { get; } = label;
	public string PlaceText { get; } = place;
	public bool IsAsleep { get; } = asleep;
}

/// <summary>
/// One sitting with this book, in a line or two: when, which chapters, how long, and its start, end, and where you
/// fell asleep, to go back to.
/// </summary>
public class HistorySessionViewModel
{
	/// <summary>"11:06 pm – 12:15 am".</summary>
	public string TimeText { get; }
	/// <summary>The chapters it went through, or the book times without chapters.</summary>
	public string PlaceText { get; }
	/// <summary>"1 h 9 min at 3.6×".</summary>
	public string DetailText { get; }
	public bool IsCurrent { get; }
	/// <summary>Heard in another app, as the Audible app: only where it started and ended are known, not how it went.</summary>
	public bool IsElsewhere { get; }
	/// <summary>Started, stopped, and asleep if it was: newest first, so the place to go back to comes first.</summary>
	public IReadOnlyList<HistoryPointViewModel> Points { get; }
	/// <summary>When it ended, for putting sessions here and elsewhere in order.</summary>
	public DateTimeOffset SortTime { get; }
	/// <summary>The day it started, for grouping.</summary>
	public DateTime Day { get; }

	public HistorySessionViewModel(ElsewhereListening elsewhere, Func<TimeSpan, string> place, Func<TimeSpan, string> chapter)
	{
		SortTime = elsewhere.At;
		Day = elsewhere.At.ToLocalTime().Date;
		TimeText = $"By {Clock(elsewhere.At)}";
		PlaceText = Span(elsewhere.From, elsewhere.To, chapter);
		DetailText = $"In the Audible app · {LogEntryViewModel.Describe(elsewhere.To - elsewhere.From)} of the book";
		IsElsewhere = true;
		Points = [new("Stopped there", place(elsewhere.To), elsewhere.To), new("Started there", place(elsewhere.From), elsewhere.From)];
	}

	public HistorySessionViewModel(ListeningSession session, bool isCurrent, Func<TimeSpan, string> place, Func<TimeSpan, string> chapter)
	{
		SortTime = session.Started;
		Day = session.Started.ToLocalTime().Date;
		IsCurrent = isCurrent;
		TimeText = $"{Clock(session.Started)} – {(isCurrent ? "now" : Clock(session.Ended))}";
		PlaceText = Span(session.From, session.To, chapter);
		DetailText = session.SpentSeconds < 60 ? $"Just started, at {session.Speed:0.0}×" : $"{LogEntryViewModel.Describe(TimeSpan.FromSeconds(session.SpentSeconds))} at {session.Speed:0.0}×";

		var points = new List<HistoryPointViewModel>();
		if (session.AsleepAt is DateTimeOffset asleepAt && session.AsleepPosition is TimeSpan asleepPosition)
			points.Add(new($"Asleep about {Clock(asleepAt)}", place(asleepPosition), asleepPosition, asleep: true));
		if (!isCurrent)
			points.Add(new($"Stopped {Clock(session.Ended)}", place(session.To), session.To));
		points.Add(new($"Started {Clock(session.Started)}", place(session.From), session.From));
		Points = points;
	}

	internal static string Clock(DateTimeOffset at) => at.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);

	internal static string DayText(DateTime day)
		=> day == DateTime.Today ? "Today" : day == DateTime.Today.AddDays(-1) ? "Yesterday" : day.ToString("dddd d MMMM", CultureInfo.CurrentCulture);

	/// <summary>"Chapter 15 → Chapter 19", or the times when it stayed in one chapter or the book has none.</summary>
	private static string Span(TimeSpan from, TimeSpan to, Func<TimeSpan, string> chapter)
	{
		var (first, last) = (chapter(from), chapter(to));
		if (first.Length == 0)
			return $"{NowPlayingViewModel.FormatTime(from)} → {NowPlayingViewModel.FormatTime(to)}";
		return first == last ? first : $"{first} → {last}";
	}
}

/// <summary>A day's sessions, under its name.</summary>
public record HistoryDayViewModel(string DayText, IReadOnlyList<HistorySessionViewModel> Sessions);

/// <summary>
/// This book's listening history: each sitting by day, with where it started, stopped, and where you fell asleep; and
/// "where was I at 1:30?", for when the headphones paused long after you dozed off.
/// </summary>
public partial class NowPlayingViewModel
{
	/// <summary>How often a session notes where it is, and saves itself in case the app is closed before it ends.</summary>
	private static readonly TimeSpan MarkInterval = TimeSpan.FromMinutes(5);
	private readonly List<ListeningMark> sessionMarks = [];
	private DateTimeOffset nextMark;

	[ObservableProperty]
	private bool isHistoryOpen;

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasHistory))]
	private IReadOnlyList<HistoryDayViewModel> history = [];

	public bool HasHistory => History.Count > 0;

	/// <summary>The time of day you remember, for <see cref="FoundPlace"/>.</summary>
	[ObservableProperty]
	private TimeSpan? findTime;

	/// <summary>What was found at <see cref="FindTime"/>, in words.</summary>
	[ObservableProperty]
	private string foundText = "";

	/// <summary>Where the book was at <see cref="FindTime"/>, to go to; null if it was not listened to then.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasFoundPlace))]
	private HistoryPointViewModel? foundPlace;

	public bool HasFoundPlace => FoundPlace is not null;

	partial void OnFindTimeChanged(TimeSpan? value) => FindPlace();

	[RelayCommand]
	private void ShowHistory()
	{
		RefreshHistory();
		// Start the clock near the last sitting's end, which is when the headphones paused after you dozed off.
		var sessions = BookSessions();
		var last = sessions.MaxBy(s => s.Ended);
		var start = last?.AsleepAt ?? last?.Ended;
		FindTime = start is DateTimeOffset at ? new TimeSpan(at.ToLocalTime().Hour, at.ToLocalTime().Minute, 0) : null;
		FindPlace();
		IsHistoryOpen = true;
		// A watch's sleep reaches Apple Health after it syncs: look again, and show any place it finds.
		if (settings.UseHealthSleep && log is { } l && ListeningContext.Platform is { } context)
			_ = System.Threading.Tasks.Task.Run(async () =>
			{
				if (await SleepFinder.RefineAsync(l, context) > 0)
					Avalonia.Threading.Dispatcher.UIThread.Post(RefreshHistory);
			});
	}

	[RelayCommand]
	private void HideHistory() => IsHistoryOpen = false;

	/// <summary>Go back to a point in the history. Where you are now goes into the history first, so you can come back.</summary>
	[RelayCommand]
	private void JumpToHistory(HistoryPointViewModel point)
	{
		endingForJump = true;
		EndSession();
		endingForJump = false;
		seekSource = "history";
		Seek(point.Position);
		IsHistoryOpen = false;
	}

	[RelayCommand]
	private void GoToFoundPlace()
	{
		if (FoundPlace is { } place)
			JumpToHistory(place);
	}

	/// <summary>This book's sessions as saved, with the one under way.</summary>
	private List<ListeningSession> BookSessions()
	{
		var sessions = (log?.Sessions ?? []).Where(s => s.BookId == Book.Id && s.Started != sessionStarted).ToList();
		if (CurrentSession() is { } current)
			sessions.Add(current);
		return sessions;
	}

	private void FindPlace()
	{
		if (FindTime is not TimeSpan time)
		{
			FoundPlace = null;
			FoundText = "";
			return;
		}
		var found = ListeningLog.PlaceAt(BookSessions(), time, DateTimeOffset.Now);
		var asked = DateTime.Today.Add(time).ToString("t", CultureInfo.CurrentCulture);
		if (found is null)
		{
			FoundPlace = null;
			FoundText = $"You weren't listening to this book around {asked} in the last two weeks.";
			return;
		}
		var day = NightText(found.At.ToLocalTime());
		FoundText = found.WasPlaying
			? $"At {asked} {day} you were at {PlaceText(found.Position)}."
			: $"At {asked} {day} it had stopped, at {HistorySessionViewModel.Clock(found.StoppedAt)}, at {PlaceText(found.Position)}.";
		FoundPlace = new HistoryPointViewModel($"At {asked}", PlaceText(found.Position), found.Position);
	}

	/// <summary>"last night" for the small hours or the evening just gone, as people say it; else the day.</summary>
	private static string NightText(DateTimeOffset at)
	{
		var date = at.Date;
		var lastNight = (date == DateTime.Today && at.Hour < 6 && DateTime.Now.Hour >= 6)
			|| (date == DateTime.Today.AddDays(-1) && at.Hour >= 18);
		if (lastNight)
			return "last night";
		var text = HistorySessionViewModel.DayText(date);
		return text is "Today" or "Yesterday" ? text.ToLowerInvariant() : $"on {text}";
	}

	/// <summary>"Chapter 15 · 12:13:56", or just the time in a book without chapters.</summary>
	private string PlaceText(TimeSpan position)
		=> ChapterName(position) is { Length: > 0 } chapter ? $"{chapter} · {FormatTime(position)}" : FormatTime(position);

	/// <summary>The chapter's title at <paramref name="position"/>; empty in a book without chapters.</summary>
	private string ChapterName(TimeSpan position)
		=> HasChapters && ChapterRows.LastOrDefault(r => r.Chapter.StartOffset <= position) is { } row ? row.Title : "";

	private void RefreshHistory()
	{
		var sessions = ListeningLog.Joined((log?.Sessions ?? []).Where(s => s.BookId == Book.Id && s.Started != sessionStarted), SessionResumeGap)
			.Select(s => new HistorySessionViewModel(s, isCurrent: false, PlaceText, ChapterName))
			.Concat((log?.Elsewhere ?? []).Where(e => e.BookId == Book.Id).Select(e => new HistorySessionViewModel(e, PlaceText, ChapterName)));
		if (CurrentSession() is { } current)
			sessions = sessions.Append(new HistorySessionViewModel(current, isCurrent: true, PlaceText, ChapterName));
		History = sessions
			.OrderByDescending(s => s.SortTime)
			.GroupBy(s => s.Day)
			.Select(g => new HistoryDayViewModel(HistorySessionViewModel.DayText(g.Key), g.ToList()))
			.ToList();
	}

	/// <summary>The session under way, as it stands now. Null when not listening.</summary>
	private ListeningSession? CurrentSession()
		=> sessionStarted is DateTimeOffset started
			? new ListeningSession(Book.Id, Title, started, DateTimeOffset.Now, sessionFrom, Position,
				sessionBookTime.TotalSeconds, sessionSpent.TotalSeconds, (float)Speed, sessionMarks.ToList(),
				sessionSyllables > 0 ? Math.Round(sessionSyllables) : null)
			: null;

	private void StartMarks()
	{
		sessionMarks.Clear();
		nextMark = DateTimeOffset.Now + MarkInterval;
	}

	/// <summary>Every few minutes of a session: note the place, and save the session so far.</summary>
	private void MarkIfDue()
	{
		var now = DateTimeOffset.Now;
		if (sessionStarted is null || now < nextMark)
			return;
		nextMark = now + MarkInterval;
		sessionMarks.Add(new ListeningMark(now, Position));
		if (CurrentSession() is { } session)
			log?.Add(session);
	}
}
