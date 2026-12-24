using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace LibationMobile.Services;

/// <summary>
/// A note on a book, written while listening, for the next version of it: where in the book (taken when the note
/// button was tapped, not when it was saved) and in which recording.
/// </summary>
/// <param name="Id">Stays the same through edits, so a later edit or delete names the note it changes.</param>
/// <param name="At">When the note button was tapped.</param>
/// <param name="File">The recording's file name: for a book from Fred's server it names the version (it carries a hash).</param>
/// <param name="Voice">The voice playing: a recorded voice's id ("bm_george"), else the narrator.</param>
/// <param name="Position">Seconds into the book.</param>
/// <param name="ChapterSeconds">Seconds into <paramref name="Chapter"/>.</param>
/// <param name="Speed">The speed then: at 3.5 to 6x the passage meant is usually a little before the position.</param>
/// <param name="Edited">When the text was last changed, if it was.</param>
public record FeedbackNote(string Id, DateTimeOffset At, string BookId, string? Title, string? File, string? Voice,
	double Position, string? Chapter, double? ChapterSeconds, double Speed, string Text, DateTimeOffset? Edited = null,
	int? Page = null, int? PdfPage = null, double? PagePosition = null);

/// <summary>A note as it is sent: what happened to it ("add", "edit", "delete"), then the note.</summary>
/// <param name="Page">The printed page number then (the PDF page less the front matter), when the book's companion has page marks.</param>
/// <param name="PagePosition">How far down that page, 0 the top, 1 the bottom.</param>
public record FeedbackLine(string Action, string Id, DateTimeOffset At, string BookId, string? Title, string? File, string? Voice,
	double Position, string? Chapter, double? ChapterSeconds, int? Page, int? PdfPage, double? PagePosition, double Speed, string Text, DateTimeOffset? Edited);

/// <summary>
/// The notes, kept on the phone in feedback.json first, so nothing is lost offline, then each add, edit and delete
/// sent to the log server as one line of kind "feedback" (<c>sw logs DEVICE kind=feedback</c>). Each line waits in
/// feedback-outbox.jsonl until the server has said it has it: sent at once, then tried again every minute and at start-up.
/// </summary>
public class FeedbackNotes(string dataDirectory)
{
	/// <summary>Set at start-up; the player writes here.</summary>
	public static FeedbackNotes? Current { get; set; }

	private readonly string path = Path.Combine(dataDirectory, "feedback.json");
	private readonly string outbox = Path.Combine(dataDirectory, "feedback-outbox.jsonl");
	private readonly Lock locker = new();
	private int flushing;
	private static readonly TimeSpan RetryEvery = TimeSpan.FromMinutes(1);

	/// <summary>Send what is waiting, now and then every minute while anything is.</summary>
	public void Start() => _ = System.Threading.Tasks.Task.Run(async () =>
	{
		while (true)
		{
			await FlushAsync();
			await System.Threading.Tasks.Task.Delay(RetryEvery);
		}
	});

	/// <summary>Lines not yet on the server.</summary>
	public int Waiting()
	{
		lock (locker)
			return File.Exists(outbox) ? File.ReadLines(outbox).Count(l => l.Length > 0) : 0;
	}

	/// <summary>Each waiting line to the server; those it has are taken off the outbox.</summary>
	public async System.Threading.Tasks.Task FlushAsync()
	{
		if (Interlocked.Exchange(ref flushing, 1) == 1)
			return;
		try
		{
			List<string> lines;
			lock (locker)
				lines = File.Exists(outbox) ? File.ReadLines(outbox).Where(l => l.Length > 0).ToList() : [];
			var sent = new HashSet<string>();
			foreach (var line in lines)
			{
				var split = line.IndexOf(' ');
				if (split > 0 && long.TryParse(line[..split], out var at) && await RemoteLog.SendNowAsync("feedback", line[(split + 1)..], at))
					sent.Add(line);
				else if (split <= 0)
					sent.Add(line);    // unreadable: dropped rather than tried for ever
				else
					break;    // offline: the rest wait too, in order
			}
			if (sent.Count == 0)
				return;
			lock (locker)
			{
				// Lines added while sending stay.
				var left = File.ReadLines(outbox).Where(l => l.Length > 0 && !sent.Contains(l)).ToList();
				if (left.Count == 0)
					File.Delete(outbox);
				else
				{
					File.WriteAllLines(outbox + ".tmp", left);
					File.Move(outbox + ".tmp", outbox, overwrite: true);
				}
			}
		}
		catch (IOException ex)
		{
			Console.WriteLine($"Feedback notes not sent yet: {ex.Message}");
		}
		finally
		{
			Volatile.Write(ref flushing, 0);
		}
	}

	public IReadOnlyList<FeedbackNote> For(string bookId)
		=> All().Where(n => n.BookId == bookId).OrderBy(n => n.Position).ToList();

	public IReadOnlyList<FeedbackNote> All()
	{
		lock (locker)
		{
			try
			{
				return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), FeedbackJsonContext.Default.ListFeedbackNote) ?? [] : [];
			}
			catch (Exception ex) when (ex is IOException or JsonException)
			{
				Console.WriteLine($"Feedback notes could not be read: {ex.Message}");
				return [];
			}
		}
	}

	/// <summary>A new note, or one already saved with new text (the same id).</summary>
	public FeedbackNote Save(FeedbackNote note)
	{
		string action;
		lock (locker)
		{
			var notes = All().ToList();
			var at = notes.FindIndex(n => n.Id == note.Id);
			if (at >= 0)
			{
				note = notes[at] with { Text = note.Text, Edited = DateTimeOffset.Now };
				notes[at] = note;
				action = "edit";
			}
			else
			{
				notes.Add(note);
				action = "add";
			}
			Write(notes);
		}
		Send(action, note);
		return note;
	}

	public void Delete(string id)
	{
		FeedbackNote? gone;
		lock (locker)
		{
			var notes = All().ToList();
			gone = notes.FirstOrDefault(n => n.Id == id);
			if (gone is null)
				return;
			notes.Remove(gone);
			Write(notes);
		}
		Send("delete", gone);
	}

	private void Write(List<FeedbackNote> notes)
	{
		var temp = path + ".tmp";
		File.WriteAllText(temp, JsonSerializer.Serialize(notes, FeedbackJsonContext.Default.ListFeedbackNote));
		File.Move(temp, path, overwrite: true);
	}

	internal static string LineFor(string action, FeedbackNote n)
		=> JsonSerializer.Serialize(new FeedbackLine(action, n.Id, n.At, n.BookId, n.Title, n.File, n.Voice, Math.Round(n.Position, 1), n.Chapter,
			n.ChapterSeconds is { } s ? Math.Round(s, 1) : null, n.Page, n.PdfPage, n.PagePosition is { } f ? Math.Round(f, 2) : null, n.Speed, n.Text, n.Edited), FeedbackJsonContext.Default.FeedbackLine);

	/// <summary>Into the outbox (time sent, a space, the line), then to the server at once if it can be reached.</summary>
	private void Send(string action, FeedbackNote note)
	{
		lock (locker)
			File.AppendAllText(outbox, $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} {LineFor(action, note)}\n");
		_ = FlushAsync();
	}
}

[JsonSerializable(typeof(List<FeedbackNote>))]
[JsonSerializable(typeof(FeedbackLine))]
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
internal partial class FeedbackJsonContext : JsonSerializerContext;
