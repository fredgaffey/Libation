using AudioToolbox;
using AVFoundation;
using Foundation;
using LibationMobile.Services;
using System;
using System.IO;

namespace LibationMobile.iOS;

/// <summary>
/// Encodes with Apple's own encoders through AVAudioFile: AAC and HE-AAC into .m4a, Opus into .caf. Each takes only
/// some sample rates (HE-AAC 32 kHz and up, Opus 48 kHz), so the sound is first resampled with Apple's converter.
/// </summary>
public sealed class AppleAudioEncoder : IAudioEncoder
{
	private const uint CHUNK = 8192;

	public unsafe void Encode(ReadOnlySpan<float> mono, int sampleRate, string path, string codec, int bitrate)
	{
		File.Delete(path);
		var (format, rate) = codec switch
		{
			"opus" => (AudioFormatType.Opus, 48000),
			"aach" => (AudioFormatType.MPEG4AAC_HE, Math.Max(sampleRate, 44100)),
			_ => (AudioFormatType.MPEG4AAC, sampleRate),
		};
		var settings = new AudioSettings { Format = format, SampleRate = rate, NumberChannels = 1, EncoderBitRate = bitrate };
		AVAudioFile file;
		NSError? error;
		try
		{
			file = new AVAudioFile(NSUrl.FromFilename(path), settings, AVAudioCommonFormat.PCMFloat32, false, out error);
		}
		catch (Exception)
		{
			throw new IOException($"not possible at {rate} Hz, {bitrate / 1000} kbps");
		}
		using var _ = file;
		if (error is not null)
			throw new IOException(error.LocalizedDescription);

		var samples = rate == sampleRate ? mono.ToArray() : Resample(mono, sampleRate, file.ProcessingFormat);
		using var buffer = new AVAudioPcmBuffer(file.ProcessingFormat, CHUNK);
		var channel = ((float**)buffer.FloatChannelData)[0];
		for (var offset = 0; offset < samples.Length; offset += (int)CHUNK)
		{
			var count = Math.Min((int)CHUNK, samples.Length - offset);
			samples.AsSpan(offset, count).CopyTo(new Span<float>(channel, count));
			buffer.FrameLength = (uint)count;
			if (!file.WriteFromBuffer(buffer, out error) || error is not null)
				throw new IOException(error?.LocalizedDescription ?? "the encoder refused it");
		}
	}

	public IAudioWriter Begin(string path, int sampleRate, int bitrate) => new Writer(path, sampleRate, bitrate);

	private sealed class Writer : IAudioWriter
	{
		private readonly AVAudioFile file;
		private readonly AVAudioPcmBuffer buffer;

		public Writer(string path, int sampleRate, int bitrate)
		{
			File.Delete(path);
			var settings = new AudioSettings { Format = AudioFormatType.MPEG4AAC, SampleRate = sampleRate, NumberChannels = 1, EncoderBitRate = bitrate };
			file = new AVAudioFile(NSUrl.FromFilename(path), settings, AVAudioCommonFormat.PCMFloat32, false, out var error);
			if (error is not null)
				throw new IOException(error.LocalizedDescription);
			buffer = new AVAudioPcmBuffer(file.ProcessingFormat, CHUNK);
		}

		public unsafe void Write(ReadOnlySpan<float> mono)
		{
			var channel = ((float**)buffer.FloatChannelData)[0];
			for (var offset = 0; offset < mono.Length; offset += (int)CHUNK)
			{
				var count = Math.Min((int)CHUNK, mono.Length - offset);
				mono.Slice(offset, count).CopyTo(new Span<float>(channel, count));
				buffer.FrameLength = (uint)count;
				if (!file.WriteFromBuffer(buffer, out var error) || error is not null)
					throw new IOException(error?.LocalizedDescription ?? "the encoder refused it");
			}
		}

		public void Dispose()
		{
			buffer.Dispose();
			file.Dispose();
		}
	}

	/// <summary>Mono samples at <paramref name="fromRate"/>, converted to <paramref name="to"/>'s rate by AVAudioConverter.</summary>
	private static unsafe float[] Resample(ReadOnlySpan<float> mono, int fromRate, AVAudioFormat to)
	{
		using var from = new AVAudioFormat(AVAudioCommonFormat.PCMFloat32, fromRate, 1, false);
		using var converter = new AVAudioConverter(from, to);
		using var input = new AVAudioPcmBuffer(from, (uint)mono.Length);
		mono.CopyTo(new Span<float>(((float**)input.FloatChannelData)[0], mono.Length));
		input.FrameLength = (uint)mono.Length;

		var capacity = (uint)Math.Ceiling(mono.Length * to.SampleRate / fromRate) + 4096;
		using var output = new AVAudioPcmBuffer(to, capacity);
		var given = false;
		converter.ConvertToBuffer(output, out var error, (uint _, out AVAudioConverterInputStatus status) =>
		{
			if (given)
			{
				status = AVAudioConverterInputStatus.EndOfStream;
				return null!;
			}
			given = true;
			status = AVAudioConverterInputStatus.HaveData;
			return input;
		});
		if (error is not null)
			throw new IOException($"resampling: {error.LocalizedDescription}");
		return new Span<float>(((float**)output.FloatChannelData)[0], (int)output.FrameLength).ToArray();
	}
}
