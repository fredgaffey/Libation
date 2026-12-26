using AudibleApi;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibationMobile.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace LibationMobile.ViewModels;

public enum Page
{
	SignIn,
	Browser,
	Library,
	Podcasts,
	Downloads,
	NowPlaying,
	Settings,
	Details,
	Log
}

/// <summary>A heading in the Downloads tab.</summary>
public record DownloadsHeading(string Text);

/// <summary>Amazon's sign-in page, shown in the app. Completed with the URL Amazon redirects to after sign-in, or null if cancelled.</summary>
public class LoginRequest(string url, CookieCollection? cookies)
{
	private readonly TaskCompletionSource<string?> completion = new();

	public string Url { get; } = url;
	public CookieCollection? Cookies { get; } = cookies;
	public string UserAgent => DeviceRegistrationProfile.Default.UserAgent;
	public Task<string?> Result => completion.Task;

	public void Complete(string? responseUrl) => completion.TrySetResult(responseUrl);
}

/// <summary>App shell: which page is showing, the Audible account, and the book loaded for playback.</summary>
public partial class MainViewModel : ObservableObject, ILoginChoiceEager
{
	private readonly MobileSettings settings;
	private readonly AudibleAccount account;
	private readonly AudibleAnnotations annotations;
	private readonly LocalAnnotations localAnnotations;

