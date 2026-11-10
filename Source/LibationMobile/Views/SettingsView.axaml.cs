using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using LibationMobile.ViewModels;
using System;
using System.IO;

namespace LibationMobile.Views;

public partial class SettingsView : UserControl
{
	public SettingsView() => InitializeComponent();

	private async void ExportAccount_Click(object? sender, RoutedEventArgs e)
	{
		if (DataContext is not MainViewModel vm || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
			return;
		try
		{
			var json = await vm.ExportAccountAsync();
			var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
			{
				Title = "Save account for Libation",
				SuggestedFileName = "libation-account.json",
				DefaultExtension = "json",
				FileTypeChoices = [new("JSON") { Patterns = ["*.json"], MimeTypes = ["application/json"] }]
			});
			if (file is null)
				return;
			await using var stream = await file.OpenWriteAsync();
			await using var writer = new StreamWriter(stream);
			await writer.WriteAsync(json);
			ExportStatus.Text = $"Saved to {file.Name}. In Libation: Settings > Accounts > Import. It holds your sign-in, so delete it after.";
		}
		catch (Exception ex)
		{
			ExportStatus.Text = $"Could not export the account: {ex.Message}";
		}
	}
}
