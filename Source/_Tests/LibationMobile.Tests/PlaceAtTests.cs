using LibationMobile.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;

namespace LibationMobile.Tests;

/// <summary>"Where was I at 1:30?": the place in the book at a time of day remembered, as after falling asleep.</summary>
[TestClass]
public class PlaceAtTests
{
	private static readonly TimeZoneInfo Sydney = TimeZoneInfo.CreateCustomTimeZone("test+11", TimeSpan.FromHours(11), "test+11", "test+11");

	private static DateTimeOffset T(int day, int hour, int minute) => new(2026, 11, day, hour, minute, 0, TimeSpan.FromHours(11));

	/// <summary>Played from 12:17 am to 1:32 am at 3.6×, with a mark every five minutes, as last night.</summary>
	private static ListeningSession LastNight()
	{
		var started = T(28, 0, 17);
		var from = TimeSpan.FromHours(11.9);
		var marks = Enumerable.Range(1, 14).Select(i => new ListeningMark(started.AddMinutes(5 * i), from + TimeSpan.FromMinutes(5 * i * 3.6))).ToList();
		return new ListeningSession("B01", "Book", started, T(28, 1, 32), from, from + TimeSpan.FromMinutes(75 * 3.6), 75 * 60 * 3.6, 75 * 60, 3.6f, marks);
	}

	[TestMethod]
	public void FindsThePlaceWhilePlayingLastNight()
	{
		var place = ListeningLog.PlaceAt([LastNight()], new TimeSpan(0, 30, 0), T(28, 15, 0), Sydney);
		Assert.IsNotNull(place);
		Assert.IsTrue(place.WasPlaying);
		Assert.AreEqual(T(28, 0, 30), place.At);
		// 13 minutes in at 3.6x: 46.8 minutes of the book on from where it started.
		Assert.AreEqual(TimeSpan.FromHours(11.9) + TimeSpan.FromMinutes(13 * 3.6), place.Position);
	}

	[TestMethod]
	public void ATimeBeforeMidnightIsTheEveningBefore()
	{
		var evening = new ListeningSession("B01", "Book", T(27, 23, 6), T(28, 0, 15), TimeSpan.Zero, TimeSpan.FromMinutes(69 * 3.6), 0, 0, 3.6f);
		var place = ListeningLog.PlaceAt([evening, LastNight()], new TimeSpan(23, 30, 0), T(28, 15, 0), Sydney);
		Assert.IsNotNull(place);
		Assert.AreEqual(T(27, 23, 30), place.At);
		Assert.AreEqual(TimeSpan.FromMinutes(24 * 3.6), place.Position);
	}

	[TestMethod]
	public void AfterItStoppedGivesWhereItStopped()
	{
		var place = ListeningLog.PlaceAt([LastNight()], new TimeSpan(2, 0, 0), T(28, 15, 0), Sydney);
		Assert.IsNotNull(place);
		Assert.IsFalse(place.WasPlaying);
		Assert.AreEqual(LastNight().To, place.Position);
		Assert.AreEqual(T(28, 1, 32), place.StoppedAt);
	}

	[TestMethod]
	public void ATimeNotListenedAroundFindsNothing()
		=> Assert.IsNull(ListeningLog.PlaceAt([LastNight()], new TimeSpan(18, 0, 0), T(28, 15, 0), Sydney));

	[TestMethod]
	public void LaterInTheDayThanNowLooksAtYesterday()
	{
		// It is 1 am now: 11 pm today has not come yet, so it is last night's.
		var evening = new ListeningSession("B01", "Book", T(27, 22, 0), T(27, 23, 30), TimeSpan.Zero, TimeSpan.FromMinutes(90), 0, 0, 1f);
		var place = ListeningLog.PlaceAt([evening], new TimeSpan(23, 0, 0), T(28, 1, 0), Sydney);
		Assert.IsNotNull(place);
		Assert.AreEqual(T(27, 23, 0), place.At);
		Assert.AreEqual(TimeSpan.FromMinutes(60), place.Position);
	}
}