	public LibraryViewModel Library { get; }
	public IReadOnlyList<string> RegionNames { get; } = AudibleAccount.Regions.Select(r => r.DisplayName).ToList();

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsSignInPage), nameof(IsBrowserPage), nameof(IsLibraryPage), nameof(IsNowPlayingPage), nameof(IsSettingsPage), nameof(IsDetailsPage), nameof(IsLogPage), nameof(ShowMiniPlayer),
		nameof(IsPodcastsPage), nameof(IsDownloadsPage), nameof(IsTabPage))]
	private Page currentPage = Page.Library;

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(ShowMiniPlayer))]
	private NowPlayingViewModel? nowPlaying;

	[ObservableProperty]
	private LoginRequest? login;

	[ObservableProperty]
	private int selectedRegionIndex;

	[ObservableProperty]
	private bool isSigningIn;

	[ObservableProperty]
	private string? error;

	/// <summary>
	/// Every error shown, one line each, so one seen on the phone can be read later from errors.log. Started afresh past
	/// a few thousand lines.
	/// </summary>
	private readonly string errorLog;

	partial void OnErrorChanged(string? value)
	{
		if (value is not null)
			LogError(value);
	}

	/// <summary>Add a line to errors.log, which is read off the phone when something went wrong.</summary>
	private void LogError(string value)
	{
		RemoteLog.Add("error", value);
		try
		{
			if (new FileInfo(errorLog) is { Exists: true, Length: > 256 * 1024 })
				File.Delete(errorLog);
			File.AppendAllText(errorLog, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}\t{value.ReplaceLineEndings(" ")}\n");
		}
		catch (IOException)
		{
		}
	}

	public bool IsSignInPage => CurrentPage == Page.SignIn;
	public bool IsBrowserPage => CurrentPage == Page.Browser;
	public bool IsLibraryPage => CurrentPage == Page.Library;
	public bool IsPodcastsPage => CurrentPage == Page.Podcasts;
	public bool IsDownloadsPage => CurrentPage == Page.Downloads;
	/// <summary>One of the three tabs, which show the tab bar and the mini player.</summary>
	public bool IsTabPage => CurrentPage is Page.Library or Page.Podcasts or Page.Downloads;
	public bool IsNowPlayingPage => CurrentPage == Page.NowPlaying;
	public bool IsSettingsPage => CurrentPage == Page.Settings;
	public bool IsDetailsPage => CurrentPage == Page.Details;
	public bool IsLogPage => CurrentPage == Page.Log;

	private readonly ListeningLog listeningLog;
	public ListeningLogViewModel Log { get; }

	/// <summary>Where Back goes from the details and log pages: the player, if they were opened from it.</summary>
	private Page returnPage = Page.Library;

	[RelayCommand]
	private void ShowLog()
	{
		returnPage = CurrentPage == Page.Settings ? Page.Settings : Page.Library;
		Log.Refresh();
		CurrentPage = Page.Log;
	}

	/// <summary>The details page for the book playing, from the player's top bar.</summary>
	[RelayCommand]
	private void ShowPlayingDetails()
	{
		if (NowPlaying is null || Library.Find(NowPlaying.Book.Id) is not { } item)
			return;
		ShowDetails(item);
	}

	/// <summary>The book whose details page is open.</summary>
	[ObservableProperty]
	private BookDetailsViewModel? details;

	/// <summary>Opens a web address outside the app. Set by the view, which knows the window.</summary>
	public Func<Uri, Task>? OpenUri { get; set; }

	private readonly AudibleSeries store;

	[RelayCommand]
	private void ShowDetails(BookItemViewModel item)
	{
		// Moving between books in a series keeps the way back to where the details were first opened.
		if (CurrentPage != Page.Details)
			returnPage = CurrentPage == Page.NowPlaying ? Page.NowPlaying : Page.Library;
		Details = new BookDetailsViewModel(item, store, Library, Transcripts);
		CurrentPage = Page.Details;
	}

	/// <summary>A book in a series: show it if it is in the library, or open its store page if not.</summary>
	[RelayCommand]
	private async Task OpenSeriesBook(SeriesRowViewModel row)
	{
		if (row.Owned is { } owned)
		{
			if (!row.IsCurrent)
				ShowDetails(owned);
		}
		else if (OpenUri is not null)
			await OpenUri(store.StorePage(row.Book.Asin));
	}

	/// <summary>Open the PDF that comes with the book on the details page, where it can be read and saved.</summary>
	[RelayCommand]
	private Task OpenPdf() => Details is { } details ? OpenBookPdf(details.Item) : Task.CompletedTask;

	/// <summary>
	/// A book's companion PDF (maps, tables, figures), downloaded the first time and kept, shown in the app's own
	/// viewer. Where there is no viewer, as on Android for now, Audible's link is opened instead.
	/// </summary>
	[RelayCommand]
	private async Task OpenBookPdf(BookItemViewModel item)
	{
		void Say(string? text)
		{
			if (Details is { } details && details.Item == item)
				details.Message = text;
			else
				Library.Message = text;
		}
		var asin = item.Book.Asin;
		try
		{
			if (DocumentViewer.Platform is not { } viewer)
			{
				if (OpenUri is not null)
					await OpenUri(await store.GetPdfLinkAsync(asin));
				return;
			}
			if (!pdfs.Has(asin))
				Say("Downloading the PDF…");
			var path = await pdfs.EnsureAsync(asin);
			Say(null);
			viewer.Show(path, item.Title);
		}
		catch (Exception ex)
		{
			Say($"The PDF could not be opened: {ex.Explain()}");
		}
	}

	private readonly BookPdfs pdfs;
	/// <summary>Books hosted as chapter files, listed in My Books (Services/RemoteBooks.cs).</summary>
	private readonly RemoteBooks remoteBooks;
	/// <summary>Books transcribed on the device, for the details page.</summary>
	public TranscriptJobs Transcripts { get; }
	public Experiments Experiments { get; }
	public ListeningEvents Events { get; }

	/// <summary>Play the book on the details page: from Audible as it plays, if it is not on the device.</summary>
	[RelayCommand]
	private async Task OpenDetailsBook()
	{
		if (Details is not null)
			await OpenBook(Details.Item);
	}
	public SettingsViewModel Settings { get; }

	/// <summary>Settings → Debug, once debug mode is on.</summary>
	public DebugViewModel Debug { get; }
	public bool ShowMiniPlayer => NowPlaying is not null && IsTabPage;
	public string AccountText => $"Audible {AudibleAccount.DisplayNameOf(settings.RegionName)}";

	/// <summary>
	/// An account exported from Libation desktop and copied into the app's data folder from the computer (with
	/// <c>xcrun devicectl device copy to</c>): signed in with at the next start, then deleted.
	/// </summary>
	private readonly string accountDrop;

	public MainViewModel(string dataDirectory)
	{
		StartupLog.WriteTo(dataDirectory);
		accountDrop = Path.Combine(dataDirectory, "account-import.json");
		errorLog = Path.Combine(dataDirectory, "errors.log");
		settings = new MobileSettings(Path.Combine(dataDirectory, "settings.json"));
		StartupLog.Mark("settings");
		account = new AudibleAccount(Path.Combine(dataDirectory, "audible-identity.json"), settings);
		annotations = new AudibleAnnotations(account, settings);
		store = new AudibleSeries(account);
		pdfs = new BookPdfs(dataDirectory, store);
		Experiments = new Experiments(dataDirectory);
		Events = new ListeningEvents(dataDirectory);
		StartupLog.Mark("experiments");
		Settings = new SettingsViewModel(settings, () => { NowPlaying?.SettingsChanged(); SyncBookServer(foreground: true); }, speed => { if (NowPlaying is { } np) np.Speed = speed; })
		{
			currentSpeed = () => (float)(NowPlaying?.Speed ?? settings.Speed)
		};
		// The phone tests use a minute of the book that is open, else of any downloaded one.
		string? TestBook() => Environment.GetEnvironmentVariable("LIBATION_TEST_BOOK") is { Length: > 0 } given ? given
			: NowPlaying?.Book.Path is { } open && File.Exists(open) ? open
			: Library?.AllDownloaded().Select(b => Library.BookPath(b.Book.Asin)).FirstOrDefault(File.Exists);
		PhoneTests.BookPath = TestBook;
		PhoneTests.Books = () => Library?.AllDownloaded()
			.Select(b => (b.Book.Asin, b.Title, Library.BookPath(b.Book.Asin), b.Book.Length))
			.Where(b => File.Exists(b.Item3)).ToList() ?? [];
		RemoteLog.QuickCommands = () => settings.DebugMode;
		RemoteLog.AppCommands["subscribe"] = url => Podcasts.SubscribeByUrlAsync(url);
		RemoteLog.AppCommands["add-book"] = url => remoteBooks.AddAsync(url);
		PhoneTests.IsListening = () => NowPlaying?.IsPlaying == true;
		RemoteLog.AppCommands["download"] = count => Library.DownloadMoreAsync(count);
		RemoteLog.AppCommands["not-recent"] = ids => Task.FromResult(Library.MarkNotRecent(ids));
		RemoteLog.AppCommands["stay-awake"] = on => Task.FromResult(StayAwake.Command(on));
		BookServer.Books = () => Library?.AllDownloaded()
			.Select(b => (b.Book.Asin, b.Title, (string?)b.Author, b.Book.Length, Library.BookPath(b.Book.Asin)))
			.Where(b => File.Exists(b.Item5))
			// A book given by path for tests (simulator runs), as for the phone tests.
			.Concat(Environment.GetEnvironmentVariable("LIBATION_TEST_BOOK") is { Length: > 0 } test && File.Exists(test)
				? [("TEST", "Test book", (string?)null, TimeSpan.Zero, test)] : [])
			.ToList() ?? [];
		Debug = new DebugViewModel(settings, TestBook, () => { if (NowPlaying is { IsPlaying: true } np) np.PlayPause(); });
		localAnnotations = new LocalAnnotations(Path.Combine(dataDirectory, "annotations.json"));
		listeningLog = new ListeningLog(Path.Combine(dataDirectory, "listening-log.json"));
		StartupLog.Mark("listening log");
		// Last night's sleep, if a watch has synced it to Apple Health since: where in each book it began.
		if (settings.UseHealthSleep && ListeningContext.Platform is { } sleepContext)
		{
			var logForSleep = listeningLog;
			_ = Task.Run(async () =>
			{
				await SleepFinder.RefineAsync(logForSleep, sleepContext);
				// Auto-pause's hours follow the listener's usual sleep until they set their own.
				if (!settings.AutoPauseHoursChosen && await SleepFinder.UsualSleepAsync(sleepContext) is { } usual)
				{
					settings.AutoPauseFromMinute = usual.From;
					settings.AutoPauseUntilMinute = usual.Until;
				}
			});
		}
		var catalogForLog = (LibraryViewModel?)null;
		Log = new ListeningLogViewModel(listeningLog, new AudibleStats(account, dataDirectory),
			asin => catalogForLog?.Find(asin));
		Log.Experiments = Experiments;
		Log.Events = Events;
		Log.Profiles = () => settings.Profiles;
		Log.AudibleAppSpeed = () => settings.AudibleAppSpeed;
		Log.SetAudibleAppSpeed = speed => settings.AudibleAppSpeed = (float)speed;
		Log.BookHours = asin => catalogForLog?.Find(asin) is { } found && found.Book.Length > TimeSpan.Zero ? found.Book.Length.TotalHours : null;
		Settings.TimeBreakdown = Log.Breakdown;
		if (ListeningContext.Platform is { } headContext)
			headContext.UseHead = settings.UseHeadMovement;
		Settings.ListeningLog = listeningLog;
		var catalog = new LibraryCatalog(dataDirectory);
		Transcripts = new TranscriptJobs(new BookTranscripts(dataDirectory), catalog.BookPath);
		Library = new LibraryViewModel(catalog, account, new BookDownloader(catalog, settings), settings, annotations, listeningLog, pdfs);
		SetUpArchive(dataDirectory);
		FeedbackNotes.Current = new FeedbackNotes(dataDirectory);
		FeedbackNotes.Current.Start();
		remoteBooks = new RemoteBooks(dataDirectory);
		Library.Remote = remoteBooks;
		remoteBooks.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
		{
			Library.RefreshRemote();
			_ = SwitchRemoteToDownloadAsync();
			_ = ShowRemoteCoverAsync();
		});
		// add-book again brings a book back from the Archive, as FROM-APP-AGENT.md Update 8 says.
		remoteBooks.Added += asin => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
		{
			if (!archivedBooks.Contains(asin))
				return;
			archivedBooks.Remove(asin);
			Console.WriteLine($"Remote book {asin}: added again, so back from the Archive");
			Library.RefreshRemote();
		});
		remoteBooks.ResumeAll();
		Library.RefreshRemote();
		Library.RemoteVoiceDownloadRequested += item => ShowVoicePicker(item.Book.Asin, item.Title, downloads: true);
		catalogForLog = Library;
		StartupLog.Mark("library model");
		Podcasts = new PodcastsViewModel(new PodcastLibrary(dataDirectory), settings);
		Podcasts.PlayRequested += row => _ = PlayEpisodeAsync(row);
		Podcasts.DownloadsChanged += RefreshDownloads;
		Podcasts.DownloadsChanged += RefreshPlayableBooks;
		StartVoiced(dataDirectory);
		StartupLog.Mark("podcasts and voiced");
		Library.DownloadFinished += item => _ = SwitchToDownloadAsync(item);
		Library.PropertyChanged += (_, e) =>
		{
			if (e.PropertyName != nameof(LibraryViewModel.Books))
				return;
			if (IsDownloadsPage)
				RefreshDownloads();
			RefreshPlayableBooks();
		};
		// The refresh button refreshes everything Audible holds, including the loaded book's position and bookmarks.
		Library.SyncCommand.PropertyChanged += (_, e) =>
		{
			if (e.PropertyName == nameof(Library.SyncCommand.IsRunning) && !Library.SyncCommand.IsRunning)
				NowPlaying?.RefreshFromAudible();
		};
		SelectedRegionIndex = Math.Max(0, AudibleAccount.Regions.ToList().FindIndex(r => r.Name == "us"));
	}

	public async Task InitializeAsync()
	{
		SyncBookServer(foreground: true);
		_ = Podcasts.RefreshQuietlyAsync();
		if (File.Exists(accountDrop))
		{
			try
			{
				await account.ImportAsync(await File.ReadAllTextAsync(accountDrop));
				OnPropertyChanged(nameof(AccountText));
			}
			catch (Exception ex)
			{
				Console.WriteLine($"Account import from the computer failed: {ex}");
				Error = $"The account copied from your computer could not be imported: {ex.Explain()}";
			}
			finally
			{
				// Sign-in tokens in plain text: not left lying about, whether or not they worked.
				File.Delete(accountDrop);
			}
		}

		// Debug builds: LIBATION_TEST_LIBRARY shows the library as saved (library.json) without an account, so a
		// simulator can lay its rows beside My Books ones.
		var testLibrary = false;
#if DEBUG
		testLibrary = Environment.GetEnvironmentVariable("LIBATION_TEST_LIBRARY") == "1";
#endif
		if (!account.IsSignedIn && !testLibrary)
		{
			CurrentPage = Page.SignIn;
			StartupLog.Finish("sign-in page");
			return;
		}

		await Library.LoadAsync();
		StartupLog.Mark("library");
		SharedDocuments.Handle(OpenSharedDocument);
		SharedLinks.Handle(shared => _ = OpenSharedPodcastAsync(shared));
		RemoteLog.UpdateAvailable += info => Dispatcher.UIThread.Post(() => OfferUpdate(info));

		// A book asked for on the widget or by Siri, which may be what started the app.
		if (HomeWidget.Platform is { } widget)
		{
			widget.OpenRequested += (id, play) => Dispatcher.UIThread.Post(() => OpenFromWidget(id, play));
			RefreshPlayableBooks();
			if (widget.TakePendingOpen() is { } pending)
			{
				OpenFromWidget(pending.Id, pending.Play);
				StartupLog.Finish("opened from widget");
				return;
			}
		}

#if DEBUG
		// Tests on the real phone while another app plays: no book loaded, so nothing here touches the audio.
		if (Environment.GetEnvironmentVariable("LIBATION_NO_RESTORE") is { Length: > 0 })
		{
			StartupLog.Finish("no restore");
			return;
		}
#endif
		// Put the last book back in the mini player, paused, so one tap resumes it.
		if (Library.Find(settings.LastBookId) is { IsDownloaded: true } last)
			await LoadAsync(last, showNowPlaying: false);
		else if (Podcasts.FindDownloaded(settings.LastBookId) is { } lastEpisode)
			await LoadEpisodeAsync(lastEpisode, showNowPlaying: false);
		else if (voiced.Find(settings.LastBookId) is { } lastVoiced)
			await LoadVoicedAsync(lastVoiced, showNowPlaying: false);
		StartupLog.Finish("last book");
	}

	/// <summary>Shows a book in the player, and plays it if asked (Siri's "play Dune"); a recent book on the widget only opens.</summary>
	private async void OpenFromWidget(string bookId, bool play)
	{
		var opened = NowPlaying?.Book.Id == bookId
			|| Library.Find(bookId) is { IsDownloaded: true } item && await LoadAsync(item, showNowPlaying: true)
			|| Podcasts.FindDownloaded(bookId) is { } episode && await LoadEpisodeAsync(episode, showNowPlaying: true);
		if (!opened)
			return;
		CurrentPage = Page.NowPlaying;
		if (play && NowPlaying is { IsPlaying: false } np)
			np.PlayPause();
	}

	/// <summary>
	/// Tell Siri which books can be played, last listened first: downloaded audiobooks and podcast episodes. Kept up to
	/// date as books are downloaded, removed and played.
	/// </summary>
	private void RefreshPlayableBooks()
	{
		if (HomeWidget.Platform is not { } widget)
			return;
		var books = Library.AllDownloaded().Where(b => b.IsDownloaded).Select(b => (Book: new PlayableBook(b.Book.Asin, b.Title, b.Author), At: settings.GetPositionTime(b.Book.Asin)));
		var episodes = Podcasts.DownloadedRows().Select(e => (Book: new PlayableBook(e.Episode.Id, e.Title, e.ShowTitle), At: settings.GetPositionTime(e.Episode.Id)));
		widget.ShowBooks(books.Concat(episodes)
			.OrderByDescending(b => b.Book.Id == settings.LastBookId)
			.ThenByDescending(b => b.At ?? DateTimeOffset.MinValue)
			.Select(b => b.Book)
			.ToList());
	}

	#region Sign in

	[RelayCommand]
	private async Task SignIn()
	{
		Error = null;
		IsSigningIn = true;
		try
		{
			await account.SignInAsync(AudibleAccount.Regions[SelectedRegionIndex].Name, this);
			OnPropertyChanged(nameof(AccountText));
			CurrentPage = Page.Library;
			await Library.LoadAsync();
		}
		catch (OperationCanceledException)
		{
			CurrentPage = Page.SignIn;
		}
		catch (Exception ex)
		{
			CurrentPage = Page.SignIn;
			Error = $"Sign-in did not complete: {ex.Explain()}";
		}
		finally
		{
			IsSigningIn = false;
			Login = null;
		}
	}

	/// <summary>Called by AudibleApi with Amazon's sign-in page. Shows it in the app and waits for the user to finish.</summary>
	async Task<string?> ILoginChoiceEager.StartAsync(ChoiceIn choiceIn)
	{
		var request = new LoginRequest(choiceIn.LoginUrl, choiceIn.SignInCookies);
		await Dispatcher.UIThread.InvokeAsync(() =>
		{
			Login = request;
			CurrentPage = Page.Browser;
		});
		return await request.Result;
	}

	[RelayCommand]
	private void CancelSignIn() => Login?.Complete(null);

	[ObservableProperty]
	private bool showImport;

	/// <summary>An account export pasted from Libation desktop.</summary>
	[ObservableProperty]
	private string? importText;

	[RelayCommand]
	private void ToggleImport() => ShowImport = !ShowImport;

	[RelayCommand]
	private Task ImportAccount() => ImportAccountAsync(ImportText);

	public async Task ImportAccountAsync(string? exportJson)
	{
		if (string.IsNullOrWhiteSpace(exportJson))
		{
			Error = "Paste the account export from Libation on your computer first.";
			return;
		}

		Error = null;
		IsSigningIn = true;
		try
		{
			await account.ImportAsync(exportJson);
			ImportText = null;
			ShowImport = false;
			OnPropertyChanged(nameof(AccountText));
			CurrentPage = Page.Library;
			await Library.LoadAsync();
		}
		catch (InvalidDataException ex)
		{
			Error = ex.Message;
		}
		catch (Exception ex)
		{
			Console.WriteLine($"Account import failed: {ex}");
			Error = $"The account could not be imported: {ex.Explain()}";
		}
		finally
		{
			IsSigningIn = false;
		}
	}

	[RelayCommand]
	private void ShowSettings()
	{
		Settings.OpenPageCommand.Execute("");
		Settings.RefreshTimeSaved();
		CurrentPage = Page.Settings;
	}

	/// <summary>The account as a file Libation desktop can import (Settings > Accounts > Import).</summary>
	public Task<string> ExportAccountAsync() => account.ExportAsync();

	[RelayCommand]
	private void SignOut()
	{
		// A book still opening is not wanted either.
		playersOpened++;
		NowPlaying?.Dispose();
		NowPlaying = null;
		account.SignOut();
		CurrentPage = Page.SignIn;
	}

	#endregion

	#region Library and playback

	/// <summary>Tapping a title: play it from the phone if it is there, and from Audible as it plays if not.</summary>
	[RelayCommand(AllowConcurrentExecutions = true)]
	private async Task OpenBook(BookItemViewModel item)
	{
		if (RemoteBooks.Owns(item.Book.Asin))
		{
			await OpenRemoteBook(item);
			return;
		}
		// Downloading is the download button's job.
		if (Library.IsOnPhone(item))
			await PlayDownloaded(item);
		else
			await StreamBook(item);
	}

	/// <summary>
	/// A book from Fred's own server (Services/RemoteBooks.cs). A whole-book file plays once downloaded, like an Audible
	/// download: tapping it before then starts the download. A book in chapter files plays as they arrive.
	/// </summary>
	private async Task OpenRemoteBook(BookItemViewModel item, bool show = true)
	{
		if (remoteBooks.IsSingleFile(item.Book.Asin) && remoteBooks.ToLocalBook(item.Book.Asin) is null)
		{
			// Not all here: stream it from the server as an Audible book streams, downloading meanwhile.
			remoteBooks.Download(item.Book.Asin);
			if (NowPlaying?.Book.Id != item.Book.Asin)
			{
				using var limit = new CancellationTokenSource(StreamOpenLimit);
				try
				{
					if (await OpenPlayerAsync(item.Book.Asin, async () =>
						{
							await remoteBooks.PrepareOpenAsync(item.Book.Asin, settings);
							return await NowPlayingViewModel.OpenAsync(
								await remoteBooks.ToStreamedBookAsync(item.Book.Asin, limit.Token) ?? throw new FileNotFoundException("The book's file is not listed on the server yet."),
								settings, annotations: null, localAnnotations, listeningLog);
						}, limit) is not { } streamed)
						return;
					WireRecordedVoices(streamed);
				}
				catch (Exception ex)
				{
					Error = $"{item.Title} could not be streamed: {ex.Explain()}";
					return;
				}
			}
			if (!show)
				return;
			CurrentPage = Page.NowPlaying;
			if (!NowPlaying!.IsPlaying && !NowPlaying.HasVersionNotice)
				NowPlaying.PlayPause();
			AskVoiceOnFirstPlay(item);
			return;
		}
		if (show)
		{
			await PlayDownloaded(item);
			AskVoiceOnFirstPlay(item);
		}
		else
			await LoadAsync(item, showNowPlaying: false);
	}

	/// <summary>A book in several voices played for the first time: the voice list over the player, which plays on meanwhile.</summary>
	private void AskVoiceOnFirstPlay(BookItemViewModel item)
	{
		if (NowPlaying?.Book.Id == item.Book.Asin && !remoteBooks.VoiceAsked(item.Book.Asin))
			ShowVoicePicker(item.Book.Asin, item.Title, downloads: false);
	}

	/// <summary>The voice menu for a book recorded in several voices: listed, re-read from the server when the menu opens, and chosen.</summary>
	private void WireRecordedVoices(NowPlayingViewModel player)
	{
		var asin = player.Book.Id;
		player.PlayingVoiceId = remoteBooks.PlayingVoice(asin);
		if (remoteBooks.TakeVersionNotice(asin) is { } notice)
			player.ShowVersionNotice(notice);
		void Show()
		{
			var (choices, chosen) = remoteBooks.Voices(asin);
			player.SetRecordedVoices(choices, chosen);
			// The companion PDF, its marks placed on this voice's chapters.
			if (remoteBooks.CompanionFor(asin, player.Chapters) is { } companion)
				player.SetCompanion(companion.PdfPath, companion.Marks);
			player.SetPageCounter(remoteBooks.PageCounterFor(asin, player.Duration.TotalSeconds));
		}
		Show();
		async Task RefreshAsync()
		{
			await remoteBooks.RefreshAsync(asin);
			await remoteBooks.FetchCompanionAsync(asin);
			Dispatcher.UIThread.Post(() =>
			{
				Library.RefreshRemote();
				if (NowPlaying == player)
					Show();
			});
		}
		_ = RefreshAsync();
		player.SheetOpened += sheet => { if (sheet == "speed") _ = RefreshAsync(); };
		player.RecordedVoiceChosen += voice =>
		{
			remoteBooks.SetVoice(asin, voice.Id);
			remoteBooks.MarkVoiceAsked(asin);
			if (remoteBooks.SwitchingText(asin) is { } text)
				player.Say(text);
		};
		if (remoteBooks.SwitchingText(asin) is { } downloading)
			player.Say(downloading);
	}

	/// <summary>A My Books book opened before its cover was on the phone: show the cover once it is.</summary>
	private async Task ShowRemoteCoverAsync()
	{
		if (NowPlaying is { Book.Cover: null } player && RemoteBooks.Owns(player.Book.Id)
			&& await remoteBooks.GetCoverAsync(player.Book.Id) is { } bytes && NowPlaying == player)
			player.SetCoverIfMissing(bytes);
	}

	/// <summary>
	/// A remote book's file has finished downloading: play on from it, as an Audible book being streamed does. Also when
	/// it is another voice than the one playing, which then takes over at the same chapter and fraction.
	/// </summary>
	private async Task SwitchRemoteToDownloadAsync()
	{
		if (NowPlaying is not { } current || !RemoteBooks.Owns(current.Book.Id) || Library.Find(current.Book.Id) is not { } item)
			return;
		var file = remoteBooks.ToLocalBook(current.Book.Id);
		var downloaded = file is not null && (current.IsStreamed || file.Path != current.Book.Path);
		// The voice playing was taken off the server: the first one listed takes over (streamed until it is here).
		var replaced = file is null && remoteBooks.PlayingPath(current.Book.Id) is { } playing && playing != current.Book.Path;
		if (!downloaded && !replaced)
			return;
		var wasPlaying = current.IsPlaying;
		// Saves the place in the voice that was playing, before it is moved to the new one.
		current.Dispose();
		NowPlaying = null;
		await OpenRemoteBook(item, show: false);
		// A new version with no conversion guide waits for the listener to choose where to carry on.
		if (wasPlaying && NowPlaying is { IsPlaying: false, HasVersionNotice: false } player)
			player.PlayPause();
	}

	/// <summary>
	/// Play the copy on the phone, without asking Audible for anything: going by the file, not the row, so a book being
	/// downloaded again still plays the copy it has.
	/// </summary>
	private async Task PlayDownloaded(BookItemViewModel item)
	{
		if (NowPlaying?.Book.Id != item.Book.Asin && !await LoadAsync(item, showNowPlaying: true))
			return;
		CurrentPage = Page.NowPlaying;
		if (!NowPlaying!.IsPlaying && !NowPlaying.HasVersionNotice)
			NowPlaying.PlayPause();
	}

	/// <summary>
	/// The longest a streamed book may take to open, however slowly it is still coming. Audible going quiet is given up
	/// on much sooner, after <see cref="BookStreamer.SilenceLimit"/>.
	/// </summary>
	private static readonly TimeSpan StreamOpenLimit = TimeSpan.FromMinutes(3);

	/// <summary>Play a book that is not downloaded, reading it from Audible as it plays.</summary>
	[RelayCommand(AllowConcurrentExecutions = true)]
	private async Task StreamBook(BookItemViewModel item)
	{
		// The ▶ on a row can be older than the download it now has. A remote book plays its chapters as they arrive.
		if (RemoteBooks.Owns(item.Book.Asin))
		{
			await OpenRemoteBook(item);
			return;
		}
		if (Library.IsOnPhone(item))
		{
			await PlayDownloaded(item);
			return;
		}
		if (NowPlaying?.Book.Id != item.Book.Asin)
		{
			// Audible sometimes does not answer at all: say so, rather than leave the book opening for good.
			using var limit = new CancellationTokenSource(StreamOpenLimit);
			try
			{
				if (await OpenPlayerAsync(item.Book.Asin, async () => await NowPlayingViewModel.OpenAsync(await Library.ToStreamedBookAsync(item, limit.Token), settings, annotations, localAnnotations, listeningLog), limit) is null)
					return;
			}
			catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or IOException or TimeoutException or ObjectDisposedException)
			{
				Error = $"{item.Title} could not be streamed: Audible stopped answering, or there is no signal. Downloaded books still play. ({ex.Explain()})";
				return;
			}
			catch (Exception ex)
			{
				Error = $"{item.Title} could not be streamed: {ex.Explain()}";
				return;
			}
		}
		CurrentPage = Page.NowPlaying;
		if (!NowPlaying!.IsPlaying && !NowPlaying.HasVersionNotice)
			NowPlaying.PlayPause();
	}

	/// <summary>
	/// The book being streamed has finished downloading: play on from the file. On 2026-12-01 a book kept streaming for
	/// over an hour after its download finished, and every pause for a navigation prompt skipped 8-36 s on resume.
	/// </summary>
	private async Task SwitchToDownloadAsync(BookItemViewModel item)
	{
		if (NowPlaying is not { IsStreamed: true } streaming || streaming.Book.Id != item.Book.Asin || !Library.IsOnPhone(item))
			return;
		var wasPlaying = streaming.IsPlaying;
		if (!await LoadAsync(item, showNowPlaying: false))
			return;
		if (wasPlaying && NowPlaying is { IsPlaying: false } player)
			player.PlayPause();
	}

	[RelayCommand]
	private void RemoveDownload(BookItemViewModel item)
	{
		if (NowPlaying?.Book.Id == item.Book.Asin)
		{
			NowPlaying.Dispose();
			NowPlaying = null;
		}
		Library.RemoveDownload(item);
	}

	[RelayCommand]
	private void MarkFinished(BookItemViewModel item)
	{
		// The player would otherwise carry on from where it was and save over this.
		if (NowPlaying?.Book.Id == item.Book.Asin)
		{
			NowPlaying.Dispose();
			NowPlaying = null;
		}
		Library.MarkFinished(item, finished: true);
	}

	[RelayCommand]
	private void MarkNotStarted(BookItemViewModel item)
	{
		if (NowPlaying?.Book.Id == item.Book.Asin)
		{
			NowPlaying.Dispose();
			NowPlaying = null;
		}
		Library.MarkFinished(item, finished: false);
	}

	/// <summary>Open a downloaded book at its first second, whatever was listened to before.</summary>
	[RelayCommand]
	private async Task PlayFromStart(BookItemViewModel item)
	{
		if (item.State != DownloadState.Downloaded)
			return;
		MarkNotStarted(item);
		await OpenBook(item);
	}

	[RelayCommand]
	private void ShowNowPlaying()
	{
		if (NowPlaying is not null)
			CurrentPage = Page.NowPlaying;
	}

	[RelayCommand]
	private void GoToLibrary() => ShowLibrary();

	/// <summary>The tab last shown, which leaving the player or settings goes back to.</summary>
	private Page lastTab = Page.Library;

	partial void OnCurrentPageChanged(Page value)
	{
		if (value == Page.NowPlaying)
			NowPlaying?.NoteShown();
		if (value is Page.Library or Page.Podcasts or Page.Downloads)
			lastTab = value;
		if (value == Page.Downloads)
			RefreshDownloads();
	}

	/// <summary>A newer build published on speechwarp.pebnum.com: offered at the bottom of the tabs.</summary>
	[ObservableProperty]
	private string? updateText;

	private RemoteLog.UpdateInfo? update;

	private void OfferUpdate(RemoteLog.UpdateInfo info)
	{
		update = info;
		UpdateText = $"Update ready ({info.Hash ?? "build " + info.Build}) · tap to install"
			+ (string.IsNullOrEmpty(info.Notes) ? "" : $"\n{info.Notes}");
		// Straight to the system's install question (iOS allows no fewer than that one tap), once per build, while the
		// app is in front and nothing plays: installing restarts the app. If playing, the next check (5 min) asks.
		if (info.Build != autoPrompted && RemoteLog.IsInForeground && NowPlaying?.IsPlaying != true)
		{
			autoPrompted = info.Build;
			_ = RemoteLog.PromptInstallAsync(info);
		}
	}

	private long autoPrompted;

	[RelayCommand]
	private async Task InstallUpdate()
	{
		if (update is not { } info || RemoteLog.Installer is null)
			return;
		var offered = UpdateText;
		UpdateText = "Getting the update…";
		try
		{
			await RemoteLog.PromptInstallAsync(info);
			UpdateText = offered;
		}
		catch (Exception ex)
		{
			UpdateText = offered;
			Error = $"The update could not be installed: {ex.Explain()}";
		}
	}

	/// <summary>A podcast or episode shared from another app, as Apple Podcasts: opened here, and an episode played.</summary>
	private async Task OpenSharedPodcastAsync(string shared)
	{
		ShowTab("podcasts");
		Podcasts.Message = "Finding the podcast you shared…";
		SharedPodcast? found;
		try
		{
			using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
			found = await PodcastLinks.ResolveAsync(shared, limit.Token);
		}
		catch (Exception ex)
		{
			Podcasts.Message = $"Could not open what was shared: {ex.Explain()}";
			LogError($"Shared podcast not opened: {ex.Explain()} ({shared})");
			return;
		}
		if (found is null)
		{
			Podcasts.Message = "No podcast was found in what was shared.";
			LogError($"No podcast found in: {shared}");
			return;
		}
		Console.WriteLine($"Shared podcast: {found.Show.Title}, episode {found.Episode?.Title ?? "(none)"}");
		Podcasts.Message = null;
		await Podcasts.OpenSharedAsync(found);
	}

	[RelayCommand]
	private void ShowTab(string tab)
	{
		CurrentPage = tab switch { "podcasts" => Page.Podcasts, "downloads" => Page.Downloads, _ => Page.Library };
		if (CurrentPage == Page.Library)
			Library.RefreshProgress();
		else if (CurrentPage == Page.Podcasts)
			Podcasts.RefreshProgress();
	}

	/// <summary>Leave Now Playing or the sign-in browser. Playback continues.</summary>
	/// <returns>False if there is nowhere to go back to, so a back press can close the app instead.</returns>
	public bool ShowLibrary()
	{
		switch (CurrentPage)
		{
			case Page.Browser:
				Login?.Complete(null);
				return true;
			case Page.NowPlaying when NowPlaying is { IsChapterListOpen: true }:
				NowPlaying.IsChapterListOpen = false;
				return true;
			case Page.NowPlaying when NowPlaying is { IsClipEditorOpen: true }:
				NowPlaying.CancelClipCommand.Execute(null);
				return true;
			case Page.NowPlaying when NowPlaying is { IsHistoryOpen: true }:
				NowPlaying.IsHistoryOpen = false;
				return true;
			case Page.NowPlaying when NowPlaying is { IsAnnotationListOpen: true }:
				NowPlaying.IsAnnotationListOpen = false;
				return true;
			case Page.NowPlaying:
				CurrentPage = lastTab;
				Library.RefreshProgress();
				Podcasts.RefreshProgress();
				return true;
			case Page.Settings when Settings.Back():
				return true;
			case Page.Settings:
				CurrentPage = lastTab;
				return true;
			case Page.Podcasts when Podcasts.IsShowOpen:
				Podcasts.CloseShowCommand.Execute(null);
				return true;
			case Page.Podcasts or Page.Downloads:
				CurrentPage = Page.Library;
				return true;
			case Page.Details or Page.Log:
				CurrentPage = returnPage;
				returnPage = Page.Library;
				return true;
			default:
				return false;
		}
	}

	/// <summary>The app came back to the front: pick up anything that changed on other devices.</summary>
	/// <summary>The book server runs in debug mode while the app is open (iOS stops it in the background anyway).</summary>
	private void SyncBookServer(bool foreground)
	{
		if (foreground && settings.DebugMode && RemoteLog.DeviceKey is { } key)
			BookServer.Start(key);
		else
			BookServer.Stop();
		Debug?.Refresh();
	}

	public void OnAppResumed()
	{
		SyncBookServer(foreground: true);
		_ = Podcasts.RefreshQuietlyAsync();
		// My Books: a new version published while the app was away shows, and comes down, as soon as it is back.
		_ = remoteBooks.RefreshAllAsync();
		NowPlayingViewModel.SetInBackground(false);
		if (!account.IsSignedIn)
			return;
		NowPlaying?.RefreshFromAudible();
		_ = Library.RefreshPositionsAsync(force: false);
	}

	/// <summary>The app is leaving the front: save and report where the listener is.</summary>
	public void OnAppBackgrounded()
	{
		// The Archive shuts when the app leaves the front: Face ID again to see it.
		if (IsArchiveOpen)
			CloseArchive();
		SyncBookServer(foreground: false);
		NowPlayingViewModel.SetInBackground(true);
		NowPlaying?.OnAppBackgrounded();
	}

	/// <summary>Keep the playing book's library row in step with playback, not just with the last save.</summary>
	partial void OnNowPlayingChanged(NowPlayingViewModel? oldValue, NowPlayingViewModel? newValue)
	{
		// One player at a time, whatever path replaced it: a player replaced but left open plays on over the new one.
		if (oldValue is not null && oldValue != newValue)
			oldValue.Dispose();
		NowPlayingViewModel.CloseAllExcept(newValue);
		if (newValue is not null)
		{
			newValue.Experiments = Experiments;
			newValue.Events = Events;
			newValue.MoreRequested += what =>
			{
				if (what == "details")
					ShowPlayingDetails();
				else
				{
					ShowSettings();
					if (what == "sleep-settings")
						Settings.OpenPageCommand.Execute("sleep");
					else if (what == "training-settings")
						Settings.OpenPageCommand.Execute("training");
				}
			};
		}
		Library.PlayingBookId = newValue?.Book.Id;
		// The book playing goes to the top of Siri's list.
		RefreshPlayableBooks();
		if (oldValue is not null)
		{
			oldValue.PropertyChanged -= NowPlaying_PropertyChanged;
			oldValue.Problem -= LogError;
		}
		if (newValue is not null)
		{
			newValue.PropertyChanged += NowPlaying_PropertyChanged;
			newValue.Problem += LogError;
			if (CurrentPage == Page.NowPlaying)
				newValue.NoteShown();
		}
	}

	private void NowPlaying_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
	{
		if (sender is not NowPlayingViewModel np || e.PropertyName is not (nameof(NowPlayingViewModel.Position) or nameof(NowPlayingViewModel.Speed)))
			return;
		if (Library.Find(np.Book.Id) is { } book)
			book.Refresh(np.Position, np.Speed);
		else if (Podcasts.FindDownloaded(np.Book.Id) is { } episode)
			Podcasts.RefreshRow(episode);
	}

	#region Podcasts and downloads

	public PodcastsViewModel Podcasts { get; }

	/// <summary>The Downloads tab: audiobooks, then podcast episodes, each under a heading.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasNoDownloads))]
	private IReadOnlyList<object> downloadRows = [];

	public bool HasNoDownloads => DownloadRows.Count == 0;

	private void RefreshDownloads()
	{
		var rows = new List<object>();
		// Fresh from the store first: downloading now, then the newest downloads, then by when last listened.
		var books = Library.AllDownloaded()
			.OrderByDescending(b => b.IsDownloading)
			.ThenByDescending(b => settings.GetDownloadTime(b.Book.Asin) ?? DateTimeOffset.MinValue)
			.ThenByDescending(b => settings.GetPositionTime(b.Book.Asin) ?? DateTimeOffset.MinValue)
			.ToList();
		if (books.Count > 0)
		{
			rows.Add(new DownloadsHeading(books.Count == 1 ? "1 audiobook" : $"{books.Count} audiobooks"));
			rows.AddRange(books);
		}
		var voicedBooks = VoicedRows();
		if (voicedBooks.Count > 0)
		{
			rows.Add(new DownloadsHeading(voicedBooks.Count == 1 ? "1 voiced book" : $"{voicedBooks.Count} voiced books"));
			rows.AddRange(voicedBooks);
		}
		var episodes = Podcasts.DownloadedRows();
		if (episodes.Count > 0)
		{
			rows.Add(new DownloadsHeading(episodes.Count == 1 ? "1 podcast episode" : $"{episodes.Count} podcast episodes"));
			rows.AddRange(episodes);
		}
		DownloadRows = rows;
	}

	private async Task PlayEpisodeAsync(EpisodeItemViewModel row)
	{
		if (NowPlaying?.Book.Id != row.Episode.Id && !await LoadEpisodeAsync(row, showNowPlaying: true))
			return;
		CurrentPage = Page.NowPlaying;
		if (!NowPlaying!.IsPlaying && !NowPlaying.HasVersionNotice)
			NowPlaying.PlayPause();
	}

	[RelayCommand]
	private async Task OpenEpisode(EpisodeItemViewModel row)
	{
		if (row.IsDownloaded)
			await PlayEpisodeAsync(row);
		else
			await Podcasts.PlayCommand.ExecuteAsync(row);
	}

	[RelayCommand]
	private void RemoveEpisodeDownload(EpisodeItemViewModel row)
	{
		if (NowPlaying?.Book.Id == row.Episode.Id)
		{
			NowPlaying.Dispose();
			NowPlaying = null;
		}
		Podcasts.RemoveDownloadCommand.Execute(row);
	}

	/// <summary>Open an episode in the player. No Audible sync: Audible knows nothing of podcasts.</summary>
	private async Task<bool> LoadEpisodeAsync(EpisodeItemViewModel row, bool showNowPlaying)
	{
		try
		{
			if (await OpenPlayerAsync(null, async () => await NowPlayingViewModel.OpenAsync(await Podcasts.ToLocalBookAsync(row), settings, annotations: null, localAnnotations, listeningLog)) is not { } player)
				return false;
			if (Podcasts.CompanionFor(row.Episode.Id) is { } companion)
				player.SetCompanion(companion.PdfPath, companion.Marks);
			if (showNowPlaying)
				CurrentPage = Page.NowPlaying;
			return true;
		}
		catch (Exception ex)
		{
			Error = $"{row.Title} could not be opened: {ex.Explain()}";
			return false;
		}
	}

	#endregion

	/// <summary>
	/// Counts players opened. Opening takes a few seconds for a streamed book, which fetches its licence first, and a
	/// second tap meanwhile starts another open: only the latest is kept, so two books can never play over each other.
	/// </summary>
	private int playersOpened;
	/// <summary>The book being opened, so tapping it again while it opens does not open it twice.</summary>
	private string? openingId;
	private DateTime openingSince;
	private CancellationTokenSource? openingCancel;
	/// <summary>A tap on a book still opening after this long opens it again.</summary>
	private static readonly TimeSpan RetapRestart = TimeSpan.FromSeconds(4);

	/// <summary>Replace the player with the one <paramref name="open"/> makes, stopping the old one first.</summary>
	/// <param name="id">The book's id, or null to not watch for it being opened twice.</param>
	/// <returns>The new player; or null if this book is already opening, or something opened since replaced it.</returns>
	/// <param name="cancel">Ends this open if another replaces it, as a stream still waiting on Audible.</param>
	private async Task<NowPlayingViewModel?> OpenPlayerAsync(string? id, Func<Task<NowPlayingViewModel>> open, CancellationTokenSource? cancel = null)
	{
		// A second tap while it opens is ignored; but one after a few seconds starts it again. Before, an open stuck
		// on a connection that held requests ignored every tap until the app was closed, and airplane mode, which
		// failed the request, was the only other way out.
		if (id is not null && openingId == id && DateTime.UtcNow - openingSince < RetapRestart)
			return null;
		if (id is not null && openingId == id)
			Console.WriteLine($"Opening {id} again: the last try was {(DateTime.UtcNow - openingSince).TotalSeconds:0} s ago");
		// Whatever was opening is replaced: a stream still asking Audible stops, rather than holding the connection.
		try { openingCancel?.Cancel(); }
		catch (ObjectDisposedException) { /* finished meanwhile */ }
		openingCancel = cancel;
		openingSince = DateTime.UtcNow;
		var opened = ++playersOpened;
		openingId = id;
		Error = null;
		NowPlaying?.Dispose();
		NowPlaying = null;
		try
		{
			var player = await open();
			// Also closed if something cleared the player while this one opened.
			if (opened != playersOpened || player.IsClosed)
			{
				player.Dispose();
				return null;
			}
			return NowPlaying = player;
		}
		// Replaced while it opened: its failure no longer matters.
		catch when (opened != playersOpened)
		{
			return null;
		}
		finally
		{
			if (opened == playersOpened)
				(openingId, openingCancel) = (null, null);
		}
	}

	private async Task<bool> LoadAsync(BookItemViewModel item, bool showNowPlaying)
	{
		try
		{
			// A remote book is not Audible's: no position sync with Audible. Its place is moved first if the voice changed.
			var isRemote = RemoteBooks.Owns(item.Book.Asin);
			if (await OpenPlayerAsync(item.Book.Asin, async () =>
				{
					if (!isRemote)
						return await NowPlayingViewModel.OpenAsync(await Library.ToLocalBookAsync(item), settings, annotations, localAnnotations, listeningLog);
					await remoteBooks.PrepareOpenAsync(item.Book.Asin, settings);
					return await NowPlayingViewModel.OpenAsync(remoteBooks.ToLocalBook(item.Book.Asin) ?? throw new FileNotFoundException("That book is no longer on the phone."),
						settings, annotations: null, localAnnotations, listeningLog);
				}) is null)
				return false;
			if (isRemote)
				WireRecordedVoices(NowPlaying!);
			QueueNextInSeries(NowPlaying!, item);
			if (showNowPlaying)
				CurrentPage = Page.NowPlaying;
			return true;
		}
		catch (Exception ex)
		{
			Error = $"{item.Title} could not be opened: {ex.Explain()}";
			return false;
		}
	}

	#endregion

