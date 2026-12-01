using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using ArmAes = System.Runtime.Intrinsics.Arm.Aes;
using X86Aes = System.Runtime.Intrinsics.X86.Aes;

namespace LibationMobile.Services;

/// <summary>
/// AES-128 CBC decryption of Audible's audio frames, each a few hundred bytes decrypted from the same IV, done with the
/// processor's own AES instructions. .NET's <see cref="Aes"/> on Android goes through Java for every call, and a book
/// is millions of frames: making one playable took over an hour. Where the instructions are missing, <see cref="Aes"/>.
/// </summary>
public sealed class FastAesCbc : IDisposable
{
	private const int BLOCK = 16;
	private const int ROUNDS = 10;

	/// <summary>Round keys for decryption, last first; the middle ones put through InvMixColumns, as the instructions want.</summary>
	private readonly Vector128<byte>[] decryptKeys = new Vector128<byte>[ROUNDS + 1];
	private readonly Vector128<byte> iv;
	private readonly byte[] ivBytes;
	private readonly Aes? fallback;

	public static bool IsHardware => ArmAes.IsSupported || X86Aes.IsSupported;

	public FastAesCbc(byte[] key, byte[] iv)
	{
		if (key.Length != 16 || iv.Length != BLOCK)
			throw new ArgumentException("AES-128 needs a 16-byte key and IV.");
		ivBytes = (byte[])iv.Clone();
		this.iv = Vector128.Create(ivBytes);
		if (!IsHardware)
		{
			fallback = Aes.Create();
			fallback.Key = key;
			return;
		}
		var round = ExpandKey(key);
		decryptKeys[0] = round[ROUNDS];
		for (var i = 1; i < ROUNDS; i++)
			decryptKeys[i] = InverseMixColumns(round[ROUNDS - i]);
		decryptKeys[ROUNDS] = round[0];
	}

