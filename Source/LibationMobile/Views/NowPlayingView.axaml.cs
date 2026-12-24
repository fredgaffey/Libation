using System;
using Avalonia;
using Avalonia.VisualTree;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LibationMobile.ViewModels;
using System.ComponentModel;

namespace LibationMobile.Views;

public partial class NowPlayingView : UserControl
{
	private NowPlayingViewModel? viewModel;

	public NowPlayingView()
	{
		InitializeComponent();
		DataContextChanged += (_, _) =>
		{
			if (viewModel is not null)
				viewModel.PropertyChanged -= ViewModel_PropertyChanged;
			viewModel = DataContext as NowPlayingViewModel;
			if (viewModel is not null)
				viewModel.PropertyChanged += ViewModel_PropertyChanged;
		};

		// Fading out for sleep: a tap anywhere on the player keeps listening.
		AddHandler(PointerPressedEvent, (_, _) =>
		{
			if (viewModel is { IsFadingForSleep: true } fading)
				fading.KeepListening();
		}, RoutingStrategies.Tunnel, handledEventsToo: true);

		// The scrubber seeks only while a finger is on it; see NowPlayingViewModel.IsScrubbing.
		foreach (var slider in new[] { scrubber })
		{
			slider.AddHandler(PointerPressedEvent, (_, _) => SetScrubbing(true), RoutingStrategies.Tunnel, handledEventsToo: true);
			slider.AddHandler(PointerReleasedEvent, (_, _) => SetScrubbing(false), RoutingStrategies.Tunnel, handledEventsToo: true);
			slider.AddHandler(PointerCaptureLostEvent, (_, _) => SetScrubbing(false), RoutingStrategies.Bubble, handledEventsToo: true);
		}
	}

	/// <summary>The keyboard: the note sheet sits above it, so the text, Save and the list stay in view.</summary>
	private Avalonia.Controls.Platform.IInputPane? inputPane;

	protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
	{
		base.OnAttachedToVisualTree(e);
		inputPane = TopLevel.GetTopLevel(this)?.InputPane;
		if (inputPane is not null)
			inputPane.StateChanged += InputPane_StateChanged;
	}

	protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
	{
		base.OnDetachedFromVisualTree(e);
		if (inputPane is not null)
			inputPane.StateChanged -= InputPane_StateChanged;
		inputPane = null;
	}

	private void InputPane_StateChanged(object? sender, Avalonia.Controls.Platform.InputPaneStateEventArgs e)
	{
		var lift = 0.0;
		if (e.NewState == Avalonia.Controls.Platform.InputPaneState.Open && TopLevel.GetTopLevel(this) is { } top
			&& this.TranslatePoint(new Avalonia.Point(0, Bounds.Height), top) is { } bottom)
			lift = Math.Max(0, bottom.Y - e.EndRect.Top);
		// The sheet's padding runs on under the home bar; with the keyboard up it goes under the keyboard instead.
		feedbackSheet.Margin = new Avalonia.Thickness(0, 0, 0, lift > 0 ? lift - 60 : -60);
		feedbackScroll.MaxHeight = lift > 0 ? Math.Max(200, Math.Min(620, Bounds.Height - lift - 40)) : 620;
	}

	private void SetScrubbing(bool scrubbing)
	{
		if (viewModel is not null)
			viewModel.IsScrubbing = scrubbing;
	}

	/// <summary>Open the chapter list at the chapter playing now, not at the top.</summary>
	private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName == nameof(NowPlayingViewModel.IsChapterListOpen) && viewModel is { IsChapterListOpen: true, CurrentChapterRow: { } current })
			Dispatcher.UIThread.Post(() => chapterList.ScrollIntoView(current), DispatcherPriority.Loaded);
		// The note sheet opens with its text box ready, so the keyboard (and its dictation) is up at once.
		if (e.PropertyName == nameof(NowPlayingViewModel.Sheet) && viewModel is { IsFeedbackSheet: true })
			Dispatcher.UIThread.Post(() => feedbackBox.Focus(), DispatcherPriority.Loaded);
	}

	/// <summary>A tap outside a sheet closes it.</summary>
	private void SheetBackdrop_PointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
	{
		viewModel?.CloseSheetCommand.Execute(null);
		e.Handled = true;
	}
}
