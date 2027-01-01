using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MessagePack;
using ZstdSharp;

namespace Tunetastic.Common.Services.SettingsBackup;

/// <summary>
/// Exception thrown when a <c>.ttbak</c> file is invalid, truncated, or uses an unsupported format version.
/// </summary>
public class BackupFormatException : Exception
{
	public BackupFormatException(string message) : base(message) { }
	public BackupFormatException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// Exception thrown when decrypting a PIN/password-protected <c>.ttbak</c> file fails
/// (wrong PIN/password or tampered/corrupted ciphertext/header).
/// </summary>
public class BackupDecryptionException : Exception
{
	public BackupDecryptionException(string message) : base(message) { }
	public BackupDecryptionException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// Parsed metadata from the unencrypted <c>TTBK</c> binary header of a <c>.ttbak</c> archive.
/// Allows UI and CLI to inspect backup details and detect PIN/password protection before unlocking.
/// </summary>
public sealed class BackupFileHeader
{
	public ushort FormatVersion { get; init; }
	public byte Flags { get; init; }
	public byte PayloadCodec { get; init; }
	public DateTime CreatedUtc { get; init; }
	public BackupSections Sections { get; init; }
	public string AppVersion { get; init; } = string.Empty;
	public bool IsCompressed => (Flags & BackupContainer.FlagCompressedZstd) != 0;
	public bool IsEncrypted => (Flags & BackupContainer.FlagEncryptedAesGcm) != 0;
	public uint KdfIterations { get; init; }
	internal byte[] Salt { get; init; } = [];
	internal byte[] Nonce { get; init; } = [];
	internal byte[] AuthTag { get; init; } = [];
	internal byte[] AssociatedData { get; init; } = [];
	internal long PayloadOffset { get; init; }
}

/// <summary>
/// Reads and writes Tunetastic <c>.ttbak</c> backup archives using a custom <c>TTBK</c> binary header,
/// string-keyed MessagePack serialization, Zstandard compression, and optional PBKDF2-SHA256 + AES-256-GCM encryption.
/// </summary>
public static class BackupContainer
{
	internal static readonly byte[] MagicBytes = "TTBK"u8.ToArray();
	internal const ushort CurrentFormatVersion = 2;
	internal const byte FlagCompressedZstd = 1 << 0;
	internal const byte FlagEncryptedAesGcm = 1 << 1;
	internal const byte PayloadCodecMessagePack = 1;
	internal const int ZstdCompressionLevel = 5;
	internal const uint DefaultKdfIterations = 100_000;
	internal const uint MinKdfIterations = 10_000;
	internal const uint MaxKdfIterations = 1_000_000;
	internal const int SaltSizeBytes = 16;
	internal const int NonceSizeBytes = 12;
	internal const int TagSizeBytes = 16;
	internal const int KeySizeBytes = 32;
	private const int MaxAppVersionBytes = 64;
	internal const int MaxDecompressedPayloadBytes = 256 * 1024 * 1024; // 256 MiB
	private static readonly MessagePackSerializerOptions SerializerOptions = MessagePackSerializerOptions.Default with
	{
		RejectTrailingData = true
	};

	/// <summary>
	/// Reads and validates only the <c>TTBK</c> header of <paramref name="filePath"/> without decrypting or decompressing the payload.
	/// </summary>
	public static async Task<BackupFileHeader> PeekHeaderAsync(string filePath, CancellationToken cancellationToken = default)
	{
		try
		{
			await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
			return await ReadHeaderAsync(stream, cancellationToken).ConfigureAwait(false);
		}
		catch (EndOfStreamException ex)
		{
			throw new BackupFormatException("Backup file is truncated or invalid.", ex);
		}
	}

