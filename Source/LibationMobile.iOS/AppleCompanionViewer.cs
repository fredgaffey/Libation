using CoreGraphics;
using Foundation;
using LibationMobile.Services;
using PdfKit;
using System;
using System.Linq;
using UIKit;

namespace LibationMobile.iOS;

/// <summary>
/// The companion PDF over the app (docs/features/pdf-companion.md): PDFKit's view fills the screen, and a small bar at
/// the bottom holds play/pause, what is being explained, and "Follow". While following, the PDF moves to each mark as
/// the audio reaches it; a finger on the PDF stops that, and Follow goes back to where the audio is.
/// </summary>
public sealed class AppleCompanionViewer : ICompanionViewer
{
	public void Show(CompanionSession session)
	{
		UIApplication.SharedApplication.InvokeOnMainThread(() =>
		{
			var controller = new CompanionController(session) { ModalPresentationStyle = UIModalPresentationStyle.FullScreen };
			Top()?.PresentViewController(controller, true, null);
		});
	}

	private static UIViewController? Top()
	{
		var root = UIApplication.SharedApplication.ConnectedScenes.ToArray()
			.OfType<UIWindowScene>()
			.SelectMany(s => s.Windows)
			.FirstOrDefault(w => w.IsKeyWindow)?.RootViewController;
		while (root?.PresentedViewController is { } presented)
			root = presented;
		return root;
	}

	private sealed class CompanionController(CompanionSession session) : UIViewController
	{
		/// <summary>A mark is put this far below the top of the screen, so the lines just before it stay in view.</summary>
		private const double MARK_FROM_TOP = 0.18;

		private PdfView pdf = null!;
		private UIButton play = null!, follow = null!, close = null!;
		private UILabel label = null!;
		private NSTimer? timer;
		private bool following = true;
		private int shownMark = -2;
		/// <summary>The soft highlight on the line being read, when the marks have lines; and where it is.</summary>
		private PdfAnnotation? highlight;
		private PageSpot? highlighted;

