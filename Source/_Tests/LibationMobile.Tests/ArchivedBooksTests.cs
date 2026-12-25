using LibationMobile.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;

namespace LibationMobile.Tests;

[TestClass]
public class ArchivedBooksTests
{
	[TestMethod]
	public void Archived_books_are_kept_and_left_out_of_the_listening_log()
	{
		var folder = Path.Combine(Path.GetTempPath(), "archive-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		try
		{
			var archive = new ArchivedBooks(folder);
			archive.Add("B0SECRET");
			Assert.IsTrue(new ArchivedBooks(folder).Contains("B0SECRET"));    // on disk
			File.WriteAllText(Path.Combine(folder, "listening-log.json"), """
				[{"BookId":"B0SECRET","Started":"2026-12-25T09:00:00+11:00","Ended":"2026-12-25T09:30:00+11:00","BookSeconds":3000,"SpentSeconds":1800},
				 {"BookId":"B0OPEN","Started":"2026-12-25T10:00:00+11:00","Ended":"2026-12-25T10:30:00+11:00","BookSeconds":3000,"SpentSeconds":1800}]
				""");
			var log = new ListeningLog(Path.Combine(folder, "listening-log.json"));
			Assert.AreEqual(2, log.Sessions.Count);
			log.IsHidden = archive.Contains;
			Assert.AreEqual("B0OPEN", log.Sessions[0].BookId);
			Assert.AreEqual(1, log.Sessions.Count);
			archive.Remove("B0SECRET");
			Assert.AreEqual(2, log.Sessions.Count);    // restored: its listening shows again
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}
}