	/// <summary>Decrypt <paramref name="data"/>'s whole blocks in place, in CBC from the IV. A length not a multiple of 16 leaves the tail as it is.</summary>
	public void Decrypt(Span<byte> data)
	{
		var length = data.Length & ~(BLOCK - 1);
		if (length == 0)
			return;
		if (fallback is not null)
		{
			fallback.DecryptCbc(data[..length], ivBytes, data[..length], PaddingMode.None);
			return;
		}
		var previous = iv;
		for (var at = 0; at < length; at += BLOCK)
		{
			var cipher = Unsafe.ReadUnaligned<Vector128<byte>>(ref data[at]);
			var plain = DecryptBlock(cipher) ^ previous;
			Unsafe.WriteUnaligned(ref data[at], plain);
			previous = cipher;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private Vector128<byte> DecryptBlock(Vector128<byte> state)
	{
		var k = decryptKeys;
		if (ArmAes.IsSupported)
		{
			// AESD is AddRoundKey, InvShiftRows, InvSubBytes; AESIMC is InvMixColumns.
			for (var i = 0; i < ROUNDS - 1; i++)
				state = ArmAes.InverseMixColumns(ArmAes.Decrypt(state, k[i]));
			return ArmAes.Decrypt(state, k[ROUNDS - 1]) ^ k[ROUNDS];
		}
		// AESDEC is InvShiftRows, InvSubBytes, InvMixColumns, AddRoundKey.
		state ^= k[0];
		for (var i = 1; i < ROUNDS; i++)
			state = X86Aes.Decrypt(state, k[i]);
		return X86Aes.DecryptLast(state, k[ROUNDS]);
	}

	private static Vector128<byte> InverseMixColumns(Vector128<byte> key)
		=> ArmAes.IsSupported ? ArmAes.InverseMixColumns(key) : X86Aes.InverseMixColumns(key);

	/// <summary>The AES-128 key schedule: eleven round keys.</summary>
	private static Vector128<byte>[] ExpandKey(byte[] key)
	{
		ReadOnlySpan<byte> rcon = [0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0x1B, 0x36];
		var w = new byte[16 * (ROUNDS + 1)];
		key.CopyTo(w, 0);
		Span<byte> t = stackalloc byte[4];
		for (var i = 4; i < 4 * (ROUNDS + 1); i++)
		{
			w.AsSpan(4 * (i - 1), 4).CopyTo(t);
			if (i % 4 == 0)
			{
				var first = t[0];
				t[0] = (byte)(SBox[t[1]] ^ rcon[i / 4 - 1]);
				t[1] = SBox[t[2]];
				t[2] = SBox[t[3]];
				t[3] = SBox[first];
			}
			for (var j = 0; j < 4; j++)
				w[4 * i + j] = (byte)(w[4 * (i - 4) + j] ^ t[j]);
		}
		var keys = new Vector128<byte>[ROUNDS + 1];
		for (var r = 0; r <= ROUNDS; r++)
			keys[r] = Vector128.Create(w, 16 * r);
		return keys;
	}

	private static ReadOnlySpan<byte> SBox =>
	[
		0x63, 0x7c, 0x77, 0x7b, 0xf2, 0x6b, 0x6f, 0xc5, 0x30, 0x01, 0x67, 0x2b, 0xfe, 0xd7, 0xab, 0x76,
		0xca, 0x82, 0xc9, 0x7d, 0xfa, 0x59, 0x47, 0xf0, 0xad, 0xd4, 0xa2, 0xaf, 0x9c, 0xa4, 0x72, 0xc0,
		0xb7, 0xfd, 0x93, 0x26, 0x36, 0x3f, 0xf7, 0xcc, 0x34, 0xa5, 0xe5, 0xf1, 0x71, 0xd8, 0x31, 0x15,
		0x04, 0xc7, 0x23, 0xc3, 0x18, 0x96, 0x05, 0x9a, 0x07, 0x12, 0x80, 0xe2, 0xeb, 0x27, 0xb2, 0x75,
		0x09, 0x83, 0x2c, 0x1a, 0x1b, 0x6e, 0x5a, 0xa0, 0x52, 0x3b, 0xd6, 0xb3, 0x29, 0xe3, 0x2f, 0x84,
		0x53, 0xd1, 0x00, 0xed, 0x20, 0xfc, 0xb1, 0x5b, 0x6a, 0xcb, 0xbe, 0x39, 0x4a, 0x4c, 0x58, 0xcf,
		0xd0, 0xef, 0xaa, 0xfb, 0x43, 0x4d, 0x33, 0x85, 0x45, 0xf9, 0x02, 0x7f, 0x50, 0x3c, 0x9f, 0xa8,
		0x51, 0xa3, 0x40, 0x8f, 0x92, 0x9d, 0x38, 0xf5, 0xbc, 0xb6, 0xda, 0x21, 0x10, 0xff, 0xf3, 0xd2,
		0xcd, 0x0c, 0x13, 0xec, 0x5f, 0x97, 0x44, 0x17, 0xc4, 0xa7, 0x7e, 0x3d, 0x64, 0x5d, 0x19, 0x73,
		0x60, 0x81, 0x4f, 0xdc, 0x22, 0x2a, 0x90, 0x88, 0x46, 0xee, 0xb8, 0x14, 0xde, 0x5e, 0x0b, 0xdb,
		0xe0, 0x32, 0x3a, 0x0a, 0x49, 0x06, 0x24, 0x5c, 0xc2, 0xd3, 0xac, 0x62, 0x91, 0x95, 0xe4, 0x79,
		0xe7, 0xc8, 0x37, 0x6d, 0x8d, 0xd5, 0x4e, 0xa9, 0x6c, 0x56, 0xf4, 0xea, 0x65, 0x7a, 0xae, 0x08,
		0xba, 0x78, 0x25, 0x2e, 0x1c, 0xa6, 0xb4, 0xc6, 0xe8, 0xdd, 0x74, 0x1f, 0x4b, 0xbd, 0x8b, 0x8a,
		0x70, 0x3e, 0xb5, 0x66, 0x48, 0x03, 0xf6, 0x0e, 0x61, 0x35, 0x57, 0xb9, 0x86, 0xc1, 0x1d, 0x9e,
		0xe1, 0xf8, 0x98, 0x11, 0x69, 0xd9, 0x8e, 0x94, 0x9b, 0x1e, 0x87, 0xe9, 0xce, 0x55, 0x28, 0xdf,
		0x8c, 0xa1, 0x89, 0x0d, 0xbf, 0xe6, 0x42, 0x68, 0x41, 0x99, 0x2d, 0x0f, 0xb0, 0x54, 0xbb, 0x16,
	];

	public void Dispose() => fallback?.Dispose();
}
