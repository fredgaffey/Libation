using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibationMobile.Services;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace LibationMobile.ViewModels;

/// <summary>A book in the Archive: the library's row for it, and whether it can be deleted for good (a book from Fred's own server).</summary>
public partial class ArchivedRow(BookItemViewModel item) : ObservableObject
{
	public BookItemViewModel Item { get; } = item;
	public string Asin => Item.Book.Asin;
	public string Title => Item.Title;
	public bool CanDeleteForGood { get; } = RemoteBooks.Owns(item.Book.Asin);

	/// <summary>Delete was tapped once: the next tap deletes for good.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(DeleteText))]
	private bool isConfirmingDelete;

	public string DeleteText => IsConfirmingDelete ? "Delete for good" : "Delete";
}

/// <summary>
/// Deleting a book from the library, and the Archive it goes to (Services/ArchivedBooks.cs). The Archive opens only
/// after Face ID (or the passcode), each time.
/// </summary>
public partial class MainViewModel
{
	private ArchivedBooks archivedBooks = null!;

	[ObservableProperty]
	private bool isArchiveOpen;

	[ObservableProperty]
	private IReadOnlyList<ArchivedRow> archivedRows = [];

	public bool IsArchiveEmpty => ArchivedRows.Count == 0;

	partial void OnArchivedRowsChanged(IReadOnlyList<ArchivedRow> value) => OnPropertyChanged(nameof(IsArchiveEmpty));

	private void SetUpArchive(string dataDirectory)
	{
		archivedBooks = new ArchivedBooks(dataDirectory);
		Library.Archived = archivedBooks;
		listeningLog.IsHidden = archivedBooks.Contains;
	}

	/// <summary>The row menu's "Delete from library": the player stops if it is this book, the download goes, the book goes to the Archive.</summary>
	[RelayCommand]
	private void DeleteFromLibrary(BookItemViewModel item)
	{
		if (NowPlaying?.Book.Id == item.Book.Asin)
		{
			NowPlaying.Dispose();
			NowPlaying = null;
		}
		Library.ArchiveBook(item);
		Library.Message = $"{item.Title} was deleted from your library. It is in the Archive (⋯ at the top), where you can restore it.";
		RefreshPlayableBooks();
	}

	[RelayCommand]
	private async Task OpenArchive()
	{
		if (DeviceOwnerCheck.Platform is not { } check)
		{
			Library.Message = "The Archive needs Face ID or a passcode, which this phone does not offer the app.";
			return;
		}
		if (!await check.ConfirmAsync("Open the Archive of deleted books"))
			return;
		ShowArchiveRows();
		IsArchiveOpen = true;
	}

	private void ShowArchiveRows()
		=> ArchivedRows = Library.ArchivedItems().Select(i => new ArchivedRow(i)).ToList();

	[RelayCommand]
	private void RestoreBook(ArchivedRow row)
	{
		Library.RestoreBook(row.Asin);
		ShowArchiveRows();
		RefreshPlayableBooks();
		Library.Message = $"{row.Title} is back in your library.";
	}

	/// <summary>Delete for a book from Fred's server: the first tap asks, the second deletes its files and entry for good.</summary>
	[RelayCommand]
	private void DeleteArchivedBook(ArchivedRow row)
	{
		if (!row.CanDeleteForGood)
			return;
		if (!row.IsConfirmingDelete)
		{
			foreach (var other in ArchivedRows)
				other.IsConfirmingDelete = false;
			row.IsConfirmingDelete = true;
			return;
		}
		Library.DeleteForGood(row.Asin);
		ShowArchiveRows();
		Library.Message = $"{row.Title} was deleted for good.";
	}

	[RelayCommand]
	private void CloseArchive()
	{
		IsArchiveOpen = false;
		// Nothing of it stays on screen or in memory for the next look.
		ArchivedRows = [];
	}
}
