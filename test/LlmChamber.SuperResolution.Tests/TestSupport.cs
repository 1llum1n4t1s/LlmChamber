using System.Net;
using System.Security.Cryptography;
using System.Text;
using LlmChamber.SuperResolution;

namespace LlmChamber.SuperResolution.Tests;

/// <summary>テストごとに新しく作る一時フォルダー。破棄で中身ごと消す。</summary>
internal sealed class TempDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "llmchamber-superresolution-" + Guid.NewGuid().ToString("N"));

    public TempDirectory(bool create = true)
    {
        if (create) Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        if (Directory.Exists(Path)) Directory.Delete(Path, true);
    }
}

/// <summary>HTTP の端の fake。受けた回数を数え、決めた応答を返す。</summary>
internal sealed class ResponseHandler(byte[] data, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
{
    private int _count;
    public int Count => _count;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _count);
        return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(data) });
    }
}

/// <summary>同期で記録する進捗。Progress&lt;T&gt; は非同期に投げるため使わない。</summary>
internal sealed class RecordingProgress(Action<SuperResolutionProgress>? onReport = null) : IProgress<SuperResolutionProgress>
{
    public List<SuperResolutionProgress> Reports { get; } = [];

    public void Report(SuperResolutionProgress value)
    {
        Reports.Add(value);
        onReport?.Invoke(value);
    }
}

internal static class Models
{
    /// <summary>バイト列から、サイズとハッシュが一致する ModelInfo を作る。</summary>
    public static ModelInfo Describe(byte[] data, string fileName = "model.onnx") =>
        new(fileName, "https://example.test/model", data.Length, Convert.ToHexString(SHA256.HashData(data)));

    /// <summary>
    /// 近傍補間で scale 倍に拡大するだけの最小の ONNX モデル（Resize、入力 X: [1,3,h,w]）を、protobuf で組み立てる。
    /// extraInput を指定すると、入力が2つあるモデルになる。
    /// </summary>
    public static byte[] Resize(int scale, bool extraInput = false)
    {
        byte[] scales = Message(
            Varint(1, 4), Varint(2, 1),
            Bytes(4, [.. new float[] { 1, 1, scale, scale }.SelectMany(BitConverter.GetBytes)]),
            Text(8, "scales"));
        byte[] node = Message(
            Text(1, "X"), Text(1, ""), Text(1, "scales"), Text(2, "Y"), Text(3, "resize"), Text(4, "Resize"),
            Bytes(5, Message(Text(1, "mode"), Text(4, "nearest"), Varint(20, 3))),
            Bytes(5, Message(Text(1, "coordinate_transformation_mode"), Text(4, "asymmetric"), Varint(20, 3))),
            Bytes(5, Message(Text(1, "nearest_mode"), Text(4, "floor"), Varint(20, 3))));
        List<byte[]> graph = [Bytes(1, node), Text(2, "g"), Bytes(5, scales), Bytes(11, Input("X", Dim("n", 1), Dim("c", 3), Dim("h"), Dim("w")))];
        if (extraInput) graph.Add(Bytes(11, Input("unused", Dim("u", 1))));
        graph.Add(Bytes(12, Message(Text(1, "Y"), Bytes(2, Message(Bytes(1, Message(Varint(1, 1))))))));
        return Message(Varint(1, 8), Bytes(7, Message([.. graph])), Bytes(8, Message(Text(1, ""), Varint(2, 13))));
    }

    private static byte[] Input(string name, params byte[][] dims) =>
        Message(Text(1, name), Bytes(2, Message(Bytes(1, Message(Varint(1, 1), Bytes(2, Message([.. dims.Select(d => Bytes(1, d))])))))));

    private static byte[] Dim(string param, long? value = null) => value is { } v ? Varint(1, v) : Text(2, param);

    private static byte[] Message(params byte[][] fields) => [.. fields.SelectMany(f => f)];

    private static byte[] Varint(int field, long value)
    {
        List<byte> bytes = [.. Encode((ulong)field << 3)];
        bytes.AddRange(Encode((ulong)value));
        return [.. bytes];
    }

    private static byte[] Bytes(int field, byte[] payload) => [.. Encode(((ulong)field << 3) | 2), .. Encode((ulong)payload.Length), .. payload];

    private static byte[] Text(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));

    private static byte[] Encode(ulong value)
    {
        List<byte> bytes = [];
        while (value >= 0x80)
        {
            bytes.Add((byte)(value | 0x80));
            value >>= 7;
        }
        bytes.Add((byte)value);
        return [.. bytes];
    }
}
