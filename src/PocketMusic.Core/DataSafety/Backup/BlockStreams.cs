using System.Buffers.Binary;
using PocketMusic.Core.DataSafety.Crypto;

namespace PocketMusic.Core.DataSafety.Backup;

/// <summary>
/// Write-only stream that cuts its input into 1 MiB blocks and seals each one with AES-256-GCM. A block is written as its
/// length (4 bytes, little endian) and the cipher text with the tag. The nonce is the random prefix of the header and the
/// block counter; the associated data is the header bytes and a flag that tells the last block, so blocks cannot be
/// reordered, cut off from the end or moved to another file.
/// </summary>
internal sealed class BlockEncryptingStream : Stream
{
    private readonly Stream _output;
    private readonly IAeadCipher _cipher;
    private readonly byte[] _key;
    private readonly byte[] _noncePrefix;
    private readonly byte[] _header;
    private readonly byte[] _buffer = new byte[PartFile.BlockSize];
    private int _filled;
    private int _index;
    private bool _finished;

    public BlockEncryptingStream(Stream output, IAeadCipher cipher, byte[] key, byte[] noncePrefix, byte[] header)
    {
        _output = output;
        _cipher = cipher;
        _key = key;
        _noncePrefix = noncePrefix;
        _header = header;
    }

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        Write(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            if (_filled == _buffer.Length)
            {
                Emit(last: false);
            }

            var take = Math.Min(buffer.Length, _buffer.Length - _filled);
            buffer[..take].CopyTo(_buffer.AsSpan(_filled));
            _filled += take;
            buffer = buffer[take..];
        }
    }

    public override void Flush()
    {
        // Blocks are written whole; nothing is held back that could be flushed earlier.
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>
    /// Writes the last block; call once after the last <see cref="Write(ReadOnlySpan{byte})"/>.
    /// </summary>
    public void Finish()
    {
        if (_finished)
        {
            return;
        }

        Emit(last: true);
        _finished = true;
        _output.Flush();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Array.Clear(_buffer);
        }

        base.Dispose(disposing);
    }

    private void Emit(bool last)
    {
        var sealedData = _cipher.Seal(_key, PartFile.BlockNonce(_noncePrefix, _index), _buffer.AsSpan(0, _filled), PartFile.BlockContext(_header, last));
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)sealedData.Length);
        _output.Write(length);
        _output.Write(sealedData);
        _index++;
        _filled = 0;
    }
}

/// <summary>
/// Read-only stream over the blocks of a private part; it opens a block when it is needed.
/// </summary>
internal sealed class BlockDecryptingStream : Stream
{
    private readonly Stream _input;
    private readonly IAeadCipher _cipher;
    private readonly byte[] _key;
    private readonly byte[] _noncePrefix;
    private readonly byte[] _header;
    private byte[] _plain = [];
    private int _position;
    private int _index;
    private bool _done;

    public BlockDecryptingStream(Stream input, IAeadCipher cipher, byte[] key, byte[] noncePrefix, byte[] header)
    {
        _input = input;
        _cipher = cipher;
        _key = key;
        _noncePrefix = noncePrefix;
        _header = header;
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        while (_position == _plain.Length)
        {
            if (_done || !NextBlock())
            {
                return 0;
            }
        }

        var take = Math.Min(buffer.Length, _plain.Length - _position);
        _plain.AsSpan(_position, take).CopyTo(buffer);
        _position += take;
        return take;
    }

    public override void Flush()
    {
    }

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    private bool NextBlock()
    {
        if (_input.Position >= _input.Length)
        {
            // The last block says it is the last; a file that ends before it was cut off.
            throw new BackupCorruptException("The private part ends before its last block.");
        }

        var length = new byte[4];
        _input.ReadExactly(length);
        var size = BinaryPrimitives.ReadUInt32LittleEndian(length);
        if (size < BclAeadCipher.TagSize || size > PartFile.BlockSize + BclAeadCipher.TagSize || _input.Position + size > _input.Length)
        {
            throw new BackupCorruptException("A block of the private part has an impossible length.");
        }

        var sealedData = new byte[size];
        _input.ReadExactly(sealedData);
        var last = _input.Position >= _input.Length;
        var plain = _cipher.Open(_key, PartFile.BlockNonce(_noncePrefix, _index), sealedData, PartFile.BlockContext(_header, last));
        if (plain is null)
        {
            throw new BackupCorruptException("A block of the private part does not pass its check.");
        }

        _plain = plain;
        _position = 0;
        _index++;
        _done = last;
        return true;
    }
}