		public override void ViewDidLoad()
		{
			base.ViewDidLoad();
			View!.BackgroundColor = UIColor.SystemBackground;

			pdf = new PdfView
			{
				TranslatesAutoresizingMaskIntoConstraints = false,
				AutoScales = true,
				DisplayMode = PdfDisplayMode.SinglePageContinuous,
				DisplayDirection = PdfDisplayDirection.Vertical,
				Document = new PdfDocument(NSUrl.FromFilename(session.PdfPath)),
			};
			View.AddSubview(pdf);

			// Any touch that moves the PDF is the listener reading on their own: stop following. Recognised alongside
			// PDFKit's own gestures, so scrolling and zooming work as usual.
			foreach (var gesture in new UIGestureRecognizer[] { new UIPanGestureRecognizer(Touched), new UIPinchGestureRecognizer(Touched) })
			{
				gesture.CancelsTouchesInView = false;
				gesture.ShouldRecognizeSimultaneously = (_, _) => true;
				pdf.AddGestureRecognizer(gesture);
			}

			var bar = new UIVisualEffectView(UIBlurEffect.FromStyle(UIBlurEffectStyle.SystemThickMaterial))
			{
				TranslatesAutoresizingMaskIntoConstraints = false,
			};
			bar.Layer.CornerRadius = 22;
			bar.ClipsToBounds = true;
			View.AddSubview(bar);

			play = Button("play.fill", () => { session.PlayPause(); Refresh(); });
			follow = UIButton.FromType(UIButtonType.System);
			follow.SetTitle("Follow", UIControlState.Normal);
			follow.TitleLabel!.Font = UIFont.BoldSystemFontOfSize(15);
			follow.TranslatesAutoresizingMaskIntoConstraints = false;
			follow.TouchUpInside += (_, _) => { following = true; shownMark = -2; Refresh(); };
			label = new UILabel
			{
				TranslatesAutoresizingMaskIntoConstraints = false,
				Font = UIFont.PreferredFootnote,
				TextColor = UIColor.SecondaryLabel,
				Lines = 1,
				UserInteractionEnabled = true,
			};
			// Tapping the label replays from the start of what it names.
			label.AddGestureRecognizer(new UITapGestureRecognizer(() =>
			{
				var at = CompanionMarks.IndexAt(session.Marks, session.Position());
				if (at >= 0)
				{
					session.Seek(session.Marks[at].Seconds);
					following = true;
					shownMark = -2;
					Refresh();
				}
			}));
			bar.ContentView.AddSubviews(play, label, follow);

			close = Button("xmark", () => DismissViewController(true, null));
			close.BackgroundColor = UIColor.SystemBackground.ColorWithAlpha(0.8f);
			close.Layer.CornerRadius = 18;
			View.AddSubview(close);

			var guide = View.SafeAreaLayoutGuide;
			NSLayoutConstraint.ActivateConstraints(
			[
				pdf.TopAnchor.ConstraintEqualTo(View.TopAnchor),
				pdf.BottomAnchor.ConstraintEqualTo(View.BottomAnchor),
				pdf.LeadingAnchor.ConstraintEqualTo(View.LeadingAnchor),
				pdf.TrailingAnchor.ConstraintEqualTo(View.TrailingAnchor),

				bar.LeadingAnchor.ConstraintEqualTo(guide.LeadingAnchor, 12),
				bar.TrailingAnchor.ConstraintEqualTo(guide.TrailingAnchor, -12),
				bar.BottomAnchor.ConstraintEqualTo(guide.BottomAnchor, -8),
				bar.HeightAnchor.ConstraintEqualTo(44),

				play.LeadingAnchor.ConstraintEqualTo(bar.ContentView.LeadingAnchor, 4),
				play.CenterYAnchor.ConstraintEqualTo(bar.ContentView.CenterYAnchor),
				play.WidthAnchor.ConstraintEqualTo(44),
				play.HeightAnchor.ConstraintEqualTo(44),
				label.LeadingAnchor.ConstraintEqualTo(play.TrailingAnchor, 2),
				label.CenterYAnchor.ConstraintEqualTo(bar.ContentView.CenterYAnchor),
				label.TrailingAnchor.ConstraintLessThanOrEqualTo(follow.LeadingAnchor, -8),
				follow.TrailingAnchor.ConstraintEqualTo(bar.ContentView.TrailingAnchor, -14),
				follow.CenterYAnchor.ConstraintEqualTo(bar.ContentView.CenterYAnchor),

				close.TopAnchor.ConstraintEqualTo(guide.TopAnchor, 6),
				close.LeadingAnchor.ConstraintEqualTo(guide.LeadingAnchor, 10),
				close.WidthAnchor.ConstraintEqualTo(36),
				close.HeightAnchor.ConstraintEqualTo(36),
			]);
			follow.SetContentCompressionResistancePriority((float)UILayoutPriority.Required, UILayoutConstraintAxis.Horizontal);
		}

		private static UIButton Button(string symbol, Action tapped)
		{
			var button = UIButton.FromType(UIButtonType.System);
			button.SetImage(UIImage.GetSystemImage(symbol, UIImageSymbolConfiguration.Create(UIFont.SystemFontOfSize(17, UIFontWeight.Semibold))), UIControlState.Normal);
			button.TintColor = UIColor.Label;
			button.TranslatesAutoresizingMaskIntoConstraints = false;
			button.TouchUpInside += (_, _) => tapped();
			return button;
		}

		private void Touched(UIGestureRecognizer gesture)
		{
			if (gesture.State == UIGestureRecognizerState.Began && following)
			{
				following = false;
				Refresh();
			}
		}

		public override void ViewDidAppear(bool animated)
		{
			base.ViewDidAppear(animated);
			timer = NSTimer.CreateRepeatingScheduledTimer(0.5, _ => Refresh());
			Refresh();
		}

		public override void ViewWillDisappear(bool animated)
		{
			base.ViewWillDisappear(animated);
			timer?.Invalidate();
			timer = null;
		}