	/// <summary>
	/// Serializes <paramref name="payload"/> with string-keyed MessagePack, compresses with Zstd,
	/// optionally encrypts with AES-256-GCM (when <paramref name="pinOrPassword"/> is non-empty),
	/// and writes the <c>.ttbak</c> file atomically.
	/// </summary>
	public static async Task WriteAsync(
		string filePath,
		BackupPayload payload,
		BackupSections sections,
		string appVersion,
		string? pinOrPassword = null,
		CancellationToken cancellationToken = default,
		ushort? formatVersion = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
		ArgumentNullException.ThrowIfNull(payload);

		ushort effectiveFormatVersion = formatVersion ?? CurrentFormatVersion;
		if (effectiveFormatVersion == 0 || effectiveFormatVersion > CurrentFormatVersion)
			throw new ArgumentOutOfRangeException(nameof(formatVersion), $"Format version must be between 1 and {CurrentFormatVersion}.");

		cancellationToken.ThrowIfCancellationRequested();
		byte[] msgpackBytes = MessagePackSerializer.Serialize(payload, SerializerOptions);
		if (msgpackBytes.Length > MaxDecompressedPayloadBytes)
			throw new BackupFormatException($"Backup payload exceeds the maximum allowed size of {MaxDecompressedPayloadBytes / (1024 * 1024)} MB.");
		byte[] compressedBytes;
		using (var compressor = new Compressor(ZstdCompressionLevel))
		{
			compressedBytes = compressor.Wrap(msgpackBytes).ToArray();
		}

		if (pinOrPassword is not null && string.IsNullOrWhiteSpace(pinOrPassword))
			throw new ArgumentException("PIN cannot be empty or whitespace.", nameof(pinOrPassword));

		bool encrypt = !string.IsNullOrEmpty(pinOrPassword);
		byte flags = FlagCompressedZstd;
		if (encrypt)
			flags |= FlagEncryptedAesGcm;

		byte[] appVersionUtf8 = Encoding.UTF8.GetBytes(appVersion ?? string.Empty);
		if (appVersionUtf8.Length > MaxAppVersionBytes)
			appVersionUtf8 = appVersionUtf8[..MaxAppVersionBytes];

		long createdUtcTicks = DateTime.UtcNow.Ticks;

		// Build unencrypted header prefix (+ KDF/Salt/Nonce if encrypted)
		using var headerStream = new MemoryStream();
		using (var writer = new BinaryWriter(headerStream, Encoding.UTF8, leaveOpen: true))
		{
			writer.Write(MagicBytes);
			writer.Write(effectiveFormatVersion);
			writer.Write(flags);
			writer.Write(PayloadCodecMessagePack);
			writer.Write(createdUtcTicks);
			writer.Write((ushort)sections);
			writer.Write((byte)appVersionUtf8.Length);
			writer.Write(appVersionUtf8);

			if (encrypt)
			{
				byte[] salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
				byte[] nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
				writer.Write(DefaultKdfIterations);
				writer.Write(salt);
				writer.Write(nonce);
			}
		}

		byte[] headerBytes = headerStream.ToArray();
		byte[]? authTag = null;
		byte[] finalPayload = compressedBytes;

		if (encrypt)
		{
			int saltOffset = headerBytes.Length - (SaltSizeBytes + NonceSizeBytes);
			int nonceOffset = headerBytes.Length - NonceSizeBytes;
			ReadOnlySpan<byte> saltSpan = headerBytes.AsSpan(saltOffset, SaltSizeBytes);
			ReadOnlySpan<byte> nonceSpan = headerBytes.AsSpan(nonceOffset, NonceSizeBytes);

			byte[] key = DeriveKey(pinOrPassword!, saltSpan, DefaultKdfIterations);
			try
			{
				byte[] ciphertext = new byte[compressedBytes.Length];
				authTag = new byte[TagSizeBytes];

				using var aesGcm = new AesGcm(key, TagSizeBytes);
				aesGcm.Encrypt(nonceSpan, compressedBytes, ciphertext, authTag, associatedData: headerBytes);
				finalPayload = ciphertext;
			}
			finally
			{
				CryptographicOperations.ZeroMemory(key);
			}
		}

		string? directory = Path.GetDirectoryName(filePath);
		if (!string.IsNullOrEmpty(directory))
			Directory.CreateDirectory(directory);

		string tempPath = filePath + ".tmp." + Guid.NewGuid().ToString("N");
		try
		{
			await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
			{
				await fs.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
				if (authTag is not null)
					await fs.WriteAsync(authTag, cancellationToken).ConfigureAwait(false);
				await fs.WriteAsync(finalPayload, cancellationToken).ConfigureAwait(false);
				await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
			}

			File.Move(tempPath, filePath, overwrite: true);
		}
		catch
		{
			try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
			throw;
		}
	}

