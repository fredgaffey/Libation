using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using System;
using System.IO;

namespace LibationMobile.Views;

/// <summary>
/// A picture of the screen as it was left, shown the moment the app opens while the real screen is built behind it:
/// building it takes about a third of a second after the framework is up, and the picture is ready long before.
/// Taken each time the app goes to the background; skipped if the screen has changed size since.
/// </summary>
public static class LaunchSnapshot
{
	/// <summary>Pixels per point of the picture: sharp enough for the moment it is up, and quick to read back.</summary>
	private const double SCALE = 2;

	private static string Path => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "launch-snapshot.png");

	/// <summary>Save what <paramref name="view"/> shows now. Quietly does nothing if it cannot.</summary>
	public static void Save(Control view)
	{
		try
		{
			var size = view.Bounds.Size;
			if (size.Width < 100 || size.Height < 100)
				return;
			var pixels = new PixelSize((int)(size.Width * SCALE), (int)(size.Height * SCALE));
			using var bitmap = new RenderTargetBitmap(pixels, new Vector(96 * SCALE, 96 * SCALE));
			bitmap.Render(view);
			var temporary = Path + ".partial";
			bitmap.Save(temporary);
			File.Move(temporary, Path, overwrite: true);
		}
		catch (Exception ex)
		{
			Console.WriteLine($"Launch picture not saved: {ex.Message}");
		}
	}

	/// <summary>The last picture, to stand in for the screen while it is built; null if there is none.</summary>
	public static Control? Load()
	{
		try
		{
			if (!File.Exists(Path))
				return null;
			var bitmap = new Bitmap(Path);
			return new Image { Source = bitmap, Stretch = Stretch.Fill, IsHitTestVisible = false };
		}
		catch (Exception ex)
		{
			Console.WriteLine($"Launch picture not read: {ex.Message}");
			File.Delete(Path);
			return null;
		}
	}
}
