using System.Text.Json.Nodes;
using JsonEditor.Models;

namespace JsonEditor.Helpers;

/// <summary>
/// JSONノードに対する置換処理を行うヘルパークラスです。
///
/// 旧実装はキーごとに <c>rules.FirstOrDefault(ラムダ)</c> を呼んでおり、
/// ルール数に比例した線形探索に加えて、キャプチャを伴うクロージャが
/// キーの数だけヒープに確保されていました。
/// さらにオブジェクトごとに <c>Select().ToList()</c> でキー一覧を作っていたため、
/// 10万要素のJSONでは10万個のリストと10万個のクロージャが発生していました。
///
/// 現在はルールを事前に辞書へ展開し（<see cref="ReplacementPlan"/>）、
/// 照合を O(1) のハッシュ参照にしています。
/// 置換値のJSONパースもルールごとに一度だけ行い、キーごとの再パースを排除しています。
/// </summary>
public static class JsonReplacer
{
    /// <summary>
    /// 置換ルールを照合しやすい形に前処理したものです。
    /// </summary>
    private sealed class ReplacementPlan
    {
        /// <summary>プロパティ名指定のルール（キー名 → 置換内容）。</summary>
        public Dictionary<string, Entry>? ByName;

        /// <summary>フルパス指定のルール（"$..." → 置換内容）。</summary>
        public Dictionary<string, Entry>? ByPath;

        /// <summary>置換値が不正なJSONだったルールのキー。置換をスキップするために保持します。</summary>
        public HashSet<string>? Invalid;

        public bool IsEmpty => ByName == null && ByPath == null;
    }

    /// <summary>
    /// 1件のルールの置換内容です。
    /// 一致件数をルール単位で数え上げるため、元のルールの位置（添字）も持ちます。
    /// </summary>
    private readonly record struct Entry(JsonNode? Value, int RuleIndex);

    /// <summary>
    /// JSONノードに対して、指定された置換ルールのリストを適用します。
    /// オブジェクトのプロパティや配列の要素を再帰的に走査して置換を行います。
    /// </summary>
    /// <param name="node">置換対象のJSONノード（nullの場合は何もしません）</param>
    /// <param name="rules">適用する置換ルールのリスト</param>
    /// <param name="currentPath">現在のJSONパス（初期値は"$"）</param>
    /// <returns>
    /// ルールごとの置換件数（<paramref name="rules"/> と同じ並び）。
    /// UIへ「何件置換されたか」を返すために使います。
    /// </returns>
    public static int[] ApplyReplacements(JsonNode? node, IReadOnlyList<ReplacementRule> rules, string currentPath = "$")
    {
        var counts = new int[rules.Count];
        if (node == null) return counts;

        var plan = BuildPlan(rules);
        if (plan.IsEmpty) return counts;

        Apply(node, plan, currentPath, counts);
        return counts;
    }

    /// <summary>
    /// ルール一覧を辞書へ展開します。置換値のパースもここで一度だけ行います。
    /// 無効化されたルール（チェックを外した行）は最初から対象外です。
    /// </summary>
    private static ReplacementPlan BuildPlan(IReadOnlyList<ReplacementRule> rules)
    {
        var plan = new ReplacementPlan();

        for (int i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            if (!rule.IsEnabled) continue;

            var query = rule.Query;
            if (string.IsNullOrEmpty(query)) continue;

            JsonNode? value;
            try
            {
                value = JsonNode.Parse(rule.ReplacementValue);
            }
            catch
            {
                // 無効な置換用JSONは無視する（該当キーは置換せず、子要素の走査を続ける）
                (plan.Invalid ??= new HashSet<string>(StringComparer.Ordinal)).Add(query);
                continue;
            }

            var entry = new Entry(value, i);

            // 同じクエリが複数行に書かれている場合は、旧実装（FirstOrDefault）と同様に先勝ちとする
            if (query[0] == '$')
            {
                (plan.ByPath ??= new Dictionary<string, Entry>(StringComparer.Ordinal)).TryAdd(query, entry);
            }
            else
            {
                (plan.ByName ??= new Dictionary<string, Entry>(StringComparer.Ordinal)).TryAdd(query, entry);
            }
        }

        return plan;
    }

    private static void Apply(JsonNode node, ReplacementPlan plan, string currentPath, int[] counts)
    {
        if (node is JsonObject obj)
        {
            // コレクション変更時の反復処理エラーを防ぐため、キーを配列へ退避する。
            // 件数が分かっているので List ではなく配列を1本だけ確保する。
            var keys = new string[obj.Count];
            int i = 0;
            foreach (var pair in obj) keys[i++] = pair.Key;

            foreach (var key in keys)
            {
                var fullPath = currentPath == "$" ? $"$.{key}" : $"{currentPath}.{key}";

                // O(1) のハッシュ参照。パス指定を優先し、次にプロパティ名指定を見る。
                if (plan.ByPath != null && plan.ByPath.TryGetValue(fullPath, out var pathEntry))
                {
                    obj[key] = pathEntry.Value?.DeepClone();
                    counts[pathEntry.RuleIndex]++;
                    continue;
                }

                if (plan.ByName != null && plan.ByName.TryGetValue(key, out var nameEntry))
                {
                    obj[key] = nameEntry.Value?.DeepClone();
                    counts[nameEntry.RuleIndex]++;
                    continue;
                }

                // 置換値が不正だったルールに一致する場合は、置換せずここで打ち切る
                // （旧実装と同じく、その配下は走査しない）
                if (IsInvalidTarget(plan, fullPath, key)) continue;

                // 子要素に対して再帰的に適用
                if (obj[key] is JsonNode child)
                {
                    Apply(child, plan, fullPath, counts);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                var item = arr[i];
                if (item == null) continue;

                // 配列インデックスをパスに追加 (例: $.users[0])
                var itemPath = $"{currentPath}[{i}]";

                if (plan.ByPath != null && plan.ByPath.TryGetValue(itemPath, out var pathEntry))
                {
                    arr[i] = pathEntry.Value?.DeepClone();
                    counts[pathEntry.RuleIndex]++;
                    continue;
                }

                if (plan.Invalid != null && plan.Invalid.Contains(itemPath)) continue;

                Apply(item, plan, itemPath, counts);
            }
        }
    }

    private static bool IsInvalidTarget(ReplacementPlan plan, string fullPath, string key)
    {
        if (plan.Invalid == null) return false;
        return plan.Invalid.Contains(fullPath) || plan.Invalid.Contains(key);
    }
}