	/// <summary>
	/// Reads, optionally decrypts, decompresses, and deserializes a <c>.ttbak</c> archive.
	/// </summary>
	public static async Task<(BackupFileHeader Header, BackupPayload Payload)> ReadAsync(
		string filePath,
		string? pinOrPassword = null,
		CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

		await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
		BackupFileHeader header;
		try
		{
			header = await ReadHeaderAsync(stream, cancellationToken).ConfigureAwait(false);
		}
		catch (EndOfStreamException ex)
		{
			throw new BackupFormatException("Backup file is truncated or invalid.", ex);
		}

		long remaining = stream.Length - header.PayloadOffset;
		if (remaining <= 0)
			throw new BackupFormatException("Backup file is truncated or contains no payload.");

		byte[] payloadBytes = new byte[remaining];
		await stream.ReadExactlyAsync(payloadBytes, cancellationToken).ConfigureAwait(false);

		byte[] compressedBytes = payloadBytes;
		if (header.IsEncrypted)
		{
			if (string.IsNullOrWhiteSpace(pinOrPassword))
				throw new BackupDecryptionException("This backup is protected with a PIN.");

			byte[] key = DeriveKey(pinOrPassword, header.Salt, header.KdfIterations);
			try
			{
				byte[] decrypted = new byte[payloadBytes.Length];
				using var aesGcm = new AesGcm(key, TagSizeBytes);
				aesGcm.Decrypt(header.Nonce, payloadBytes, header.AuthTag, decrypted, associatedData: header.AssociatedData);
				compressedBytes = decrypted;
			}
			catch (AuthenticationTagMismatchException ex)
			{
				throw new BackupDecryptionException("Incorrect PIN/password or corrupted backup file.", ex);
			}
			catch (CryptographicException ex)
			{
				throw new BackupDecryptionException("Failed to decrypt backup file.", ex);
			}
			finally
			{
				CryptographicOperations.ZeroMemory(key);
			}
		}

		byte[] msgpackBytes;
		try
		{
			if (header.IsCompressed)
			{
				ulong declaredSize = Decompressor.GetDecompressedSize(compressedBytes);
				if (declaredSize > MaxDecompressedPayloadBytes)
					throw new BackupFormatException($"Backup payload exceeds the maximum allowed size of {MaxDecompressedPayloadBytes / (1024 * 1024)} MB.");

				using var decompressor = new Decompressor();
				msgpackBytes = decompressor.Unwrap(compressedBytes, MaxDecompressedPayloadBytes).ToArray();
			}
			else
			{
				if (compressedBytes.Length > MaxDecompressedPayloadBytes)
					throw new BackupFormatException($"Backup payload exceeds the maximum allowed size of {MaxDecompressedPayloadBytes / (1024 * 1024)} MB.");

				msgpackBytes = compressedBytes;
			}
		}
		catch (BackupFormatException)
		{
			throw;
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			throw new BackupFormatException("Failed to decompress backup payload.", ex);
		}

		try
		{
			cancellationToken.ThrowIfCancellationRequested();
			var payload = MessagePackSerializer.Deserialize<BackupPayload>(msgpackBytes, SerializerOptions);
			if (payload.PayloadSchemaVersion == 0 || payload.PayloadSchemaVersion > CurrentFormatVersion)
				throw new BackupFormatException($"Unsupported backup payload schema version: {payload.PayloadSchemaVersion}. Please update Tunetastic.");
			return (header, payload);
		}
		catch (BackupFormatException)
		{
			throw;
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			throw new BackupFormatException("Failed to deserialize backup payload.", ex);
		}
	}

