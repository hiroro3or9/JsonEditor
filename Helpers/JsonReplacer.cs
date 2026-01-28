using System.Text.Json.Nodes;
using JsonEditor.Models;
using System.Collections.ObjectModel;
using System.Linq;

namespace JsonEditor.Helpers;

/// <summary>
/// JSONノードに対する置換処理を行うヘルパークラスです。
/// </summary>
public static class JsonReplacer
{
    /// <summary>
    /// JSONノードに対して、指定された置換ルールのリストを適用します。
    /// オブジェクトのプロパティや配列の要素を再帰的に走査して置換を行います。
    /// </summary>
    /// <param name="node">置換対象のJSONノード（nullの場合は何もしません）</param>
    /// <param name="rules">適用する置換ルールのコレクション</param>
    /// <param name="currentPath">現在のJSONパス（再帰呼び出し用、初期値は"$"）</param>
    public static void ApplyReplacements(JsonNode? node, IEnumerable<ReplacementRule> rules, string currentPath = "$")
    {
        if (node == null || !rules.Any()) return;

        if (node is JsonObject obj)
        {
            // コレクション変更時の反復処理エラーを防ぐため、キーをリストに変換
            var keys = obj.Select(x => x.Key).ToList();
            
            foreach (var key in keys)
            {
                var fullPath = currentPath == "$" ? $"$.{key}" : $"{currentPath}.{key}";

                // このキーがルールのいずれかに一致するか確認
                var rule = rules.FirstOrDefault(r => 
                {
                    if (r.Query.StartsWith('$'))
                    {
                        return r.Query == fullPath;
                    }
                    else
                    {
                        return r.Query == key;
                    }
                });

                if (rule != null)
                {
                    try
                    {
                        var replacementNode = JsonNode.Parse(rule.ReplacementValue);
                        obj[key] = replacementNode;
                    }
                    catch
                    {
                        // 無効な置換用JSONは無視する
                    }
                }
                else
                {
                    // 子要素に対して再帰的に適用
                    if (obj[key] is JsonNode child)
                    {
                        ApplyReplacements(child, rules, fullPath);
                    }
                }
            }
        }
        else if (node is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                var item = arr[i];
                if (item != null)
                {
                     // 配列インデックスをパスに追加 (例: $.users[0])
                    var itemPath = $"{currentPath}[{i}]";

                    // このパスがルールのいずれかに一致するか確認
                    var rule = rules.FirstOrDefault(r => r.Query == itemPath);

                    if (rule != null)
                    {
                        try
                        {
                            var replacementNode = JsonNode.Parse(rule.ReplacementValue);
                            arr[i] = replacementNode;
                        }
                        catch
                        {
                            // 無効な置換用JSONは無視する
                        }
                    }
                    else
                    {
                        ApplyReplacements(item, rules, itemPath);
                    }
                }
            }
        }
    }
}
