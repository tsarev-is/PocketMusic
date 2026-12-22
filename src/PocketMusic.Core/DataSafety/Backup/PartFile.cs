using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PocketMusic.Core.DataSafety.Crypto;

namespace PocketMusic.Core.DataSafety.Backup;

/// <summary>
/// The byte layout of the part files. Both start with a magic (<c>PMBAK</c> or <c>PMENC</c>), the format version
/// (1 byte), the length of the JSON header (4 bytes, little endian) and the header.
/// <c>.pmbak</c> continues with a Deflate-compressed SQLite database whose length and SHA-256 are in the header;
/// <c>.pmenc</c> continues with blocks <c>[length 4 bytes][AES-256-GCM(1 MiB of the compressed database)]</c>.
/// </summary>
public static class PartFile
{
    /// <summary>
    /// Format version written by this app.
    /// </summary>
    public const int FormatVersion = 1;

    /// <summary>
    /// Size of a plain block of the private part.
    /// </summary>
    public const int BlockSize = 1024 * 1024;

    private static readonly byte[] OpenMagic = "PMBAK"u8.ToArray();
    private static readonly byte[] PrivateMagic = "PMENC"u8.ToArray();

    /// <summary>
    /// File name of a part: <c>library-2026-12-09.pmbak</c>, <c>private-2026-12-09.pmenc</c>; a second snapshot of the same
    /// day gets the time (<c>-1430</c>) before the extension.
    /// </summary>
    /// <param name="part">
    /// Which part.
    /// </param>
    /// <param name="createdAt">
    /// Time of the snapshot.
    /// </param>
    /// <param name="withTime">
    /// Whether to add the time of the day.
    /// </param>
    /// <param name="sequence">
    /// 2 and more add a counter (<c>-1430-2</c>) for snapshots made within the same minute.
    /// </param>
    /// <returns>
    /// The file name.
    /// </returns>
    public static string FileName(SnapshotPart part, DateTimeOffset createdAt, bool withTime, int sequence = 1)
    {
        var utc = createdAt.UtcDateTime;
        var stem = (part == SnapshotPart.Open ? "library-" : "private-") + utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (withTime || sequence > 1)
        {
            stem += utc.ToString("-HHmm", CultureInfo.InvariantCulture);
        }

        if (sequence > 1)
        {
            stem += "-" + sequence.ToString(CultureInfo.InvariantCulture);
        }

        return stem + (part == SnapshotPart.Open ? ".pmbak" : ".pmenc");
    }

    /// <summary>
    /// Which part a file name is, if it is a part name.
    /// </summary>
    /// <param name="fileName">
    /// Name of a file.
    /// </param>
    /// <returns>
    /// The part, or <see langword="null"/>; hidden temporary files (<c>.name.tmp</c>) are not parts.
    /// </returns>
    public static SnapshotPart? PartOfName(string fileName)
    {
        if (fileName.StartsWith("library-", StringComparison.Ordinal) && fileName.EndsWith(".pmbak", StringComparison.Ordinal))
        {
            return SnapshotPart.Open;
        }

        if (fileName.StartsWith("private-", StringComparison.Ordinal) && fileName.EndsWith(".pmenc", StringComparison.Ordinal))
        {
            return SnapshotPart.Private;
        }

        return null;
    }