#if DEBUG
	/// <summary>Debug builds only: act on a launch setting, so emulator and simulator runs can be driven without taps.</summary>
	/// <param name="action">"signin", or "play:ASIN[:speed]".</param>
	internal async Task RunTestActionAsync(string action)
	{
		var parts = action.Split(':');
		switch (parts[0])
		{
			case "signin":
				await SignInCommand.ExecuteAsync(null);
				break;
			case "benchspeed":
				// How long this device takes to speed up 30s of 44.1 kHz stereo at 10x, which must be well under 3s to
				// play in real time. Noise in bursts, so the nonlinear analysis has something like speech to work on.
				var input = new float[4096];
				var random = new Random(1);
				var output = new float[8192];
				foreach (var amount in new[] { 1f, 0f, -1f })
				{
					// -1 stands for the original method.
					AudioBackend.UseNonlinear = amount >= 0;
					AudioBackend.Nonlinearity = Math.Max(0, amount);
					using var stretcher = AudioBackend.CreateStretcher(44100, 2);
					stretcher.Speed = 10f;
					var produced = 0L;
					var watch = System.Diagnostics.Stopwatch.StartNew();
					for (var frames = 0; frames < 30 * 44100; frames += input.Length / 2)
					{
						var loud = frames / 4410 % 3 != 0;
						for (var i = 0; i < input.Length; i++)
							input[i] = loud ? (float)(Math.Sin((frames + i / 2) * 0.02) * 0.4 + (random.NextDouble() - 0.5) * 0.2) : 0f;
						stretcher.Write(input);
						int read;
						while ((read = stretcher.Read(output)) > 0)
							produced += read / 2;
					}
					Console.WriteLine($"LIBATION_TEST benchspeed: {(amount < 0 ? "original" : $"speedy, nonlinearity {amount}")}: 30s at 10x took {watch.ElapsedMilliseconds} ms (budget 3000 ms), produced {produced / 44100.0:0.00}s");
				}
				AudioBackend.Nonlinearity = settings.Nonlinearity;
				AudioBackend.UseNonlinear = settings.UseNonlinearSpeed;
				break;
			case "widget" when parts.Length > 1 && Library.Find(parts[1]) is { } widgetBook && HomeWidget.Platform is { } widget:
				// Writes a book to the home-screen widget twice (the second replaces the first) and logs what it holds.
				var widgetCover = await Library.GetCoverBytesAsync(widgetBook);
				widget.Show(new WidgetInfo(widgetBook.Book.Asin, widgetBook.Title, widgetBook.Author, widgetCover, widgetBook.Book.Length, 2, false, widgetBook.Book.Length, "Chapter 1", TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)));
				widget.Show(new WidgetInfo(widgetBook.Book.Asin, widgetBook.Title, widgetBook.Author, widgetCover, widgetBook.Book.Length, 3, false, widgetBook.Book.Length, "Chapter 1", TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)));
				Console.WriteLine($"LIBATION_TEST widget: given cover {widgetCover?.Length ?? 0} bytes; saved {widget}");
				break;
			case "open" when parts.Length > 1 && Library.Find(parts[1]) is { IsDownloaded: true } openBook:
				// Shows the player without playing: playback reports a position to Audible, which a look at the screen must not.
				await LoadAsync(openBook, showNowPlaying: true);
				// "open:ID:speed" also opens a sheet: speed, profile, mode, sleep or more; "open:ID:chapters" the chapter list.
				if (parts.Length > 2 && NowPlaying is { } openPlayer)
				{
					if (parts[2] == "chapters")
						openPlayer.ShowChaptersCommand.Execute(null);
					else
						openPlayer.OpenSheetCommand.Execute(parts[2]);
				}
				break;
			// "note:ID[:TEXT]": open a downloaded book (not playing), tap the note button; with TEXT, save it and tap again, so the list shows.
			case "note" when parts.Length > 1 && Library.Find(parts[1]) is { } noteBook:
				await LoadAsync(noteBook, showNowPlaying: true);
				if (NowPlaying is { } notePlayer)
				{
					notePlayer.StartFeedbackCommand.Execute(null);
					if (parts.Length > 2)
					{
						notePlayer.FeedbackText = string.Join(":", parts[2..]);
						notePlayer.SaveFeedbackCommand.Execute(null);
						notePlayer.StartFeedbackCommand.Execute(null);
					}
					Console.WriteLine($"LIBATION_TEST note: {notePlayer.FeedbackRows.Count} notes; place {notePlayer.FeedbackPlace}");
				}
				break;
			// "tapbook:ID:download|play[:VOICE]": tap a row's Download or Play; with VOICE, pick it from the voice list after 3 s,
			// then log what plays 20 s later.
			case "tapbook" when parts.Length > 2 && Library.Find(parts[1]) is { } tapped:
				if (parts[2] == "download")
					Library.DownloadCommand.Execute(tapped);
				else
					await OpenBookCommand.ExecuteAsync(tapped);
				Console.WriteLine($"LIBATION_TEST tapbook: voice list open {IsVoicePickerOpen}: {string.Join(", ", VoicePickerRows.Select(r => r.IsCurrent ? r.Name + " (current)" : r.Name))}");
				if (parts.Length > 3 && parts[3] == "pdf")
				{
					// Let it play a few seconds, show the counter, then open the PDF.
					await Task.Delay(7000);
					Console.WriteLine($"LIBATION_TEST tapbook: counter {NowPlaying?.HasPageCounter} '{NowPlaying?.PageCounterText}' at {NowPlaying?.Position}");
					if (parts.Length > 4)
						NowPlaying?.OpenCompanionCommand.Execute(null);
				}
				else if (parts.Length > 3)
				{
					await Task.Delay(3000);
					if (VoicePickerRows.FirstOrDefault(r => r.Id == parts[3]) is { } pick)
						PickVoiceCommand.Execute(pick);
					await Task.Delay(3000);
					for (var i = 0; i < 180 && NowPlaying is null; i++)
						await Task.Delay(500);
					Console.WriteLine($"LIBATION_TEST tapbook: picked {parts[3]}; player {(NowPlaying is { } np ? Path.GetFileName(np.Book.Path) : "none")}, streamed {NowPlaying?.IsStreamed}, narrator {NowPlaying?.Book.Narrator}, at {NowPlaying?.Position}, asked {remoteBooks.VoiceAsked(parts[1])}");
				}
				break;
			// "archive:ID" deletes a book from the library; "archive:open" opens the Archive (Face ID, or LIBATION_TEST_OWNER=1).
			case "archive" when parts.Length > 1:
				if (parts[1] == "open")
					await OpenArchiveCommand.ExecuteAsync(null);
				else if (parts[1] == "restore" && parts.Length > 2)
				{
					Library.RestoreBook(parts[2]);
					parts[1] = parts[2];
				}
				else if (parts[1] is "restore" or "forget")
				{
				}
				else if (Library.Find(parts[1]) is { } doomed)
					try { DeleteFromLibraryCommand.Execute(doomed); }
					catch (Exception ex) { Console.WriteLine($"LIBATION_TEST archive failed: {ex}"); }
				else
					Console.WriteLine($"LIBATION_TEST archive: no row {parts[1]}");
				if (parts[1] == "forget" && parts.Length > 2)
				{
					Library.DeleteForGood(parts[2]);
					parts[1] = parts[2];
				}
				Console.WriteLine($"LIBATION_TEST archive: {Library.ArchivedBooks.Count} archived, open {IsArchiveOpen}, {ArchivedRows.Count} shown; {parts[1]} in library {Library.Find(parts[1]) is not null}; export mentions it {Library.ExportJson().Contains(parts[1])}");
				break;
			case "dedupevoiced":
				Console.WriteLine($"LIBATION_TEST dedupevoiced: {voiced.RemoveDuplicates()} removed; left {string.Join(", ", voiced.Books.Select(b => $"{b.Title} ({b.VoiceName})"))}");
				RefreshDownloads();
				break;
			case "audiblestats":
				// Read only: Audible's own record of listening by day, the last fortnight.
				{
					var stats = await new AudibleStats(account, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)).FetchAsync();
					foreach (var (day, ms) in stats.DailyMs.OrderByDescending(d => d.Key).Take(14))
						Console.WriteLine($"LIBATION_TEST audiblestats: {day} {ms / 60000:0} min");
				}
				break;
			case "getvoices":
				// Download the neural voices, then list every voice.
				if (BookVoice.Platform is { } installer)
				{
					var lastReport = -1;
					await installer.InstallNeuralVoicesAsync(new Progress<double>(p =>
					{
						if ((int)(p * 10) != lastReport)
							Console.WriteLine($"LIBATION_TEST getvoices: {p:P0}");
						lastReport = (int)(p * 10);
					}), default);
					Console.WriteLine($"LIBATION_TEST getvoices: {string.Join(", ", installer.Voices().Select(v => v.Label))}");
				}
				break;
			case "voicesheet":
				// Downloads, with the voice sheet open: "voicesheet:ADDRESS" also fetches a document into it.
				CurrentPage = Page.Downloads;
				Voice.OpenCommand.Execute(null);
				if (parts.Length > 1)
				{
					Voice.Url = action["voicesheet:".Length..];
					await Voice.FetchUrlCommand.ExecuteAsync(null);
				}
				break;
			case "tab" when parts.Length > 1:
				ShowTabCommand.Execute(parts[1]);
				break;
			case "voicebench":
				// How fast the newest voiced book is read aloud, without playing it: seconds of audio made a second.
				if (BookVoice.Platform is { } benchVoice)
				{
					var benchBook = voiced.Books.FirstOrDefault();
					// "voicebench:SECONDS:VOICE", the voice as "kokoro:af_heart", "espeak:en-us" or Apple's identifier.
					var seconds = parts.Length > 1 && int.TryParse(parts[1], out var s) ? s : 60;
					var benchVoiceId = parts.Length > 2 ? string.Join(':', parts[2..]) : benchBook?.VoiceId ?? "espeak:en-us";
					// The newest voiced book's text, or one put in Documents/Kokoro for testing.
					var benchText = File.ReadAllText(benchBook is not null
						? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Voiced", benchBook.Id, "text.txt")
						: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "Kokoro", "text.txt"));
					_ = Task.Run(async () =>
					{
						using var source = benchVoice.Open(benchText, benchVoiceId, BookVoice.SECONDS_PER_CHARACTER);
						Console.WriteLine($"LIBATION_TEST voicebench: {benchVoiceId}, {source.SampleRate} Hz");
						var buffer = new float[4096];
						long frames = 0;
						var waits = 0;
						var watch = System.Diagnostics.Stopwatch.StartNew();
						while (watch.Elapsed.TotalSeconds < seconds)
						{
							var read = source.Read(buffer);
							frames += read;
							if (read < buffer.Length && source.IsWaiting)
							{
								waits++;
								await Task.Delay(20);
							}
							if (watch.ElapsedMilliseconds / 10000 != (watch.ElapsedMilliseconds - 20) / 10000)
								Console.WriteLine($"LIBATION_TEST voicebench: {watch.Elapsed.TotalSeconds:0}s, {frames / (double)source.SampleRate:0}s of audio ({frames / (double)source.SampleRate / watch.Elapsed.TotalSeconds:0.0}x), at {source.TimeAt(frames)}");
						}
						Console.WriteLine($"LIBATION_TEST voicebench: done, {frames / (double)source.SampleRate:0}s of audio in {watch.Elapsed.TotalSeconds:0}s = {frames / (double)source.SampleRate / watch.Elapsed.TotalSeconds:0.0}x real time, {waits} waits, timeline {source.TimeAt(frames)}");
					});
				}
				break;
			case "openvoiced":
				// The newest voiced book, in the player, without playing.
				if (voiced.Books.FirstOrDefault() is { } newestVoiced && await LoadVoicedAsync(newestVoiced, showNowPlaying: true))
					Console.WriteLine($"LIBATION_TEST openvoiced: {newestVoiced.Title}, {NowPlaying!.Duration}, {newestVoiced.Chapters.Count} chapters");
				break;
			case "addvoice" when parts.Length > 2:
				// "addvoice:VOICE:ADDRESS": add a document as a voiced book in that voice, without opening it.
				{
					var addVoice = parts[1] + (parts[1] is "kokoro" or "espeak" ? ":" + parts[2] : "");
					var target = action[("addvoice:" + addVoice + ":").Length..];
					var path = target.StartsWith("http") ? await VoicedLibrary.DownloadAsync(new Uri(target), Path.GetTempPath(), default) : target;
					var content = DocumentText.Read(path);
					var choice = BookVoice.Platform!.Voices().First(v => v.Id == addVoice);
					var added = voiced.Add(content, target, content.Title ?? "Untitled", content.Author, choice);
					BookVoice.Platform.VoiceAhead(voiced.TextPath(added), choice.Id);
					Console.WriteLine($"LIBATION_TEST addvoice: '{added.Title}' in {choice.Label}, {added.Chapters.Count} chapters");
					RefreshDownloads();
				}
				break;
			case "voice" when parts.Length > 1:
				// "voice:/path/to/file.pdf" or "voice:https://…": add it with the first voice and open it, without playing.
				{
					var target = action["voice:".Length..];
					var path = target.StartsWith("http") ? await VoicedLibrary.DownloadAsync(new Uri(target), Path.GetTempPath(), default) : target;
					var content = DocumentText.Read(path);
					Console.WriteLine($"LIBATION_TEST voice: '{content.Title}' by {content.Author ?? "?"}, {content.Chapters.Count} chapters, {content.Words} words");
					var voices = BookVoice.Platform?.Voices() ?? [];
					Console.WriteLine($"LIBATION_TEST voice: {voices.Count} voices: {string.Join(", ", voices.Select(v => v.Label))}");
					var book = voiced.Add(content, target, content.Title ?? "Test", content.Author, voices[0]);
					if (await LoadVoicedAsync(book, showNowPlaying: true))
						Console.WriteLine($"LIBATION_TEST voice: opened, {NowPlaying!.Duration}");
				}
				break;
			case "checkin" when parts.Length > 2 && Library.Find(parts[1]) is { IsDownloaded: true } checkInBook:
				// "checkin:ID:start" or "checkin:ID:end": shows that question's card, without playing.
				await LoadAsync(checkInBook, showNowPlaying: true);
				NowPlaying?.ShowCheckInForTest(parts[2]);
				break;
			case "stream" when parts.Length > 1 && Library.Find(parts[1]) is { } streamBook:
				// Opens a book as tapping its row does, and logs how long until it plays, or why not.
				var streamWatch = System.Diagnostics.Stopwatch.StartNew();
				await StreamBookCommand.ExecuteAsync(streamBook);
				Console.WriteLine($"LIBATION_TEST stream {parts[1]} after {streamWatch.ElapsedMilliseconds} ms: {(NowPlaying is { } streamed ? $"playing {streamed.IsPlaying}, streamed {streamed.IsStreamed}" : $"not open: {Error}")}");
				break;
			case "download" when parts.Length > 1 && Library.Find(parts[1]) is { IsNotDownloaded: true } downloadBook:
				// Starts a download and logs its progress, to check it carries on with the app in the background.
				downloadBook.PropertyChanged += (_, e) =>
				{
					if (e.PropertyName is nameof(BookItemViewModel.State) or nameof(BookItemViewModel.StatusText))
						Console.WriteLine($"LIBATION_TEST download {DateTime.Now:HH:mm:ss}: {downloadBook.State} {downloadBook.StatusText}");
				};
				_ = Library.DownloadCommand.ExecuteAsync(downloadBook);
				break;
			// "podcasts:term" searches and opens the first podcast; "podcastdl:term" also follows it, downloads its
			// newest episode and shows Downloads. Neither plays anything.
			case "episodesearch" when parts.Length > 2:
				ShowTab("podcasts");
				Podcasts.SearchText = parts[1];
				await Podcasts.SearchCommand.ExecuteAsync(null);
				if (Podcasts.SearchResults.FirstOrDefault() is not { } searched)
					break;
				await Podcasts.OpenCommand.ExecuteAsync(searched);
				Podcasts.EpisodeSearchText = parts[2];
				break;
			case "podcasts" or "podcastdl" when parts.Length > 1:
				ShowTab("podcasts");
				Podcasts.SearchText = parts[1];
				await Podcasts.SearchCommand.ExecuteAsync(null);
				if (Podcasts.SearchResults.FirstOrDefault() is not { } found)
					break;
				await Podcasts.OpenCommand.ExecuteAsync(found);
				if (parts[0] == "podcasts")
					break;
				if (!found.IsSubscribed)
					await Podcasts.ToggleSubscriptionCommand.ExecuteAsync(found);
				if (Podcasts.Episodes.FirstOrDefault() is { } newest)
					await Podcasts.DownloadCommand.ExecuteAsync(newest);
				Podcasts.CloseShowCommand.Execute(null);
				Podcasts.SearchText = null;
				ShowTab("downloads");
				break;
			case "openepisode" when Podcasts.DownloadedRows().FirstOrDefault() is { } downloadedEpisode:
				await LoadEpisodeAsync(downloadedEpisode, showNowPlaying: true);
				break;
			case "clip" when parts.Length > 1 && Library.Find(parts[1]) is { IsDownloaded: true } clipBook:
				await LoadAsync(clipBook, showNowPlaying: true);
				NowPlaying?.AddClipCommand.Execute(null);
				break;
			case "pdf" when parts.Length > 1 && Library.Find(parts[1]) is { } pdfBook:
				await OpenBookPdf(pdfBook);
				break;
			case "blind" when parts.Length > 1 && Library.Find(parts[1]) is { IsDownloaded: true } blindBook:
				await LoadAsync(blindBook, showNowPlaying: true);
				NowPlaying?.SetListeningModeCommand.Execute("blind");
				break;
			case "log":
				ShowLog();
				break;
			// "companion:DIR[:SPEEDUP]": DIR/companion.pdf with DIR/marks.json's first track on a fake clock running
			// SPEEDUP times real time (default 10), to see the PDF follow without a podcast. Writes DIR/companion.txt.
			case "companion" when parts.Length > 1:
			{
				var dir = parts[1];
				var speedup = parts.Length > 2 && double.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, out var x) ? x : 10;
				var marks = CompanionMarks.Parse(File.ReadAllText(Path.Combine(dir, "marks.json")));
				var track = marks.For(marks.Guids.First());
				var started = DateTime.UtcNow;
				double offset = 0;
				var playing = true;
				CompanionViewer.Platform?.Show(new CompanionSession(Path.Combine(dir, "companion.pdf"), "Companion test", track,
					Position: () => offset + (playing ? (DateTime.UtcNow - started).TotalSeconds * speedup : 0),
					IsPlaying: () => playing,
					PlayPause: () => { offset += playing ? (DateTime.UtcNow - started).TotalSeconds * speedup : 0; started = DateTime.UtcNow; playing = !playing; },
					Seek: t => { offset = t; started = DateTime.UtcNow; }));
				File.WriteAllText(Path.Combine(dir, "companion.txt"), $"shown {track.Count} marks, viewer {(CompanionViewer.Platform is null ? "missing" : "ok")}");
				break;
			}
			// "openbook:OUTFILE:ASIN": open a My Books row in the player without playing; what it loaded goes to OUTFILE.
			case "openbook" when parts.Length > 2:
			{
				string answer;
				if (Library.Find(parts[2]) is not { } row)
					answer = "no row " + parts[2] + "; rows: " + Library.AllDownloaded().Count;
				else if (!await LoadAsync(row, showNowPlaying: true))
					answer = "not opened: " + Error;
				else
				{
					// A companion PDF arrives after the book opens (re-read from the server): wait a little, then show it.
					for (var i = 0; i < 40 && !NowPlaying!.HasCompanion; i++)
						await Task.Delay(500);
					answer = $"row state {row.State}, opened {NowPlaying!.Title}, {NowPlaying.Duration.TotalSeconds:0} s, {NowPlaying.Chapters.Count} chapters, playing {NowPlaying.IsPlaying}, companion {NowPlaying.HasCompanion}, voices {string.Join("/", NowPlaying.VoiceChoices.Select(v => v.Name))}";
					if (NowPlaying.HasCompanion)
						NowPlaying.OpenCompanionCommand.Execute(null);
				}
				File.WriteAllText(parts[1], answer);
				break;
			}
			// "streambook:OUTFILE:ASIN": open a remote book streamed from the server, without playing; what loaded goes to OUTFILE.
			case "streambook" when parts.Length > 2:
			{
				string answer;
				try
				{
					var started = DateTime.UtcNow;
					remoteBooks.Download(parts[2]);
					var book = await remoteBooks.ToStreamedBookAsync(parts[2], CancellationToken.None) ?? throw new FileNotFoundException("no streamable book " + parts[2]);
					var player = await OpenPlayerAsync(parts[2], () => NowPlayingViewModel.OpenAsync(book, settings, annotations: null, localAnnotations, listeningLog));
					// "streambook:OUT:ASIN:show" shows the player too, and ":chapters" its chapter list.
					if (player is not null && parts.Length > 3)
					{
						WireRecordedVoices(player);
						CurrentPage = Page.NowPlaying;
						if (parts[3] == "chapters")
							player.ShowChaptersCommand.Execute(null);
						if (parts[3] == "note")
						{
							player.StartFeedbackCommand.Execute(null);
							Console.WriteLine($"LIBATION_TEST note: place {player.FeedbackPlace}, voice {player.PlayingVoiceId}");
						}
					}
					answer = $"streamed {player?.Title}: {player?.Duration.TotalHours:0.00} h, {player?.Chapters.Count} chapters (first: {player?.Chapters.FirstOrDefault()?.Title}), opened in {(DateTime.UtcNow - started).TotalSeconds:0.0} s, playing {player?.IsPlaying}";
				}
				catch (Exception ex) { answer = "failed: " + ex; }
				File.WriteAllText(parts[1], answer);
				break;
			}
			// "bookcompanion:OUTFILE:ASIN": a My Books book's companion fetched and placed on its file's chapters, shown on a
			// fake clock at 1x with no audio (the simulator's sound can hang). What was placed goes to OUTFILE.
			case "bookcompanion" when parts.Length > 2:
			{
				var asin = parts[2];
				await remoteBooks.RefreshAsync(asin);
				await remoteBooks.FetchCompanionAsync(asin);
				var path = remoteBooks.ToLocalBook(asin)?.Path;
				var chapters = path is null ? [] : await AudioPlayer.AudioFileChapters.ReadAsync(path);
				var companion = remoteBooks.CompanionFor(asin, chapters);
				File.WriteAllText(parts[1], companion is { } c
					? $"companion {Path.GetFileName(c.PdfPath)}, {c.Marks.Count} marks: {string.Join(", ", c.Marks.Select(m => $"{m.Seconds:0}s p{m.Page}"))}; voices {string.Join("/", remoteBooks.Voices(asin).Choices.Select(v => v.Name))}"
					: "no companion");
				if (companion is { } shown)
				{
					var started = DateTime.UtcNow;
					CompanionViewer.Platform?.Show(new CompanionSession(shown.PdfPath, "Companion test", shown.Marks,
						Position: () => (DateTime.UtcNow - started).TotalSeconds, IsPlaying: () => true, PlayPause: () => { }, Seek: _ => { }));
				}
				break;
			}
			// "addbook:OUTFILE:URL": the remote add-book command, its answer written to OUTFILE.
			case "addbook" when parts.Length > 2:
			{
				var outFile = parts[1];
				string answer;
				try { answer = await remoteBooks.AddAsync(action[("addbook:" + outFile + ":").Length..]); }
				catch (Exception ex) { answer = "failed: " + ex.Message; }
				File.WriteAllText(outFile, answer);
				break;
			}
			// "battery:/path/out.txt": what the event log would note about the battery now.
			case "battery" when parts.Length > 1:
				File.WriteAllText(action["battery:".Length..], $"{ListeningContext.Platform?.Battery}");
				break;
			// "annotate:STEP:/path/file.txt": voices the file (no account needed), opens it without playing, and shows a
			// bookmark screen: "label" the label sheet for a new bookmark, "list" the list, "clip" a two-minute clip.
			case "annotate" when parts.Length > 2:
				{
					var file = action[("annotate:" + parts[1] + ":").Length..];
					var content = DocumentText.Read(file);
					var voices = BookVoice.Platform?.Voices() ?? [];
					var book = voiced.Add(content, file, content.Title ?? "Test", content.Author, voices.First(v => v.Id.StartsWith("espeak")));
					if (!await LoadVoicedAsync(book, showNowPlaying: true) || NowPlaying is not { } np)
						break;
					Console.WriteLine($"LIBATION_TEST annotate: opened, {np.Duration}");
					np.Seek(TimeSpan.FromSeconds(Math.Min(400, np.Duration.TotalSeconds * 0.8)));
					np.AddBookmarkCommand.Execute(null);
					if (parts[1] == "label")
					{
						np.LabelJustAddedCommand.Execute(null);
						np.EditTitle = "Essay quote: the storm";
					}
					else if (parts[1] == "list")
					{
						np.Seek(TimeSpan.FromSeconds(Math.Min(200, np.Duration.TotalSeconds * 0.4)));
						np.AddBookmarkCommand.Execute(null);
						np.LabelJustAddedCommand.Execute(null);
						np.EditTitle = "Turning point";
						np.EditNote = "Where the brothers argue.";
						np.SaveAnnotationEditCommand.Execute(null);
						np.ShowAnnotationsCommand.Execute(null);
					}
					else if (parts[1] == "listen")
					{
						np.WarmUpEnabled = true;
						np.ProgressEnabled = true;
						np.OpenSheetCommand.Execute("listen");
					}
					else if (parts[1] == "clip")
					{
						np.AddClipCommand.Execute(null);
						np.ClipEditor?.SetLengthCommand.Execute("120");
					}
					Console.WriteLine($"LIBATION_TEST annotate: {np.Annotations.Count} rows; {np.AnnotationSummary}; status '{np.StatusMessage}'");
				}
				break;
			// "sharefile:/path" or "savefile:/path": the share sheet, or the Files picker, for a file, named as a book with a colon in its title.
			case "sharefile" or "savefile" when parts.Length > 1 && Sharing.Platform is { } sharer:
				{
					var file = action[(parts[0].Length + 1)..];
					var name = Sharing.FileName("The Hitchhiker's Guide to the Galaxy: Book 1", Path.GetExtension(file));
					Console.WriteLine($"LIBATION_TEST {parts[0]}: {file} as '{name}'");
					await Task.Delay(3000);
					await (parts[0] == "sharefile" ? sharer.ShareAsync(file, name) : sharer.SaveAsync(file, name));
					Console.WriteLine($"LIBATION_TEST {parts[0]}: closed");
				}
				break;
			// "streamdecode:URL|KEY|IV|/path/original.m4a": an encrypted book read from URL as when streaming, decoded (never
			// played) and compared with the original file, whole and after a seek.
			case "streamdecode" when parts.Length > 1:
				{
					var test = action[(parts[0].Length + 1)..].Split('|');
					// Also beside the original, as a simulator's output is not always to hand.
					void Report(string line)
					{
						Console.WriteLine($"LIBATION_TEST streamdecode: {line}");
						File.AppendAllText(Path.Combine(Path.GetDirectoryName(test[3])!, "streamdecode.txt"), line + "\n");
					}
					try
					{
						var http = await HttpRangeStream.OpenAsync(new Uri(test[0]), "test", _ => Task.FromResult(new Uri(test[0])), default);
						var stream = await Task.Run(() => DecryptedAudibleStream.Open(http, Convert.FromHexString(test[1]), Convert.FromHexString(test[2])));
						await Task.Run(() =>
						{
							using var streamed = AudioBackend.OpenStream(stream);
							using var original = AudioBackend.OpenSource(test[3]);
							Report($"{streamed.GetType().Name} {streamed.SampleRate} Hz x{streamed.Channels}, {streamed.Duration} (original {original.Duration})");
							var waits = 0;
							float[] All(AudioPlayer.IPcmSource source, TimeSpan length)
							{
								var all = new List<float>();
								var buffer = new float[4096 * source.Channels];
								var watch = System.Diagnostics.Stopwatch.StartNew();
								while (all.Count < length.TotalSeconds * source.SampleRate * source.Channels && watch.Elapsed < TimeSpan.FromSeconds(60))
								{
									var read = source.Read(buffer);
									if (read == 0 && source is AudioPlayer.IWaitingSource { IsWaiting: true })
									{
										waits++;
										System.Threading.Thread.Sleep(20);
										continue;
									}
									if (read == 0)
										break;
									all.AddRange(buffer.AsSpan(0, read));
								}
								return all.ToArray();
							}
							void Compare(string what, float[] a, float[] b)
							{
								var worst = 0f;
								for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
									worst = Math.Max(worst, Math.Abs(a[i] - b[i]));
								Report($"{what}: {a.Length} samples streamed, {b.Length} original, largest difference {worst}, waited {waits} times");
							}
							Compare("whole", All(streamed, TimeSpan.MaxValue), All(original, TimeSpan.MaxValue));
							streamed.Seek(TimeSpan.FromSeconds(50));
							original.Seek(TimeSpan.FromSeconds(50));
							Compare("after seeking to 50s", All(streamed, TimeSpan.FromSeconds(5)), All(original, TimeSpan.FromSeconds(5)));
						});
					}
					catch (Exception ex)
					{
						Report($"failed: {ex}");
					}
				}
				break;
			case "settings":
				ShowSettings();
				if (parts.Length > 1)
					Settings.OpenPageCommand.Execute(parts[1]);
				break;
			// transcribe[:ASIN[:fresh]]: transcribe a downloaded book (the shortest, if none is named), without playing it.
			case "transcribe":
				{
					var downloaded = Library.AllDownloaded().Where(b => b.IsDownloaded).OrderBy(b => b.Book.Length).ToList();
					Console.WriteLine($"LIBATION_TEST transcribe: supported={TranscriptJobs.IsSupported}; downloaded: {string.Join(", ", downloaded.Select(b => $"{b.Book.Asin} {b.Title} ({b.Book.Length:h\\:mm})"))}");
					if ((parts.Length > 1 && parts[1].Length > 0 ? Library.Find(parts[1]) : downloaded.FirstOrDefault()) is not { IsDownloaded: true } target)
						break;
					if (parts.Length > 2 && parts[2] == "fresh")
						Transcripts.Transcripts.Delete(target.Book.Asin);
					var watch = System.Diagnostics.Stopwatch.StartNew();
					var startedAt = Transcripts.Done(target.Book);
					Transcripts.Start(target.Book);
					while (Transcripts.Asin is not null)
					{
						await Task.Delay(5000);
						var heard = (Transcripts.Fraction - startedAt) * target.Book.Length.TotalSeconds;
						Console.WriteLine($"LIBATION_TEST transcribe: {Transcripts.Fraction:P1} {Transcripts.Status} after {watch.Elapsed.TotalSeconds:0}s, {heard / watch.Elapsed.TotalSeconds:0.0}x real time");
					}
					var text = await Transcripts.ExportAsync(target.Book);
					Console.WriteLine($"LIBATION_TEST transcribe: done={Transcripts.Transcripts.IsDone(target.Book.Asin)} status={Transcripts.Status ?? "none"}, {text.Length} chars in {watch.Elapsed.TotalSeconds:0}s");
					Console.WriteLine(text[..Math.Min(text.Length, 1500)]);
				}
				break;
			case "details" when parts.Length > 1 && Library.Find(parts[1]) is { } detailsBook:
				ShowDetails(detailsBook);
				for (var i = 0; i < 60 && Details!.IsLoading; i++)
					await Task.Delay(500);
				Console.WriteLine($"LIBATION_TEST details: summary={Details!.Summary?.Length ?? 0} chars, message={Details.Message ?? "none"}");
				foreach (var section in Details.Series)
				{
					Console.WriteLine($"LIBATION_TEST details: series '{section.Name}', {section.CountText}");
					foreach (var row in section.Rows)
						Console.WriteLine($"LIBATION_TEST details:   {row.SequenceText} | {row.Title} | {row.StatusText}");
				}
				break;
			case "annotest" when parts.Length > 1 && Library.Find(parts[1]) is { IsDownloaded: true } book:
				await RunAnnotationTestAsync(book);
				break;
			case "history" when parts.Length > 1:
				// history:ASIN[:H.MM]: the book's listening history, with a time looked up, as "0.30" for 12:30 am.
				// The library from its cache, as a simulator with no sign-in has not loaded it.
				if (Library.Find(parts[1]) is null)
					await Library.LoadAsync();
				if (Library.Find(parts[1]) is not { } historyBook)
					break;
				await OpenBookCommand.ExecuteAsync(historyBook);
				if (NowPlaying is null)
					break;
				CurrentPage = Page.NowPlaying;
				NowPlaying.ShowHistoryCommand.Execute(null);
				if (parts.Length > 2 && parts[2].Split('.') is [var hour, var minute])
					NowPlaying.FindTime = new TimeSpan(int.Parse(hour), int.Parse(minute), 0);
				break;
			case "play" when parts.Length > 1 && Library.Find(parts[1]) is { } item:
				await OpenBookCommand.ExecuteAsync(item);
				if (parts.Length > 2 && NowPlaying is not null && double.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, out var speed))
					NowPlaying.Speed = speed;
				break;
		}
	}

	/// <summary>
	/// End-to-end check of playback, of bookmarks and clips, and of reading and writing the Audible position,
	/// on one book. Leaves the book's Audible position as it found it and deletes what it created.
	/// </summary>
	private async Task RunAnnotationTestAsync(BookItemViewModel book)
	{
		static void Log(string message) => Console.WriteLine("LIBATION_TEST annotest: " + message);
		var asin = book.Book.Asin;
		var originalSpeed = settings.Speed;
		try
		{
			var before = await annotations.GetPositionAsync(asin);
			Log($"before: audible position={before?.Position.ToString() ?? "none"} updated={before?.Updated:u}");

			if (!await LoadAsync(book, showNowPlaying: true))
			{
				Log($"open failed: {Error}");
				return;
			}
			var np = NowPlaying!;
			Log($"opened: duration={np.Duration} chapters={np.Chapters.Count} startedAt={np.Position}");

			// Playback through this platform's audio backend, silent, sampled once a second.
			np.Volume = 0;
			np.Speed = 3;
			var testStart = TimeSpan.FromMinutes(10);
			np.Seek(testStart);
			np.PlayPause();
			for (var i = 1; i <= 5; i++)
			{
				await Task.Delay(1000);
				Log($"  t+{i}s at 3x: advanced {(np.Position - testStart).TotalSeconds:F1}s of book");
			}
			np.PlayPause();

			np.AddBookmarkCommand.Execute(null);
			Log($"add bookmark: status='{np.StatusMessage}' rows={np.Annotations.Count}");
			np.AddClipCommand.Execute(null);
			np.ClipEditor!.Title = "Test clip";
			np.ClipEditor.Note = "Made by the annotation test.";
			np.ClipEditor.SetLengthCommand.Execute("15");
			Log($"clip editor: {np.ClipEditor.StartText} to {np.ClipEditor.EndText}, {np.ClipEditor.RangeText}");
			np.SaveClipCommand.Execute(null);
			Log($"save clip: status='{np.StatusMessage}' rows={np.Annotations.Count}");
			foreach (var row in np.Annotations)
				Log($"  row: {row.Title} | {row.DetailText}");
			foreach (var row in np.Annotations.Where(r => r.Start >= testStart - TimeSpan.FromMinutes(1) && r.Start <= testStart + TimeSpan.FromMinutes(1)).ToList())
				await np.DeleteAnnotationCommand.ExecuteAsync(row);
			Log($"after delete: rows={np.Annotations.Count}");

			// Writing the position: send a marker, read it back, then put the original back.
			var marker = testStart + TimeSpan.FromSeconds(7);
			await annotations.SetPositionAsync(asin, marker);
			var during = await annotations.GetPositionAsync(asin);
			Log($"wrote {marker}, audible now says {during?.Position.ToString() ?? "none"}");
			if (before is not null)
			{
				await annotations.SetPositionAsync(asin, before.Position);
				np.Seek(before.Position);
			}
			var after = await annotations.GetPositionAsync(asin);
			Log($"after: audible position={after?.Position.ToString() ?? "none"}");
			np.Volume = 1;
			np.Speed = originalSpeed;
			Log("done");
		}
		catch (Exception ex)
		{
			Log($"FAILED: {ex}");
		}
	}
#endif
}
