using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;

namespace JsonEditor.Helpers;

/// <summary>
/// エスケープされたJSON文字列の展開と、JSONの文字列リテラル化を行うヘルパーです。
///
/// ログやDBのカラムに格納されたJSONは <c>"{\"id\":1}"</c> のように
/// 文字列としてエスケープされた形で手に入ることが多く、
/// これを手作業で戻すのは非常に手間がかかります。
/// このクラスはその往復（展開／再エスケープ）を担当します。
/// </summary>
public static class JsonEscapeHelper
{
    /// <summary>
    /// 多重エスケープ（<c>\\\"</c> のように複数回エスケープされたもの）に対応するための最大試行回数です。
    /// 際限なく剥がし続けて無限ループにならないよう上限を設けています。
    /// </summary>
    private const int MaxUnescapeDepth = 5;

    /// <summary>
    /// 入れ子展開の再帰上限です。異常なデータで StackOverflow を起こさないための保険です。
    /// </summary>
    private const int MaxNestedDepth = 64;

    /// <summary>
    /// 非ASCII文字をエスケープせずそのまま出力するエンコーダです（日本語を \uXXXX にしないため）。
    /// </summary>
    private static readonly JavaScriptEncoder TextEncoder = JavaScriptEncoder.Create(UnicodeRanges.All);

    private static readonly JsonSerializerOptions LiteralOptions = new()
    {
        Encoder = TextEncoder
    };

    private static readonly JsonSerializerOptions IndentedOptions = new()
    {
        WriteIndented = true,
        Encoder = TextEncoder
    };

    /// <summary>
    /// テキスト全体がエスケープされたJSON文字列である可能性を、軽量に判定します。
    /// バナー表示の要否を打鍵ごとに判断するため、実際の展開は行いません。
    /// </summary>
    public static bool LooksEscapedWhole(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        var span = text.AsSpan().Trim();

        // 呼び出し元が「パースに失敗したテキスト」または「文字列リテラルなJSON」に
        // 限定して呼ぶため、ここでは形の判定だけを行う。
        // エスケープされたJSONの開始形（ \"{\" / \"[\" ）が含まれているか
        return text.Contains("{\\\"", StringComparison.Ordinal)
            || text.Contains("[\\\"", StringComparison.Ordinal)
            || text.Contains("{\\n", StringComparison.Ordinal)
            || (span.Length >= 2 && span[0] == '"' && span[^1] == '"');
    }

    /// <summary>
    /// 有効なJSONの中に、さらにJSON文字列が埋め込まれている可能性を軽量に判定します。
    /// 通常のJSONでは <c>{\"</c> という並びは文字列の内側にしか現れないため、
    /// パースせずに高い精度で候補を絞り込めます。
    /// </summary>
    public static bool LooksEscapedNested(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        return text.Contains("{\\\"", StringComparison.Ordinal)
            || text.Contains("[{\\\"", StringComparison.Ordinal)
            || text.Contains("[\\\"", StringComparison.Ordinal);
    }

    /// <summary>
    /// ルートが文字列のJSON（例: <c>"{\"id\":1}"</c>）について、
    /// その中身がJSONらしいかどうかを判定します。
    /// 多重エスケープ（<c>{\\\"</c>）でも検出できるよう「波括弧＋バックスラッシュ」で見ます。
    /// </summary>
    public static bool LooksEscapedInString(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        return text.Contains("{\\", StringComparison.Ordinal)
            || text.Contains("[\\", StringComparison.Ordinal);
    }