    /// <summary>
    /// The time in a part file name, used when the header cannot be read.
    /// </summary>
    /// <param name="fileName">
    /// Name of a part file.
    /// </param>
    /// <returns>
    /// The time, or <see langword="null"/>.
    /// </returns>
    public static DateTimeOffset? TimeOfName(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var date = stem.Length >= 18 ? stem[8..18] : "";
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var day))
        {
            return null;
        }

        if (stem.Length >= 23 && int.TryParse(stem[19..23], NumberStyles.None, CultureInfo.InvariantCulture, out var hhmm) && hhmm < 2400 && hhmm % 100 < 60)
        {
            day = day.AddHours(hhmm / 100).AddMinutes(hhmm % 100);
        }

        return new DateTimeOffset(day, TimeSpan.Zero);
    }

    /// <summary>
    /// Writes the header of a part.
    /// </summary>
    /// <param name="header">
    /// The header.
    /// </param>
    /// <returns>
    /// Magic, version, length and the JSON: the bytes every part starts with.
    /// </returns>
    public static byte[] EncodeHeader(PartHeader header)
    {
        using var json = new MemoryStream();
        using (var writer = new Utf8JsonWriter(json))
        {
            writer.WriteStartObject();
            writer.WriteString("id", header.Id);
            writer.WriteString("created", header.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteNumber("schema", header.UserVersion);
            writer.WriteNumber("tracks", header.Tracks);
            writer.WriteNumber("playlists", header.Playlists);
            writer.WriteNumber("files", header.Files);
            if (header.Part == SnapshotPart.Open)
            {
                writer.WriteBoolean("privateExpected", header.PrivateExpected);
                writer.WriteNumber("payloadLength", header.PayloadLength);
                writer.WriteString("payloadSha256", header.PayloadSha256);
                if (header.PrivateSha256 is not null)
                {
                    writer.WriteString("privateSha256", header.PrivateSha256);
                }
            }
            else
            {
                writer.WriteNumber("blockSize", header.BlockSize);
                writer.WriteString("noncePrefix", Convert.ToBase64String(header.NoncePrefix!));
                writer.WriteString("wrap", Convert.ToBase64String(header.Wrap!.ToBytes()));
            }

            writer.WriteEndObject();
        }

        var magic = header.Part == SnapshotPart.Open ? OpenMagic : PrivateMagic;
        var result = new byte[magic.Length + 1 + 4 + (int)json.Length];
        magic.CopyTo(result, 0);
        result[magic.Length] = FormatVersion;
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(magic.Length + 1), (uint)json.Length);
        json.ToArray().CopyTo(result, magic.Length + 5);
        return result;
    }

    /// <summary>
    /// Reads the header of a part file.
    /// </summary>
    /// <param name="stream">
    /// The file, positioned at its start.
    /// </param>
    /// <param name="headerBytes">
    /// The bytes of the header exactly as stored (they are the associated data of the private blocks).
    /// </param>
    /// <param name="allowNewer">
    /// Return only the ID and the time of a file of a newer format (so the catalog can group and mark it) instead of throwing.
    /// </param>
    /// <returns>
    /// The header; the stream is positioned at the first byte after it.
    /// </returns>
    /// <exception cref="BackupCorruptException">
    /// The file is not a part or its header is damaged.
    /// </exception>
    /// <exception cref="BackupTooNewException">
    /// The format is newer than this app knows and <paramref name="allowNewer"/> is not set.
    /// </exception>
    public static PartHeader ReadHeader(Stream stream, out byte[] headerBytes, bool allowNewer = false)
    {
        var prefix = new byte[5 + 1 + 4];
        if (!Fill(stream, prefix))
        {
            throw new BackupCorruptException("The file is too short.");
        }

        var part = prefix.AsSpan(0, 5).SequenceEqual(OpenMagic) ? SnapshotPart.Open
            : prefix.AsSpan(0, 5).SequenceEqual(PrivateMagic) ? SnapshotPart.Private
            : throw new BackupCorruptException("The file is not a backup.");
        if (prefix[5] > FormatVersion && !allowNewer)
        {
            throw new BackupTooNewException();
        }

        if (prefix[5] == 0)
        {
            throw new BackupCorruptException("Unknown format version.");
        }

        var length = BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(6));
        if (length is 0 or > 64 * 1024)
        {
            throw new BackupCorruptException("The header has an impossible length.");
        }

        var json = new byte[length];
        if (!Fill(stream, json))
        {
            throw new BackupCorruptException("The header is cut short.");
        }

        headerBytes = [.. prefix, .. json];
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var created = DateTimeOffset.Parse(root.GetProperty("created").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            if (prefix[5] > FormatVersion)
            {
                return new PartHeader(part, root.GetProperty("id").GetString()!, created, 0, 0, 0, 0, NewerFormat: true);
            }

            var header = new PartHeader(
                part,
                root.GetProperty("id").GetString()!,
                created,
                root.GetProperty("schema").GetInt32(),
                root.GetProperty("tracks").GetInt32(),
                root.GetProperty("playlists").GetInt32(),
                root.GetProperty("files").GetInt32());
            return part == SnapshotPart.Open
                ? header with
                {
                    PrivateExpected = root.GetProperty("privateExpected").GetBoolean(),
                    PayloadLength = root.GetProperty("payloadLength").GetInt64(),
                    PayloadSha256 = root.GetProperty("payloadSha256").GetString(),
                    PrivateSha256 = root.TryGetProperty("privateSha256", out var privateHash) ? privateHash.GetString() : null,
                }
                : header with
                {
                    BlockSize = root.GetProperty("blockSize").GetInt32(),
                    NoncePrefix = Convert.FromBase64String(root.GetProperty("noncePrefix").GetString()!),
                    Wrap = PasswordWrapBlock.Parse(Convert.FromBase64String(root.GetProperty("wrap").GetString()!)),
                };
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            throw new BackupCorruptException("The header is damaged: " + exception.Message);
        }
    }

    /// <summary>
    /// Checks a part file as far as that is possible without a key: the header, the length of the open part and its SHA-256,
    /// the block structure of the private part (no tag is checked, the key is needed for that).
    /// </summary>
    /// <param name="path">
    /// Absolute path.
    /// </param>
    /// <param name="header">
    /// The header when it could be read.
    /// </param>
    /// <returns>
    /// The status of the file.
    /// </returns>
    public static PartStatus Check(string path, out PartHeader? header, Platform.IPublishFileSystem files)
    {
        header = null;
        try
        {
            using var stream = files.OpenRead(path);
            header = ReadHeader(stream, out _, allowNewer: true);
            if (header.NewerFormat)
            {
                return PartStatus.NewerVersion;
            }

            var dataLength = stream.Length - stream.Position;
            if (header.Part == SnapshotPart.Open)
            {
                if (dataLength != header.PayloadLength)
                {
                    return PartStatus.Corrupt;
                }

                return Convert.ToHexStringLower(SHA256.HashData(stream)) == header.PayloadSha256 ? PartStatus.Ok : PartStatus.Corrupt;
            }

            return WalkBlocks(stream) ? PartStatus.Ok : PartStatus.Corrupt;
        }
        catch (BackupTooNewException)
        {
            return PartStatus.NewerVersion;
        }
        catch (BackupCorruptException)
        {
            return PartStatus.Corrupt;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return PartStatus.Unreadable;
        }
    }

    /// <summary>
    /// Whether the blocks of a private part end exactly at the end of the file.
    /// </summary>
    /// <param name="stream">
    /// The file, positioned at the first block.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the lengths of the blocks add up to the file.
    /// </returns>
    private static bool WalkBlocks(Stream stream)
    {
        var length = new byte[4];
        var any = false;
        while (stream.Position < stream.Length)
        {
            if (!Fill(stream, length))
            {
                return false;
            }

            var size = BinaryPrimitives.ReadUInt32LittleEndian(length);
            if (size < BclAeadCipher.TagSize || size > BlockSize + BclAeadCipher.TagSize || stream.Position + size > stream.Length)
            {
                return false;
            }

            stream.Seek(size, SeekOrigin.Current);
            any = true;
        }

        return any;
    }

    // One read may return less than there is; only the end of the file makes a part too short.
    private static bool Fill(Stream stream, byte[] buffer) =>
        stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false) == buffer.Length;

    internal static byte[] BlockNonce(byte[] prefix, int index)
    {
        var nonce = new byte[BclAeadCipher.NonceSize];
        prefix.CopyTo(nonce, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(8), (uint)index);
        return nonce;
    }

    internal static byte[] BlockContext(byte[] headerBytes, bool last)
    {
        return [.. headerBytes, last ? (byte)1 : (byte)0];
    }

    internal static byte[] AsciiBytes(string value)
    {
        return Encoding.ASCII.GetBytes(value);
    }
}
