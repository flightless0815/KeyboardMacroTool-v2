namespace Kmt.Contracts;

/// <summary>按行读取的结果。</summary>
public enum IpcLineKind
{
    /// <summary>正常读到一行（不含结尾换行；CRLF 的 CR 会被去掉）。</summary>
    Line,

    /// <summary>该行超过 <see cref="IpcProtocol.MaxLineBytes"/>：字节已丢弃到下一个换行为止。</summary>
    TooLong,

    /// <summary>该行不是合法 UTF-8。</summary>
    BadEncoding,

    /// <summary>对端关闭且没有更多数据。</summary>
    EndOfStream,
}

/// <param name="Kind">本次读到的是什么。</param>
/// <param name="Text">仅当 <see cref="Kind"/> 为 <see cref="IpcLineKind.Line"/> 时有效。</param>
public readonly record struct IpcLineResult(IpcLineKind Kind, string? Text)
{
    public bool IsLine => Kind == IpcLineKind.Line;
}

/// <summary>
/// 帧读取器：一行一条 JSON，UTF-8，以 LF 分帧，**单行长度上限在读取过程中执行**。
///
/// 为什么放在契约层而不是管道实现里：这是协议的一部分（"超长行 → EBadFrame，连接保留"），
/// 而且它必须能在没有管道、没有 Windows 的环境里被测 —— 否则"上限到底有没有生效"就只能靠人肉实验。
/// 为什么不能"先读到内存再判断长度"：那样一个恶意的 1 GB 行会先把内存吃光，上限也就失去意义。
/// </summary>
public sealed class IpcLineReader
{
    private static readonly System.Text.UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly Stream _stream;
    private readonly int _maxLineBytes;
    private readonly byte[] _buffer;
    private readonly List<byte> _line;

    private int _start;
    private int _end;
    private bool _dropping;

    public IpcLineReader(Stream stream, int maxLineBytes = IpcProtocol.MaxLineBytes, int bufferSize = 8192)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _maxLineBytes = maxLineBytes;
        _buffer = new byte[Math.Max(bufferSize, 64)];
        _line = new List<byte>(Math.Min(maxLineBytes, 256));
    }

    public async ValueTask<IpcLineResult> ReadLineAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            for (int i = _start; i < _end; i++)
            {
                if (_buffer[i] != (byte)'\n') continue;

                IpcLineResult result;
                if (_dropping)
                {
                    _dropping = false;
                    _line.Clear();
                    result = new IpcLineResult(IpcLineKind.TooLong, null);
                }
                else
                {
                    _line.AddRange(new ArraySegment<byte>(_buffer, _start, i - _start));
                    if (_line.Count > 0 && _line[^1] == (byte)'\r') _line.RemoveAt(_line.Count - 1);

                    result = DecodeLine();
                    _line.Clear();
                }

                _start = i + 1;
                return result;
            }

            int available = _end - _start;
            if (available > 0 && !_dropping)
            {
                if (_line.Count + available > _maxLineBytes)
                {
                    // 超限：丢弃已累计的字节，并进入"丢弃到下一个换行"的状态。
                    _dropping = true;
                    _line.Clear();
                }
                else
                {
                    _line.AddRange(new ArraySegment<byte>(_buffer, _start, available));
                }
            }

            _start = 0;
            _end = await _stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), cancellationToken).ConfigureAwait(false);

            if (_end > 0) continue;

            if (_dropping)
            {
                _dropping = false;
                return new IpcLineResult(IpcLineKind.TooLong, null);
            }

            // 对端关闭：最后一行即使没有换行也按一行处理（有些客户端不补尾换行）。
            // 必须把累计缓冲清掉，否则下一次调用会把同一行再吐一遍 —— 这个 bug 是被单测抓到的。
            if (_line.Count > 0)
            {
                IpcLineResult trailing = DecodeLine();
                _line.Clear();
                return trailing;
            }

            return new IpcLineResult(IpcLineKind.EndOfStream, null);
        }
    }

    private IpcLineResult DecodeLine()
    {
        try
        {
            return new IpcLineResult(IpcLineKind.Line, StrictUtf8.GetString(_line.ToArray()));
        }
        catch (System.Text.DecoderFallbackException)
        {
            return new IpcLineResult(IpcLineKind.BadEncoding, null);
        }
    }
}
