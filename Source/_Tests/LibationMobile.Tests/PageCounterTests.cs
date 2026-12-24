using LibationMobile.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Linq;

namespace LibationMobile.Tests;

[TestClass]
public class PageCounterTests
{
	[TestMethod]
	public void Page_marks_split_the_time_over_pages_without_a_mark()
	{
		// Front matter is 4 pages; page 7 is a picture with no mark, so 6 to 8 shares its time between 6 and 7.
		var marks = BookMarks.Parse("""{"pages":12,"front":4,"printed":8,"voices":{"bm_george":[[0,5],[100,6],[300,8]]}}""");
		var counter = marks.Counter("bm_george", 500)!;
		Assert.IsNull(counter.At(-1));
		var start = counter.At(50)!;
		Assert.AreEqual((5, 1, 0.5), (start.PdfPage, start.Printed, start.Fraction));
		Assert.AreEqual("Page 1 of 8", counter.Text(start));
		var picture = counter.At(250)!;    // three quarters of 100..300 is half way through page 7
		Assert.AreEqual(7, picture.PdfPage);
		Assert.AreEqual(0.5, picture.Fraction, 1e-9);
		var last = counter.At(400)!;    // the last page runs to the end of the book
		Assert.AreEqual((8, 4), (last.PdfPage, last.Printed));
		Assert.AreEqual(0.5, last.Fraction, 1e-9);
		Assert.IsNull(marks.Counter("af_heart", 500));
	}

	[TestMethod]
	public void Lines_give_the_page_and_the_place_on_it()
	{
		var marks = BookMarks.Parse("""
			{"pages":10,"front":2,"printed":8,
			 "lines":{"bm_george":[[10,3,0.10,0.14],[14,3,0.14,0.18],[20,4,0.05,0.09]]},
			 "voices":{"bm_george":[[10,3],[20,4]]}}
			""");
		var counter = marks.Counter("bm_george", 30)!;
		Assert.IsTrue(counter.HasLines);
		var spot = counter.At(12)!;    // half way through the first line
		Assert.AreEqual((3, 1, 0.10, 0.14), (spot.PdfPage, spot.Printed, spot.LineTop!.Value, spot.LineBottom!.Value));
		Assert.AreEqual(0.12, spot.Fraction, 1e-9);
		Assert.AreEqual(4, counter.At(25)!.PdfPage);
		Assert.AreEqual("Front matter", counter.Text(new PageSpot(2, 0, 0)));
		// The viewer turns the page at the first line of each page.
		var turns = marks.Place("bm_george", []);
		CollectionAssert.AreEqual(new[] { 10.0, 20.0 }, turns.Select(t => t.Seconds).ToArray());
		CollectionAssert.AreEqual(new[] { "Page 1", "Page 2" }, turns.Select(t => t.Label).ToArray());
	}

	[TestMethod]
	public void Without_front_the_pdf_page_is_shown()
	{
		var counter = BookMarks.Parse("""{"pages":3,"voices":{"espeak":[[0,1],[10,2]]}}""").Counter("espeak", 20)!;
		Assert.AreEqual("Page 2 of 3", counter.Text(counter.At(15)!));
	}
}
