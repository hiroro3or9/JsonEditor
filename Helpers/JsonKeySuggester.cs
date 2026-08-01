using System.Text.Json;
using JsonEditor.Models;

namespace JsonEditor.Helpers;

/// <summary>
/// 入力中のJSONから、置換ルールの候補キーを抽出します。
///
/// 固定の例（password など）は、そのキーが実際には存在しないことが大半で
/// 「押しても一致なし」になりがちでした。実データのキーから提示することで、
/// 押せば必ず一致する候補だけを並べます。
///
/// DOMは作らず <see cref="Utf8JsonReader"/> で1回走査するだけなので、
/// 大きなJSONでもパース1回分程度のコストで済みます。
/// </summary>
public static class JsonKeySuggester
{
    /// <summary>
    /// マスキング用途で選ばれやすいキーの部分文字列です。前にあるものほど優先します。
    /// </summary>
    private static readonly string[] PriorityKeywords =
    [
        "password", "passwd", "pwd", "secret", "token", "credential", "apikey", "api_key",
        "auth", "session", "cookie", "signature", "mail", "phone", "tel", "address",
        "birth", "card", "account", "username", "user", "name", "id"
    ];

    /// <summary>
    /// キーごとの集計です。
    /// </summary>
    private sealed class KeyInfo
    {
        public required string Name;
        public JsonValueKind Kind;
        public int Count;
        public int FirstIndex;
    }

    /// <summary>
    /// JSONからキー候補を抽出します。
    /// </summary>
    /// <param name="json">対象のJSON文字列（妥当であること）</param>
    /// <param name="max">返す候補の最大数</param>
    public static List<RuleSample> Suggest(string json, int max = 6)
    {
        var result = new List<RuleSample>();
        if (string.IsNullOrWhiteSpace(json)) return result;

        var keys = Collect(json);
        if (keys.Count == 0) return result;

        foreach (var key in Rank(keys, max))
        {
            result.Add(new RuleSample
            {
                Query = key.Name,
                Value = SuggestValue(key.Kind),
                Tooltip = $"{DescribeKind(key.Kind)}の値が {key.Count} 箇所にあります"
            });
        }

        return result;
    }

    /// <summary>
    /// キー名とその値の種別・出現回数を集計します（オブジェクト/配列の値は対象外）。
    /// </summary>
    private static List<KeyInfo> Collect(string json)
    {
        var map = new Dictionary<string, KeyInfo>(StringComparer.Ordinal);
        var order = new List<KeyInfo>();

        try
        {
            var reader = new Utf8JsonReader(JsonPathHelper.GetUtf8Bytes(json));
            string? pendingName = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    pendingName = reader.GetString();
                    continue;
                }

                if (pendingName == null) continue;

                var kind = MapKind(reader.TokenType);
                if (kind != JsonValueKind.Undefined)
                {
                    if (map.TryGetValue(pendingName, out var existing))
                    {
                        existing.Count++;
                    }
                    else
                    {
                        var info = new KeyInfo
                        {
                            Name = pendingName,
                            Kind = kind,
                            Count = 1,
                            FirstIndex = order.Count
                        };
                        map[pendingName] = info;
                        order.Add(info);
                    }
                }

                pendingName = null;
            }
        }
        catch (JsonException)
        {
            // 解析途中で壊れていても、そこまでに拾えた候補を返す
        }

        return order;
    }

    /// <summary>
    /// 候補を「マスキングしたくなる名前」→「出現回数」の順に並べ、
    /// 文字列だけに偏らないよう数値・真偽値も1つずつ混ぜます。
    /// </summary>
    private static List<KeyInfo> Rank(List<KeyInfo> keys, int max)
    {
        var sorted = keys
            .OrderBy(PriorityOf)
            .ThenByDescending(k => k.Count)
            .ThenBy(k => k.FirstIndex)
            .ToList();

        var picked = new List<KeyInfo>();

        // まずは優先度の高いものから
        foreach (var key in sorted)
        {
            if (picked.Count >= Math.Max(1, max - 2)) break;
            picked.Add(key);
        }

        // 種類が偏らないよう、文字列以外も確保する
        foreach (var kind in new[] { JsonValueKind.Number, JsonValueKind.True, JsonValueKind.False })
        {
            if (picked.Count >= max) break;
            if (picked.Any(k => IsSameGroup(k.Kind, kind))) continue;

            var candidate = sorted.FirstOrDefault(k => IsSameGroup(k.Kind, kind) && !picked.Contains(k));
            if (candidate != null) picked.Add(candidate);
        }

        // 余りがあれば順位どおりに埋める
        foreach (var key in sorted)
        {
            if (picked.Count >= max) break;
            if (!picked.Contains(key)) picked.Add(key);
        }

        return picked;
    }

    /// <summary>true / false は同じ「真偽値」グループとして扱います。</summary>
    private static bool IsSameGroup(JsonValueKind a, JsonValueKind b)
    {
        if (a is JsonValueKind.True or JsonValueKind.False && b is JsonValueKind.True or JsonValueKind.False) return true;
        return a == b;
    }

    /// <summary>
    /// 名前が優先キーワードにどれだけ近いか（小さいほど優先）。
    /// </summary>
    private static int PriorityOf(KeyInfo key)
    {
        for (int i = 0; i < PriorityKeywords.Length; i++)
        {
            if (key.Name.Contains(PriorityKeywords[i], StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return PriorityKeywords.Length;
    }

    /// <summary>
    /// 元の値と同じ種別になる置換値を提案します（型を変えてしまわないため）。
    /// </summary>
    private static string SuggestValue(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Number => "0",
        JsonValueKind.True or JsonValueKind.False => "false",
        JsonValueKind.Null => "null",
        _ => "\"***\""
    };

    private static string DescribeKind(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Number => "数値",
        JsonValueKind.True or JsonValueKind.False => "真偽値",
        JsonValueKind.Null => "null",
        _ => "文字列"
    };

    private static JsonValueKind MapKind(JsonTokenType token) => token switch
    {
        JsonTokenType.String => JsonValueKind.String,
        JsonTokenType.Number => JsonValueKind.Number,
        JsonTokenType.True => JsonValueKind.True,
        JsonTokenType.False => JsonValueKind.False,
        JsonTokenType.Null => JsonValueKind.Null,
        // オブジェクト・配列の値は、まるごと置き換える用途が少ないため候補にしない
        _ => JsonValueKind.Undefined
    };
}