    /// <summary>
    /// テキスト全体をJSON文字列として展開します。
    /// 「展開結果が有効なJSONオブジェクト/配列になる」場合のみ成功とするため、
    /// 通常の文章やすでに正しいJSONを誤って壊すことはありません。
    /// </summary>
    /// <param name="text">展開対象のテキスト</param>
    /// <param name="unescaped">展開結果（整形済み）</param>
    public static bool TryUnescapeWhole(string? text, out string unescaped)
    {
        unescaped = string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var current = text.Trim();

        // すでに素のJSONなら何もしない
        if (IsStructuralJson(current, out _)) return false;

        for (int i = 0; i < MaxUnescapeDepth; i++)
        {
            if (!TryUnescapeOnce(current, out var next)) return false;

            current = next.Trim();

            if (IsStructuralJson(current, out var formatted))
            {
                unescaped = formatted;
                return true;
            }

            // 元データで改行が1段しかエスケープされていない場合、展開結果の文字列内に
            // 生の改行が残りJSONとして不正になる。文字列の内側の制御文字だけを
            // エスケープし直して救済する（トークン間の空白には触れない）。
            var repaired = RepairControlCharsInStrings(current);
            if (!ReferenceEquals(repaired, current) && IsStructuralJson(repaired, out var repairedFormatted))
            {
                unescaped = repairedFormatted;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// JSON内の「値がJSON文字列になっているプロパティ」を、本物のJSONへ展開します。
    /// 例: <c>{"payload":"{\"id\":1}"}</c> → <c>{"payload":{"id":1}}</c>
    /// </summary>
    /// <param name="json">対象のJSON文字列（有効であること）</param>
    /// <param name="expanded">展開結果（整形済み）。展開対象が無ければ空文字。</param>
    /// <returns>展開した箇所の数。0なら対象なし。</returns>
    public static int TryExpandNested(string json, out string expanded)
    {
        expanded = string.Empty;
        if (string.IsNullOrWhiteSpace(json)) return 0;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return 0;
        }

        if (root is null) return 0;

        int count = 0;
        var result = ExpandNode(root, 0, ref count);
        if (count == 0) return 0;

        expanded = result?.ToJsonString(IndentedOptions) ?? json;
        return count;
    }

    /// <summary>
    /// JSONをソースコードに貼り付けられる文字列リテラルへエスケープします。
    /// </summary>
    /// <param name="json">対象のJSON文字列</param>
    /// <param name="includeQuotes">前後のダブルクォートを含めるかどうか</param>
    public static string EscapeAsStringLiteral(string json, bool includeQuotes)
    {
        var literal = JsonSerializer.Serialize(json, LiteralOptions);
        if (includeQuotes) return literal;

        // Serializeの結果は必ず "..." 形式なので、両端を落とすだけでよい
        return literal.Length >= 2 ? literal[1..^1] : literal;
    }

    /// <summary>
    /// 1段階だけエスケープを剥がします。
    /// 前後のダブルクォートは有無どちらでも受け付けます
    /// （ログから途中だけコピーした断片にも対応するため）。
    /// </summary>
    private static bool TryUnescapeOnce(string text, out string result)
    {
        result = string.Empty;

        var body = text;
        bool quoted = body.Length >= 2 && body[0] == '"' && body[^1] == '"';

        if (quoted)
        {
            body = body[1..^1];
        }
        else if (!body.Contains('\\'))
        {
            // クォートも無く、エスケープ記号も無いなら展開の余地は無い
            return false;
        }

        // 生の改行/タブはJSON文字列リテラルに含められないため、事前にエスケープする。
        // ここで触るのは制御文字のみで、既存のバックスラッシュには影響しない。
        var literal = "\"" + EscapeControlChars(body) + "\"";

        try
        {
            var value = JsonSerializer.Deserialize<string>(literal);
            if (value is null) return false;

            result = value;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 文字列中の制御文字をJSONのエスケープ表記へ置き換えます。
    /// </summary>
    private static string EscapeControlChars(string value)
    {
        bool needsEscape = false;
        foreach (var c in value)
        {
            if (c < 0x20) { needsEscape = true; break; }
        }

        if (!needsEscape) return value;

        var sb = new StringBuilder(value.Length + 16);
        foreach (var c in value)
        {
            if (c < 0x20) AppendEscaped(sb, c);
            else sb.Append(c);
        }

        return sb.ToString();
    }

    /// <summary>
    /// 制御文字1文字をJSONのエスケープ表記で追記します。
    /// </summary>
    private static void AppendEscaped(StringBuilder sb, char c)
    {
        switch (c)
        {
            case '\n': sb.Append("\\n"); break;
            case '\r': sb.Append("\\r"); break;
            case '\t': sb.Append("\\t"); break;
            case '\b': sb.Append("\\b"); break;
            case '\f': sb.Append("\\f"); break;
            default: sb.Append("\\u").Append(((int)c).ToString("x4")); break;
        }
    }

    /// <summary>
    /// JSON文字列の「値の内側」に残った生の制御文字だけをエスケープし直します。
    /// トークンの区切りとしての改行・タブ（文字列の外側）は正当な空白なので手を付けません。
    /// 変更が不要な場合は入力をそのまま返します。
    /// </summary>
    private static string RepairControlCharsInStrings(string json)
    {
        bool inString = false;
        bool escaped = false;
        bool changed = false;

        var sb = new StringBuilder(json.Length + 16);

        foreach (var c in json)
        {
            if (!inString)
            {
                if (c == '"') inString = true;
                sb.Append(c);
                continue;
            }

            if (escaped)
            {
                escaped = false;
                sb.Append(c);
                continue;
            }

            switch (c)
            {
                case '\\':
                    escaped = true;
                    sb.Append(c);
                    break;
                case '"':
                    inString = false;
                    sb.Append(c);
                    break;
                default:
                    if (c < 0x20)
                    {
                        AppendEscaped(sb, c);
                        changed = true;
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }

        return changed ? sb.ToString() : json;
    }

    /// <summary>
    /// 文字列が「オブジェクトまたは配列としての有効なJSON」かどうかを判定し、整形結果も返します。
    /// スカラー（数値だけ、文字列だけ）は展開の成功条件から除外しています。
    /// 例えば "123" を数値123へ変えてしまうのは利用者の意図と異なるためです。
    /// </summary>
    private static bool IsStructuralJson(string text, out string formatted)
    {
        formatted = string.Empty;

        var span = text.AsSpan().Trim();
        if (span.Length < 2) return false;
        if (span[0] != '{' && span[0] != '[') return false;

        try
        {
            var (result, _) = JsonFormatter.FormatAndMinify(text, false);
            formatted = result;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// ノードを再帰的に走査し、JSON文字列になっている値を本物のノードへ置き換えます。
    /// </summary>
    private static JsonNode? ExpandNode(JsonNode? node, int depth, ref int count)
    {
        if (node is null || depth > MaxNestedDepth) return node;

        switch (node)
        {
            case JsonObject obj:
            {
                // 走査中にコレクションを変更するため、キーのスナップショットを取る
                foreach (var key in obj.Select(kv => kv.Key).ToList())
                {
                    var replaced = ExpandNode(obj[key], depth + 1, ref count);
                    if (!ReferenceEquals(replaced, obj[key]))
                    {
                        obj[key] = replaced;
                    }
                }
                return obj;
            }

            case JsonArray array:
            {
                for (int i = 0; i < array.Count; i++)
                {
                    var replaced = ExpandNode(array[i], depth + 1, ref count);
                    if (!ReferenceEquals(replaced, array[i]))
                    {
                        array[i] = replaced;
                    }
                }
                return array;
            }

            case JsonValue value when value.TryGetValue<string>(out var text):
            {
                if (!IsStructuralJson(text, out _)) return node;

                try
                {
                    var parsed = JsonNode.Parse(text);
                    if (parsed is null) return node;

                    count++;
                    // 展開した中身がさらにエスケープを含む場合もあるため再帰する
                    return ExpandNode(parsed, depth + 1, ref count);
                }
                catch (JsonException)
                {
                    return node;
                }
            }

            default:
                return node;
        }
    }
}
