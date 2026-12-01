using LibationMobile.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Diagnostics;
using System.Security.Cryptography;

namespace LibationMobile.Tests;

[TestClass]
public class FastAesTests
{
	/// <summary>Byte for byte what .NET's AES gives, for frames of every awkward length, as AAXClean decrypts them.</summary>
	[TestMethod]
	public void MatchesDotNetAes()
	{
		var random = new Random(11);
		for (var trial = 0; trial < 200; trial++)
		{
			var key = new byte[16];
			var iv = new byte[16];
			random.NextBytes(key);
			random.NextBytes(iv);
			var frame = new byte[random.Next(0, 1500)];
			random.NextBytes(frame);

			var expected = (byte[])frame.Clone();
			var whole = expected.Length & ~15;
			using (var aes = Aes.Create())
			{
				aes.Key = key;
				if (whole > 0)
					aes.DecryptCbc(expected.AsSpan(0, whole), iv, expected.AsSpan(0, whole), PaddingMode.None);
			}
			var soft = (byte[])frame.Clone();
			using var fast = new FastAesCbc(key, iv);
			fast.Decrypt(frame);
			CollectionAssert.AreEqual(expected, frame, $"trial {trial}, {frame.Length} bytes");
			using var tables = new FastAesCbc(key, iv, software: true);
			tables.Decrypt(soft);
			CollectionAssert.AreEqual(expected, soft, $"tables, trial {trial}, {soft.Length} bytes");
		}
	}

	[TestMethod]
	public void IsFast()
	{
		Assert.IsTrue(FastAesCbc.IsHardware, "this Mac has AES instructions");
		var key = new byte[16];
		var iv = new byte[16];
		var frame = new byte[400];
		using var fast = new FastAesCbc(key, iv);
		var timer = Stopwatch.StartNew();
		for (var i = 0; i < 250_000; i++)
			fast.Decrypt(frame);
		var mbs = 250_000 * 400 / timer.Elapsed.TotalSeconds / 1e6;
		Console.WriteLine($"FastAesCbc: {mbs:0} MB/s");
		Assert.IsTrue(mbs > 200, $"{mbs:0} MB/s");
		using var tables = new FastAesCbc(key, iv, software: true);
		timer.Restart();
		for (var i = 0; i < 50_000; i++)
			tables.Decrypt(frame);
		var soft = 50_000 * 400 / timer.Elapsed.TotalSeconds / 1e6;
		Assert.IsTrue(soft > 30, $"tables: {soft:0} MB/s");
	}
}
