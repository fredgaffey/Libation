using LibationMobile.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace LibationMobile.Tests;

[TestClass]
public class FeedbackNotesTests
{
	private static FeedbackNote Note(string id, double position, string text) => new(id, DateTimeOffset.Parse("2026-12-25T10:00:00+11:00"),
		"remote-ardu", "ArduPilot", "bm_george-0ae19478bf.m4b", "bm_george", position, "3. Phase lag", 41.26, 4.5, text);

	[TestMethod]
	public void Notes_are_kept_edited_and_deleted_per_book()
	{
		var folder = Path.Combine(Path.GetTempPath(), "feedback-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		try
		{
			var notes = new FeedbackNotes(folder);
			notes.Save(Note("b", 900, "second"));
			notes.Save(Note("a", 100, "first"));
			notes.Save(Note("x", 5, "other book") with { BookId = "B0X" });
			CollectionAssert.AreEqual(new[] { "first", "second" }, notes.For("remote-ardu").Select(n => n.Text).ToArray());

			var edited = notes.Save(Note("a", 999, "first, reworded"));
			Assert.AreEqual(100, edited.Position);    // an edit keeps the place it was written at
			Assert.IsNotNull(edited.Edited);
			// Kept on disk: a new instance reads them back.
			Assert.AreEqual("first, reworded", new FeedbackNotes(folder).For("remote-ardu")[0].Text);

			Assert.AreEqual(4, notes.Waiting());    // no log server here: every add and edit waits to be sent
			notes.Delete("b");
			Assert.AreEqual(5, notes.Waiting());
			Assert.AreEqual(1, notes.For("remote-ardu").Count);
			Assert.AreEqual(1, notes.For("B0X").Count);
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}

	[TestMethod]
	public void A_line_holds_the_action_and_every_field()
	{
		var line = FeedbackNotes.LineFor("add", Note("a", 1234.56, "Say \"gyro\" more slowly"));
		using var json = JsonDocument.Parse(line);
		var root = json.RootElement;
		CollectionAssert.AreEqual(new[] { "Action", "Id", "At", "BookId", "Title", "File", "Voice", "Position", "Chapter", "ChapterSeconds", "Page", "PdfPage", "PagePosition", "Speed", "Text", "Edited" },
			root.EnumerateObject().Select(p => p.Name).ToArray());
		Assert.AreEqual("add", root.GetProperty("Action").GetString());
		Assert.AreEqual(1234.6, root.GetProperty("Position").GetDouble());
		Assert.AreEqual(41.3, root.GetProperty("ChapterSeconds").GetDouble(), 0.001);
		Assert.AreEqual(JsonValueKind.Null, root.GetProperty("Edited").ValueKind);
		Console.WriteLine(line);
	}
}

[TestClass]
public class Mp4ChaptersTests
{
	private static byte[] Box(string type, params byte[][] parts)
	{
		var body = parts.SelectMany(p => p).ToArray();
		var box = new byte[8 + body.Length];
		System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
		System.Text.Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
		body.CopyTo(box, 8);
		return box;
	}

	private static byte[] U32(uint v) { var b = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }
	private static byte[] U64(ulong v) { var b = new byte[8]; System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(b, v); return b; }

	[TestMethod]
	public void Nero_chapters_are_read_in_their_own_units()
	{
		// mvhd version 0: flags, created, modified, timescale 1000, duration 3600 s.
		var mvhd = Box("mvhd", U32(0), U32(0), U32(0), U32(1000), U32(3_600_000), new byte[80]);
		static byte[] Mark(double seconds, string title)
			=> U64((ulong)(seconds * 1e7)).Concat(new[] { (byte)System.Text.Encoding.UTF8.GetByteCount(title) }).Concat(System.Text.Encoding.UTF8.GetBytes(title)).ToArray();
		var chpl = Box("chpl", new byte[] { 1, 0, 0, 0 }, U32(0), new byte[] { 3 }, Mark(0, "1. Gyro"), Mark(1029.342, "2. Stick"), Mark(2000, "3. Phase lag"));
		var file = Box("ftyp", System.Text.Encoding.ASCII.GetBytes("M4B ")).Concat(Box("moov", mvhd, Box("udta", chpl))).Concat(Box("mdat", new byte[16])).ToArray();
		var chapters = Mp4Chapters.Read(new MemoryStream(file))!;
		CollectionAssert.AreEqual(new[] { "1. Gyro", "2. Stick", "3. Phase lag" }, chapters.Select(c => c.Title).ToArray());
		Assert.AreEqual(1029.342, chapters[0].Duration.TotalSeconds, 0.001);
		Assert.AreEqual(2000, chapters[2].StartOffset.TotalSeconds, 0.001);
		Assert.AreEqual(1600, chapters[2].Duration.TotalSeconds, 0.001);    // the last runs to the file's end
		Assert.IsNull(Mp4Chapters.Read(new MemoryStream(Box("ftyp", new byte[4]))));
	}
}
