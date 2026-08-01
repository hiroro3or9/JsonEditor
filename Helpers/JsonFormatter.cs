using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;

namespace JsonEditor.Helpers;

/// <summary>
/// JSONの整形・最小化を行うヘルパーです。
///
/// 従来は整形も最小化も <see cref="JsonNode"/>（可変DOM）を経由していました。
/// JsonNodeは要素ごとにヒープオブジェクトを確保するため、5MBのJSONで
/// 数十万個のノード・100MB近いヒープを生み、GC負荷の主因になっていました。
/// 置換ルールが無い間はDOMを持つ必要がまったくないため、
/// このクラスでは <see cref="JsonDocument"/>（プール済みバッファ1本＋メタデータのみ）を使い、
/// <see cref="JsonElement.WriteTo"/> でそのまま書き出します。
///
/// JsonNodeの葉は内部的にJsonElementであり、書き出し処理も同一の実装に委譲されるため、
/// 出力（文字列のエスケープ方針、数値の元表記の保持、インデント）は従来と一致します。
/// </summary>
public static class JsonFormatter
{
    /// <summary>
    /// 非ASCII文字をエスケープせずそのまま出力するエンコーダです（日本語をそのまま表示するため）。
    /// </summary>
    private static readonly JavaScriptEncoder TextEncoder = JavaScriptEncoder.Create(UnicodeRanges.All);

    private static readonly JsonWriterOptions IndentedOptions = new()
    {
        Indented = true,
        Encoder = TextEncoder
    };

    private static readonly JsonWriterOptions CompactOptions = new()
    {
        Indented = false,
        Encoder = TextEncoder
    };

    /// <summary>
    /// 書き出し結果です。UTF-8バイト数は書き出し時に判明するため、
    /// サイズ表示のための再スキャン（Encoding.UTF8.GetByteCount）を省けます。
    /// </summary>
    public readonly record struct WriteResult(string Text, int Utf8ByteCount);

    /// <summary>
    /// JSON文字列を1回のパースで整形し、必要なら最小化も同時に生成します。
    /// 不正なJSONの場合は <see cref="JsonException"/> を送出します。
    /// </summary>
    /// <param name="json">対象のJSON文字列</param>
    /// <param name="alsoMinify">最小化結果も同時に生成するかどうか</param>
    public static (string Formatted, WriteResult? Minified) FormatAndMinify(string json, bool alsoMinify)
    {
        using var document = JsonDocument.Parse(json);

        var formatted = Write(document.RootElement, IndentedOptions, json.Length).Text;
        WriteResult? minified = alsoMinify
            ? Write(document.RootElement, CompactOptions, json.Length)
            : null;

        return (formatted, minified);
    }

    /// <summary>
    /// JSON文字列を最小化します。DOMは構築しません。
    /// 不正なJSONの場合は <see cref="JsonException"/> を送出します。
    /// </summary>
    public static WriteResult Minify(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Write(document.RootElement, CompactOptions, json.Length);
    }

    /// <summary>
    /// JSON文字列の妥当性のみを検証します（DOMも文字列も生成しません）。
    /// 不正なJSONの場合は <see cref="JsonException"/> を送出します。
    /// </summary>
    public static void Validate(string json)
    {
        using var document = JsonDocument.Parse(json);
    }

    /// <summary>
    /// JsonNode を最小化して書き出します（置換ルール適用後の出力用）。
    /// node が null の場合はルートが "null" リテラルであることを意味し、"null" を出力します。
    /// </summary>
    public static WriteResult MinifyNode(JsonNode? node, int sizeHint)
    {
        var buffer = new ArrayBufferWriter<byte>(Math.Max(sizeHint, 256));
        using (var writer = new Utf8JsonWriter(buffer, CompactOptions))
        {
            if (node is null) writer.WriteNullValue();
            else node.WriteTo(writer);
        }
        return new WriteResult(Encoding.UTF8.GetString(buffer.WrittenSpan), buffer.WrittenCount);
    }

    private static WriteResult Write(JsonElement element, JsonWriterOptions options, int sizeHint)
    {
        var buffer = new ArrayBufferWriter<byte>(Math.Max(sizeHint, 256));
        using (var writer = new Utf8JsonWriter(buffer, options))
        {
            element.WriteTo(writer);
        }
        return new WriteResult(Encoding.UTF8.GetString(buffer.WrittenSpan), buffer.WrittenCount);
    }
}
