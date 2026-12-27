using System.Buffers;
using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace QuickTranslate.Services;

/// <summary>Writes a screenshot into the JSON data URL without building a full Base64 string.</summary>
internal sealed class PngJsonContent : HttpContent
{
    internal const string DataUrlPrefix = "data:image/png;base64,";
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private readonly byte[] _png;
    private readonly byte[] _json;
    private readonly int _split;

    public PngJsonContent(Dictionary<string, object?> request, byte[] png)
    {
        _png = png;
        _json = JsonSerializer.SerializeToUtf8Bytes(request, Options);
        _split = FindUrlEnd(_json);
        Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
    }

    private static int FindUrlEnd(ReadOnlySpan<byte> json)
    {
        // Match a property, not a substring that could also occur in the user's prompt.
        var reader = new Utf8JsonReader(json);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("url"u8) &&
                reader.Read() && reader.TokenType == JsonTokenType.String && reader.ValueTextEquals(DataUrlPrefix))
            {
                return checked((int)reader.BytesConsumed - 1);
            }
        }

        throw new InvalidOperationException("截图请求缺少图片地址。");
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _json.Length + ((_png.LongLength + 2) / 3) * 4;
        return true;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(
        Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        // Every non-final chunk must contain a multiple of three bytes to avoid embedded padding.
        const int inputChunk = 3 * 8192;
        await stream.WriteAsync(_json.AsMemory(0, _split), cancellationToken).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(inputChunk / 3 * 4);
        try
        {
            for (var offset = 0; offset < _png.Length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(inputChunk, _png.Length - offset);
                var status = Base64.EncodeToUtf8(_png.AsSpan(offset, count), buffer, out var consumed, out var written);
                if (status != OperationStatus.Done || consumed != count)
                {
                    throw new InvalidOperationException("截图编码失败。");
                }

                await stream.WriteAsync(buffer.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                offset += consumed;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }

        await stream.WriteAsync(_json.AsMemory(_split), cancellationToken).ConfigureAwait(false);
    }
}
