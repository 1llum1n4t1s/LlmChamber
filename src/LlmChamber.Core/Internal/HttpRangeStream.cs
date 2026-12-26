using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace LlmChamber.Internal;

/// <summary>
/// HTTP Range 要求で、リモートファイルの読んだ部分だけを取得する読み取り専用ストリーム。
/// 末尾（ZIP の目次がある場所）は開くときにまとめて取得して保持する。
/// 前方への小さな移動は読み飛ばし、離れた位置への移動だけを新しい要求にする。
/// </summary>
internal sealed class HttpRangeStream : Stream
{
    private const int TailLength = 128 * 1024;
    private const int MaxSkipLength = 256 * 1024;

    private readonly HttpClient _httpClient;
    private readonly string _url;
    private readonly byte[] _tail;
    private readonly long _tailStart;
    private readonly long _length;
    private HttpResponseMessage? _response;
    private Stream? _body;
    /// <summary>_body が次に返すバイトの位置。</summary>
    private long _bodyPosition;
    private long _position;

    private HttpRangeStream(HttpClient httpClient, string url, byte[] tail, long length)
    {
        _httpClient = httpClient;
        _url = url;
        _tail = tail;
        _length = length;
        _tailStart = length - tail.Length;
    }

    /// <summary>取得したバイト数の通知（引数は今回読んだバイト数）。</summary>
    public Action<int>? BytesReceived { get; set; }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    /// <summary>ストリームを開く。サーバーが Range 要求に対応していなければ null を返す。</summary>
    public static async Task<HttpRangeStream?> TryOpenAsync(
        HttpClient httpClient, string url, CancellationToken cancellationToken)
    {
        // 配布元のストレージは末尾指定（bytes=-N）を受け付けないため、先に全長を調べる。
        long length;
        using (HttpResponseMessage probe = await SendAsync(httpClient, url, 0, 0, cancellationToken))
        {
            if (probe.StatusCode != HttpStatusCode.PartialContent ||
                probe.Content.Headers.ContentRange?.Length is not > 0)
            {
                return null;
            }

            length = probe.Content.Headers.ContentRange.Length.Value;
        }

        long tailStart = Math.Max(0, length - TailLength);
        using HttpResponseMessage response = await SendAsync(httpClient, url, tailStart, length - 1, cancellationToken);
        ThrowIfUnexpectedRange(response, tailStart, length);
        byte[] tail = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (tail.Length != length - tailStart)
        {
            throw new EndOfStreamException("ダウンロードが途中で終了しました。");
        }

        return new HttpRangeStream(httpClient, url, tail, length);
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient httpClient, string url, long from, long to, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(from, to);
        return await HttpFileDownloader.SendAsync(httpClient, request, cancellationToken);
    }

    private static void ThrowIfUnexpectedRange(HttpResponseMessage response, long from, long length)
    {
        response.EnsureSuccessStatusCode();
        ContentRangeHeaderValue? range = response.Content.Headers.ContentRange;
        if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != from || range.Length != length)
        {
            throw new HttpRequestException("サーバーが要求した範囲と異なる応答を返しました。");
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0 || _position >= _length) return 0;

        if (_position >= _tailStart)
        {
            int offset = (int)(_position - _tailStart);
            int count = Math.Min(buffer.Length, _tail.Length - offset);
            _tail.AsMemory(offset, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        await MoveBodyToPositionAsync(cancellationToken);

        int limit = (int)Math.Min(buffer.Length, _tailStart - _position);
        int read = await _body!.ReadAsync(buffer[..limit], cancellationToken);
        if (read == 0)
        {
            throw new EndOfStreamException("ダウンロードが途中で終了しました。");
        }

        _bodyPosition += read;
        _position += read;
        BytesReceived?.Invoke(read);
        return read;
    }

    private async Task MoveBodyToPositionAsync(CancellationToken cancellationToken)
    {
        long distance = _position - _bodyPosition;
        if (_body is not null && distance is >= 0 and <= MaxSkipLength)
        {
            byte[] skipped = new byte[distance];
            await _body.ReadExactlyAsync(skipped, cancellationToken);
            _bodyPosition = _position;
            return;
        }

        CloseBody();
        HttpResponseMessage response = await SendAsync(
            _httpClient, _url, _position, _tailStart - 1, cancellationToken);
        try
        {
            ThrowIfUnexpectedRange(response, _position, _length);
            _body = await response.Content.ReadAsStreamAsync(cancellationToken);
        }
        catch
        {
            response.Dispose();
            throw;
        }

        _response = response;
        _bodyPosition = _position;
    }

    private void CloseBody()
    {
        _body?.Dispose();
        _response?.Dispose();
        _body = null;
        _response = null;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        return _position;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) CloseBody();
        base.Dispose(disposing);
    }
}
