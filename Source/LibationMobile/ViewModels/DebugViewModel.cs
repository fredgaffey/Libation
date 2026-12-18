using AudioPlayer;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibationMobile.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LibationMobile.ViewModels;

/// <summary>
/// Settings → Debug, shown once debug mode is on: the phone tests, listening to each format they made at the speed in
/// use, and the quality of the smaller copies of books listened to.
/// </summary>
public partial class DebugViewModel(MobileSettings settings, Func<string?> bookPath, Action pauseBook) : ObservableObject
{
	[ObservableProperty]
	private string results = "Tests a minute of the book that is open (or any downloaded one): about two minutes. Results also go to the server.";

	[ObservableProperty]
	[NotifyCanExecuteChangedFor(nameof(RunTestsCommand))]
	[NotifyPropertyChangedFor(nameof(RunText))]
	private bool isRunning;

	public string RunText => IsRunning ? "Running… tap to stop" : "Run phone tests";

	private CancellationTokenSource? cancel;

	[RelayCommand]
	private async Task RunTests()
	{
		if (IsRunning)
		{
			cancel?.Cancel();
			return;
		}
		if (bookPath() is not { } path)
		{
			Results = "Download a book first: the tests use a minute of one.";
			return;
		}
		pauseBook();
		IsRunning = true;
		cancel = new CancellationTokenSource();
		Results = "";
		await PhoneTests.RunAsync(path, line => Avalonia.Threading.Dispatcher.UIThread.Post(() => Results += line + "\n"), cancel.Token);
		IsRunning = false;
		OnPropertyChanged(nameof(Samples));
	}

	/// <summary>The excerpts the tests encoded, to hear at the speed in use.</summary>
	public IReadOnlyList<string> Samples => PhoneTests.Formats
		.Where(f => File.Exists(Path.Combine(PhoneTests.SamplesDirectory, f.FileName)))
		.Select(f => f.Name)
		.ToList();

	[ObservableProperty]
	private string? playingSample;

	private AudioFilePlayer? samplePlayer;

	/// <summary>Play the excerpt in <paramref name="name"/> at the speed in use; again to stop.</summary>
	[RelayCommand]
	private void PlaySample(string name)
	{
		var wasPlaying = PlayingSample;
		StopSample();
		if (wasPlaying == name || PhoneTests.Formats.FirstOrDefault(f => f.Name == name) is not { } format)
			return;
		pauseBook();
		try
		{
			samplePlayer = new AudioFilePlayer(AudioBackend.OpenSource(Path.Combine(PhoneTests.SamplesDirectory, format.FileName)),
				AudioBackend.CreateOutput, AudioBackend.CreateStretcher) { Speed = settings.Speed };
			samplePlayer.Play();
			PlayingSample = name;
		}
		catch (Exception ex)
		{
			Results = $"Could not play {name}: {ex.Message}\n" + Results;
		}
	}

	[RelayCommand]
	public void StopSample()
	{
		samplePlayer?.Dispose();
		samplePlayer = null;
		PlayingSample = null;
	}

	/// <summary>Where a computer can fetch the downloaded books from, while debug mode is on and the app is open.</summary>
	public string ServerText => BookServer.IsRunning
		? $"Serving books at {string.Join(", ", BookServer.Addresses)} (/books lists them; needs the device key)"
		: "Book server off";

	public void Refresh() => OnPropertyChanged(nameof(ServerText));

	/// <summary>Quality kept for books listened to, in kbps, mono HE-AAC below 48 and AAC from 48 up.</summary>
	public int ListenedKbps
	{
		get => settings.ListenedKbps;
		set
		{
			settings.ListenedKbps = Math.Clamp(value / 8 * 8, 16, 128);
			OnPropertyChanged();
			OnPropertyChanged(nameof(ListenedText));
		}
	}

	public string ListenedText => $"Books listened to are kept at {ListenedKbps} kbps mono ({ListenedKbps * 0.45:0} MB per hour)";
}