		private void Refresh()
		{
			var playing = session.IsPlaying();
			play.SetImage(UIImage.GetSystemImage(playing ? "pause.fill" : "play.fill"), UIControlState.Normal);
			var at = CompanionMarks.IndexAt(session.Marks, session.Position());
			label.Text = at >= 0 ? session.Marks[at].Label ?? $"Page {session.Marks[at].Page}" : session.Marks.Count > 0 ? "Starts soon" : "";
			follow.Hidden = following || session.Marks.Count == 0;
			if (following && at >= 0 && at != shownMark)
			{
				// The first jump (opening, or Follow) is instant; later ones glide.
				GoTo(session.Marks[at], animated: shownMark >= 0);
				shownMark = at;
			}
			Highlight(session.LineAt?.Invoke(session.Position()));
		}

		/// <summary>A pale band over the line being read, moved as the audio moves on. Drawn whether following or not.</summary>
		private void Highlight(PageSpot? spot)
		{
			if (spot is not { LineTop: { } top, LineBottom: { } bottom } || pdf.Document is not { } document)
			{
				if (highlight is not null)
				{
					highlight.Page?.RemoveAnnotation(highlight);
					highlight = null;
					highlighted = null;
				}
				return;
			}
			if (highlighted is { } was && was.PdfPage == spot.PdfPage && was.LineTop == top && was.LineBottom == bottom)
				return;
			if (document.GetPage(Math.Clamp(spot.PdfPage - 1, 0, (int)document.PageCount - 1)) is not { } page)
				return;
			highlight?.Page?.RemoveAnnotation(highlight);
			var box = page.GetBoundsForBox(PdfDisplayBox.Crop);
			var bounds = new CGRect(box.X, box.Y + box.Height * (1 - bottom), box.Width, Math.Max(1, box.Height * (bottom - top)));
			highlight = new PdfAnnotation(bounds, PdfAnnotationSubtype.Highlight.GetConstant()!, null)
			{
				Color = UIColor.SystemYellow.ColorWithAlpha(0.28f),
			};
			page.AddAnnotation(highlight);
			highlighted = spot;
		}

		private void GoTo(CompanionMark mark, bool animated)
		{
			if (pdf.Document is not { } document || document.PageCount == 0)
				return;
			var page = document.GetPage(Math.Clamp(mark.Page - 1, 0, (int)document.PageCount - 1));
			if (page is null)
				return;
			var box = page.GetBoundsForBox(PdfDisplayBox.Crop);
			// PDF page space has its origin at the bottom left; y in the marks is from the top.
			var destination = new PdfDestination(page, new CGPoint(box.X, box.Y + box.Height * (1 - mark.Y)));
			void Move()
			{
				pdf.GoToDestination(destination);
				// GoTo leaves the place at the very top, under the status bar, and PDFKit may finish moving only after this
				// returns: then put the place just below the bar (a mark inside a page a little further down, so the lines
				// before it stay in view), measured from where the page really is on screen.
				CoreFoundation.DispatchQueue.MainQueue.DispatchAsync(() =>
				{
					if (Scroller(pdf) is not { } scroller)
						return;
					var top = View!.SafeAreaInsets.Top + 46;    // below the close button too
					var lead = mark.Y > 0 ? (pdf.Bounds.Height - top) * MARK_FROM_TOP : 0;
					var onScreen = pdf.ConvertPointFromPage(destination.Point, page);
					// PDFView's own coordinates run from the bottom when its document view is not flipped: take the top-down y.
					var fromTop = pdf.ConvertPointToView(onScreen, View).Y;
					var y = Math.Max(-scroller.AdjustedContentInset.Top, scroller.ContentOffset.Y + (fromTop - top - lead));
					scroller.SetContentOffset(new CGPoint(scroller.ContentOffset.X, y), animated);
				});
			}
			Move();
		}

		/// <summary>PDFKit's own scroll view, inside the PDF view.</summary>
		private static UIScrollView? Scroller(UIView view)
		{
			foreach (var child in view.Subviews)
				if ((child as UIScrollView ?? Scroller(child)) is { } found)
					return found;
			return null;
		}

	}
}
