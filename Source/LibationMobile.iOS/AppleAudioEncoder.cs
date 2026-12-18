using AudioToolbox;
using AVFoundation;
using Foundation;
using LibationMobile.Services;
using System;
using System.IO;

namespace LibationMobile.iOS;

/// <summary>Encodes with Apple's own AAC and HE-AAC encoders, through AVAudioFile, into .m4a.</summary>
public sealed class AppleAudioEncoder : IAudioEncoder
{
	private const int CHUNK = 8192;

	/// <summary>Twice the sample rate, by a windowed-sinc filter (32 taps): no images above the old Nyquist.</summary>
	private static float[] Double(ReadOnlySpan<float> input)
	{
		const int HALF = 16;
		var taps = new float[2 * HALF];
		for (var k = 0; k < taps.Length; k++)
		{
			// The sample halfway between input k - HALF + 1 and its neighbour, weighted by sinc and a Blackman window.
			var x = k - HALF + 0.5;
			var window = 0.42 + 0.5 * Math.Cos(Math.PI * x / HALF) + 0.08 * Math.Cos(2 * Math.PI * x / HALF);
			taps[k] = (float)(Math.Sin(Math.PI * x) / (Math.PI * x) * window);
		}
		var output = new float[input.Length * 2];
		for (var i = 0; i < input.Length; i++)
		{
			output[2 * i] = input[i];
			var sum = 0f;
			for (var k = 0; k < taps.Length; k++)
			{
				var j = i + k - HALF + 1;
				if (j >= 0 && j < input.Length)
					sum += input[j] * taps[k];
			}
			output[2 * i + 1] = sum;
		}
		return output;
	}

	public unsafe void Encode(ReadOnlySpan<float> mono, int sampleRate, string path, string codec, int bitrate)
	{
		File.Delete(path);
		// HE-AAC works from 32 kHz up: a 22 kHz book is doubled first (its sound is unchanged; nothing is above 11 kHz).
		if (codec == "aach" && sampleRate < 32000)
		{
			mono = Double(mono);
			sampleRate *= 2;
		}
		var settings = new AudioSettings
		{
			Format = codec == "aach" ? AudioFormatType.MPEG4AAC_HE : AudioFormatType.MPEG4AAC,
			SampleRate = sampleRate,
			NumberChannels = 1,
			EncoderBitRate = bitrate,
		};
		AVAudioFile file;
		NSError? error;
		try
		{
			file = new AVAudioFile(NSUrl.FromFilename(path), settings, AVAudioCommonFormat.PCMFloat32, false, out error);
		}
		catch (Exception)
		{
			throw new IOException($"not possible at {sampleRate} Hz");
		}
		using var _ = file;
		if (error is not null)
			throw new IOException(error.LocalizedDescription);
		using var buffer = new AVAudioPcmBuffer(file.ProcessingFormat, CHUNK);
		var channel = ((float**)buffer.FloatChannelData)[0];
		for (var offset = 0; offset < mono.Length; offset += CHUNK)
		{
			var count = Math.Min(CHUNK, mono.Length - offset);
			mono.Slice(offset, count).CopyTo(new Span<float>(channel, count));
			buffer.FrameLength = (uint)count;
			if (!file.WriteFromBuffer(buffer, out error) || error is not null)
				throw new IOException(error?.LocalizedDescription ?? "the encoder refused it");
		}
	}
}
