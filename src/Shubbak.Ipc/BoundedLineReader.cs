using System.Buffers;
using System.Text;
using System.Text.Unicode;

namespace Shubbak.Ipc;

/// <summary>Parses one frame synchronously while its bytes still belong to the reader.</summary>
internal sealed class BoundedLineReader(Stream stream, int maximumBytes, bool replies = false) : IDisposable
{
    private readonly byte[] _buffer = new byte[4096];
    private int _position, _end, _length;
    private byte[]? _fragment;
    private const int PoolLimit = 128 * 1024;
    private bool _first = true, _ended, _skipLf;
    private StreamReader? _legacy;

    internal async ValueTask<(bool HasLine, T Value)> ReadAsync<T>(
        Func<ReadOnlySpan<byte>, T> parse, CancellationToken token = default)
    {
        if (_ended) return default;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (_legacy is not null)
                {
                    string? text = await _legacy.ReadLineAsync(token).ConfigureAwait(false);
                    return text is null ? default : (true, parse(Encoding.UTF8.GetBytes(text)));
                }
                if (_position == _end)
                {
                    _end = await stream.ReadAsync(_buffer, token).ConfigureAwait(false);
                    _position = 0;
                    if (_end == 0)
                    {
                        _ended = true;
                        return _length == 0 ? default : Finish([], parse);
                    }
                    // The client used StreamReader with BOM detection. Keep its non-UTF8
                    // fallback out of the usual JSON path, including any bytes read ahead.
                    if (replies && _first && _length == 0 && _buffer[0] is 0xFE or 0xFF or 0)
                    {
                        _legacy = new StreamReader(new PrefixStream(_buffer.AsMemory(0, _end), stream), Encoding.UTF8);
                        continue;
                    }
                }
                if (_skipLf)
                {
                    _skipLf = false;
                    if (_buffer[_position] == '\n') { _position++; continue; }
                }
                Span<byte> remaining = _buffer.AsSpan(_position, _end - _position);
                int newline = replies ? remaining.IndexOfAny((byte)'\r', (byte)'\n') : remaining.IndexOf((byte)'\n');
                int count = newline < 0 ? remaining.Length : newline;
                if ((long)_length + count > (long)maximumBytes + 4) { _ended = true; return default; }
                _position += count;
                if (newline >= 0)
                {
                    _skipLf = replies && _buffer[_position] == '\r';
                    _position++;
                    return Finish(remaining[..count], parse);
                }
                Append(remaining);
            }
        }
        finally { ReleaseFragment(); }
    }

    private (bool, T) Finish<T>(Span<byte> line, Func<ReadOnlySpan<byte>, T> parse)
    {
        if (_length != 0)
        {
            Append(line);
            line = _fragment.AsSpan(0, _length);
        }
        if (_first && line.StartsWith("\uFEFF"u8)) line = line[3..];
        _first = false;
        if (!replies && !line.IsEmpty && line[^1] == '\r') line = line[..^1];
        if (line.Length > maximumBytes) { _ended = true; return default; }
        // Decode before stripping a CR on the exceptional path: removing it
        // first could turn two invalid fragments into a different, valid scalar.
        if (!Utf8.IsValid(line))
        {
            string text = Encoding.UTF8.GetString(line);
            return (true, parse(Encoding.UTF8.GetBytes(replies ? text : text.Replace("\r", string.Empty, StringComparison.Ordinal))));
        }
        int cr = replies ? -1 : line.IndexOf((byte)'\r');
        if (cr >= 0)
        {
            int write = cr;
            for (int i = cr + 1; i < line.Length; i++)
                if (line[i] != '\r') line[write++] = line[i];
            line = line[..write];
        }
        return (true, parse(line));
    }

    private void Append(ReadOnlySpan<byte> part)
    {
        int needed = checked(_length + part.Length);
        if (_fragment is null || _fragment.Length < needed)
        {
            int capacity = (int)Math.Min(Array.MaxLength, Math.Min((long)maximumBytes + 4, (_fragment?.LongLength ?? 4096) * 2));
            capacity = Math.Max(needed, capacity);
            byte[] larger = capacity <= PoolLimit ? ArrayPool<byte>.Shared.Rent(capacity) : GC.AllocateUninitializedArray<byte>(capacity);
            if (_fragment is not null)
            {
                _fragment.AsSpan(0, _length).CopyTo(larger);
                if (_fragment.Length <= PoolLimit) ArrayPool<byte>.Shared.Return(_fragment);
            }
            _fragment = larger;
        }
        part.CopyTo(_fragment.AsSpan(_length));
        _length = needed;
    }

    private void ReleaseFragment()
    {
        if (_fragment is { Length: <= PoolLimit } fragment) ArrayPool<byte>.Shared.Return(fragment);
        _fragment = null;
        _length = 0;
    }

    public void Dispose() => _legacy?.Dispose(); // The connection owns the pipe.

    private sealed class PrefixStream(ReadOnlyMemory<byte> prefix, Stream tail) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (prefix.IsEmpty) return tail.ReadAsync(buffer, cancellationToken);
            int count = Math.Min(prefix.Length, buffer.Length);
            prefix[..count].CopyTo(buffer);
            prefix = prefix[count..];
            return ValueTask.FromResult(count);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