	private static async Task<BackupFileHeader> ReadHeaderAsync(Stream stream, CancellationToken cancellationToken)
	{
		const int FixedHeaderSize = 19; // Magic(4) + Version(2) + Flags(1) + Codec(1) + Created(8) + Sections(2) + AppVerLen(1)
		byte[] fixedBuf = new byte[FixedHeaderSize];

		if (stream.Length < FixedHeaderSize)
			throw new BackupFormatException("File is not a valid Tunetastic backup.");

		await stream.ReadExactlyAsync(fixedBuf, cancellationToken).ConfigureAwait(false);

		if (!fixedBuf.AsSpan(0, 4).SequenceEqual(MagicBytes))
			throw new BackupFormatException("File is not a valid Tunetastic backup (invalid header).");

		ushort formatVersion = BinaryPrimitives.ReadUInt16LittleEndian(fixedBuf.AsSpan(4, 2));
		if (formatVersion == 0 || formatVersion > CurrentFormatVersion)
			throw new BackupFormatException($"Unsupported backup format version: {formatVersion}. Please update Tunetastic.");

		byte flags = fixedBuf[6];
		if ((flags & ~(FlagCompressedZstd | FlagEncryptedAesGcm)) != 0)
			throw new BackupFormatException("Backup contains unsupported flags. Please update Tunetastic.");

		byte codec = fixedBuf[7];
		if (codec != PayloadCodecMessagePack)
			throw new BackupFormatException($"Unsupported backup codec ({codec}).");

		long createdTicks = BinaryPrimitives.ReadInt64LittleEndian(fixedBuf.AsSpan(8, 8));
		var sections = (BackupSections)BinaryPrimitives.ReadUInt16LittleEndian(fixedBuf.AsSpan(16, 2));
		byte appVerLen = fixedBuf[18];
		if (appVerLen > MaxAppVersionBytes)
			throw new BackupFormatException("Backup header contains an invalid application version length.");

		byte[] appVerBytes = new byte[appVerLen];
		if (appVerLen > 0)
			await stream.ReadExactlyAsync(appVerBytes, cancellationToken).ConfigureAwait(false);

		string appVersion = Encoding.UTF8.GetString(appVerBytes);
		bool isEncrypted = (flags & FlagEncryptedAesGcm) != 0;

		uint kdfIterations = 0;
		byte[] salt = [];
		byte[] nonce = [];
		byte[] authTag = [];
		byte[] associatedData = [];

		if (isEncrypted)
		{
			const int CryptoHeaderPrefixSize = 4 + SaltSizeBytes + NonceSizeBytes; // KdfIterations + Salt + Nonce
			byte[] cryptoPrefix = new byte[CryptoHeaderPrefixSize];
			await stream.ReadExactlyAsync(cryptoPrefix, cancellationToken).ConfigureAwait(false);

			kdfIterations = BinaryPrimitives.ReadUInt32LittleEndian(cryptoPrefix.AsSpan(0, 4));
			if (kdfIterations < MinKdfIterations || kdfIterations > MaxKdfIterations)
				throw new BackupFormatException($"Backup header contains an invalid KDF iteration count ({kdfIterations}).");

			salt = cryptoPrefix.AsSpan(4, SaltSizeBytes).ToArray();
			nonce = cryptoPrefix.AsSpan(4 + SaltSizeBytes, NonceSizeBytes).ToArray();

			authTag = new byte[TagSizeBytes];
			await stream.ReadExactlyAsync(authTag, cancellationToken).ConfigureAwait(false);

			associatedData = new byte[FixedHeaderSize + appVerLen + CryptoHeaderPrefixSize];
			fixedBuf.CopyTo(associatedData, 0);
			appVerBytes.CopyTo(associatedData, FixedHeaderSize);
			cryptoPrefix.CopyTo(associatedData, FixedHeaderSize + appVerLen);
		}

		return new BackupFileHeader
		{
			FormatVersion = formatVersion,
			Flags = flags,
			PayloadCodec = codec,
			CreatedUtc = new DateTime(createdTicks, DateTimeKind.Utc),
			Sections = sections,
			AppVersion = appVersion,
			KdfIterations = kdfIterations,
			Salt = salt,
			Nonce = nonce,
			AuthTag = authTag,
			AssociatedData = associatedData,
			PayloadOffset = stream.Position
		};
	}

	private static byte[] DeriveKey(string pinOrPassword, ReadOnlySpan<byte> salt, uint iterations)
	{
		byte[] passwordBytes = Encoding.UTF8.GetBytes(pinOrPassword);
		try
		{
			return Rfc2898DeriveBytes.Pbkdf2(
				passwordBytes,
				salt,
				checked((int)iterations),
				HashAlgorithmName.SHA256,
				KeySizeBytes);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(passwordBytes);
		}
	}
}

