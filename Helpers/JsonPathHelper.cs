using System.Text;
using System.Text.Json;

namespace JsonEditor.Helpers;

public class JsonPathHelper
{
    public class JsonTokenInfo
    {
        public string Path { get; set; } = "";
        public int StartOffset { get; set; }
        public int Length { get; set; }
        public bool IsPropertyName { get; set; }
    }

    /// <summary>
    /// 指定された文字オフセット位置にあるJSONパスを返します。
    /// </summary>
    public static string GetPathAtOffset(string json, int offset)
    {
        if (string.IsNullOrEmpty(json) || offset < 0) return "$";
        if (offset > json.Length) offset = json.Length;

        // 有効なJSONであっても、途中で切り取るとパースエラー（予期せぬ入力終了）になる可能性があります。
        // そのため、Utf8JsonReaderを使用して先頭から解析を行い、指定されたオフセットに到達した時点で停止する方式を採用しています。
        // NOTE: 部分的なバイト列を渡した場合でも、Utf8JsonReaderは可能な限り解析を進めるため、このアプローチで問題ありません。
        
        var jsonBytes = Encoding.UTF8.GetBytes(json); // エンコーディングの問題を避けるため完全なバイト配列を取得
        // オフセットを超えるまで読み込む

        
        return ParsePathUntilOffset(jsonBytes, json, offset);
    }

    private static string ParsePathUntilOffset(byte[] jsonBytes, string originalJson, int targetCharOffset)
    {
        var reader = new Utf8JsonReader(jsonBytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        
        // スタックの格納内容: (現在のパスセグメント, 配列コンテキストかどうか, 現在の配列インデックス)
        var stack = new Stack<PathContext>();
        stack.Push(new PathContext { Path = "$", IsArray = false, Index = 0 });

        string? currentPropertyName = null;
        string lastPath = "$";

        try
        {
            while (reader.Read())
            {
                // ターゲットオフセットを通過したか確認
                int tokenCharStart = GetCharIndexFromByteIndex(originalJson, jsonBytes, (int)reader.TokenStartIndex);
                
                if (tokenCharStart > targetCharOffset)
                {
                    // カーソル位置を通過した。
                    // 最後にわかっているパスがおそらく目的のもの。
                    // ただし、もしトークン内部（長い文字列など）にいる場合は、そのトークンのパスが必要。
                    break;
                }

                lastPath = stack.Count > 0 ? stack.Peek().Path : "$";

                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName:
                        currentPropertyName = reader.GetString();
                        break;

                    case JsonTokenType.StartObject:
                        if (currentPropertyName != null)
                        {
                            var parent = stack.Peek();
                            string newPath = parent.Path == "$" 
                                ? $"$.{currentPropertyName}" 
                                : $"{parent.Path}.{currentPropertyName}";

                            stack.Push(new PathContext { Path = newPath, IsArray = false });
                            currentPropertyName = null;
                        }
                        else if (stack.Count > 0 && stack.Peek().IsArray)
                        {
                            var parent = stack.Peek();
                            string newPath = $"{parent.Path}[{parent.Index}]";
                            stack.Push(new PathContext { Path = newPath, IsArray = false });
                        }
                        break;

                    case JsonTokenType.EndObject:
                        if (stack.Count > 1) stack.Pop();
                        if (stack.Count > 0 && stack.Peek().IsArray) stack.Peek().Index++;
                        break;

                    case JsonTokenType.StartArray:
                        if (currentPropertyName != null)
                        {
                            var parent = stack.Peek();
                            string newPath = parent.Path == "$" 
                                ? $"$.{currentPropertyName}" 
                                : $"{parent.Path}.{currentPropertyName}";
                            
                            stack.Push(new PathContext { Path = newPath, IsArray = true, Index = 0 });
                            currentPropertyName = null;
                        }
                        else if (stack.Count > 0 && stack.Peek().IsArray)
                        {
                             var parent = stack.Peek();
                             string newPath = $"{parent.Path}[{parent.Index}]";
                             stack.Push(new PathContext { Path = newPath, IsArray = true, Index = 0 });
                        }
                        break;

                    case JsonTokenType.EndArray:
                        if (stack.Count > 1) stack.Pop();
                        if (stack.Count > 0 && stack.Peek().IsArray) stack.Peek().Index++;
                        break;

                    case JsonTokenType.String:
                    case JsonTokenType.Number:
                    case JsonTokenType.True:
                    case JsonTokenType.False:
                    case JsonTokenType.Null:
                         if (currentPropertyName != null)
                         {
                             // プロパティの値部分にいる。
                             // つまり、実質的に "$.propName" にいる状態。
                             // この値に対するパスを構築する。
                             
                             var parent = stack.Peek();
                             string propPath = parent.Path == "$" 
                                ? $"$.{currentPropertyName}" 
                                : $"{parent.Path}.{currentPropertyName}";
                             
                             // カーソルがこのトークン上にある場合、このパスを返す。
                             // ループ開始時に tokenCharStart > targetCharOffset をチェックしているので、
                             // ここに来たということはカーソルは現在位置あるいはそれより前にある。
                             // lastPath をこの特定の値のパスに更新する。
                             lastPath = propPath;

                             currentPropertyName = null;
                         }
                         else if (stack.Count > 0 && stack.Peek().IsArray)
                         {
                             var parent = stack.Peek();
                             string itemPath = $"{parent.Path}[{parent.Index}]";
                             lastPath = itemPath;

                             stack.Peek().Index++;
                         }
                        break;
                }
            }
        }
        catch
        {
            // Ignored, return last known good path
        }
        
        return lastPath;
    }

    /// <summary>
    /// JSON文字列を解析し、JSONパスと文字オフセット情報を持つトークンのリストを返します。
    /// ある程度無効なJSONに対しても堅牢ですが、基本的には有効またはそれに近いJSONを想定しています。
    /// </summary>
    public static List<JsonTokenInfo> ParseJsonPaths(string json)
    {
        var tokens = new List<JsonTokenInfo>();
        if (string.IsNullOrEmpty(json)) return tokens;

        // Use a byte array for Utf8JsonReader
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var options = new JsonReaderOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        };

        var reader = new Utf8JsonReader(jsonBytes, options);
        var pathStack = new Stack<(string Name, bool IsArray, int ArrayIndex)>();
        
        // 初期ルート
        pathStack.Push(("$", false, 0));

        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        // If we are in an array, the current object is an item of that array.
                        // We don't push a new path segment for the object itself if it's just an array item,
                        // but conceptual structure might need it.
                        // For path generation logic:
                        // If parent is array: path is parentPath[index]
                        // If parent is object: path is parentPath.propName (which was pushed on PropertyName)
                        
                        // However, Utf8JsonReader logic usually means we just entered a value.
                        if (pathStack.Count > 0)
                        {
                            var parent = pathStack.Peek();
                            if (parent.IsArray)
                            {
                                // We are starting an object inside an array
                                // We need to be careful not to double-push if we handle this logic at EndObject/Value
                            }
                        }
                        break;

                    case JsonTokenType.EndObject:
                        if (pathStack.Count > 1) // Don't pop root
                        {
                             var current = pathStack.Peek();
                             // If we were processing a property's value (which was an object), pop it.
                             // Logic detail: When we see StartObject, did we push? 
                             // Let's refine the stack logic below to be more standard.
                        }
                        break;

                    case JsonTokenType.StartArray:
                        break;

                    case JsonTokenType.EndArray:
                         break;
                         
                    // Standard approach for Utf8JsonReader path tracking is tricky because it's forward-only 
                    // and doesn't explicitly tell "StartProperty" vs "StartObject".
                    // Let's use a simpler recursive approach simulator or just track logic carefully.
                }
            }
        }
        catch
        {
            // Ignore parse errors for highlighting purposes
        }
        
        // Re-implementing with a more robust recursive-descent style simulated loop or just careful state tracking.
        // Actually, let's use a simpler approach that maps exactly what we need: Property Names and their Paths.
        
        return ParseTokensWithState(jsonBytes, json);
    }

    private static List<JsonTokenInfo> ParseTokensWithState(byte[] jsonBytes, string originalJson)
    {
        var tokens = new List<JsonTokenInfo>();
        var reader = new Utf8JsonReader(jsonBytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        
        // スタックの格納内容: (現在のパスセグメント, 配列コンテキストかどうか, 現在の配列インデックス)
        var stack = new Stack<PathContext>();
        stack.Push(new PathContext { Path = "$", IsArray = false, Index = 0 });

        // パスに追加するために、直前に遭遇したプロパティ名を追跡する
        string? currentPropertyName = null;

        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName:
                        currentPropertyName = reader.GetString();
                        
                        // このプロパティのフルパスを計算
                        var context = stack.Peek();
                        string fullPath;
                        if (context.Path == "$")
                        {
                            fullPath = $"$.{currentPropertyName}";
                        }
                        else
                        {
                            fullPath = $"{context.Path}.{currentPropertyName}";
                        }

                        // バイトオフセットを文字オフセットに変換
                        long tokenByteStart = reader.TokenStartIndex;
                        // 長さを計算。TokenStartIndexはキーの開始点（通常引用符を含む）。
                        // 正確な計算:
                        int charStart = GetCharIndexFromByteIndex(originalJson, jsonBytes, (int)tokenByteStart);
                        
                        // ハイライト用に、プロパティ名部分の正確な位置と長さを算出します。
                        // 文字列としてのトークン開始位置から、引用符を含む長さを計算します。
                        // reader.TokenStartIndex が開始点であり、reader.BytesConsumed がトークン終了直後の位置を示します。
                        int charEnd = GetCharIndexFromByteIndex(originalJson, jsonBytes, (int)reader.BytesConsumed);
                        int length = charEnd - charStart;

                        tokens.Add(new JsonTokenInfo
                        {
                            Path = fullPath,
                            StartOffset = charStart,
                            Length = length,
                            IsPropertyName = true
                        });
                        break;

                    case JsonTokenType.StartObject:
                        if (currentPropertyName != null)
                        {
                            var parent = stack.Peek();
                             string newPath = parent.Path == "$" 
                                ? $"$.{currentPropertyName}" 
                                : $"{parent.Path}.{currentPropertyName}";

                            stack.Push(new PathContext { Path = newPath, IsArray = false });
                            currentPropertyName = null;
                        }
                        else if (stack.Count > 0 && stack.Peek().IsArray)
                        {
                            // Object inside an array
                            var parent = stack.Peek();
                            string newPath = $"{parent.Path}[{parent.Index}]";
                            stack.Push(new PathContext { Path = newPath, IsArray = false });
                        }
                        else
                        {
                            // Root object or unexpected
                        }
                        break;

                    case JsonTokenType.EndObject:
                        if (stack.Count > 1) stack.Pop();
                        
                        // If we are likely inside an array (parent is array), increment index
                        if (stack.Count > 0 && stack.Peek().IsArray)
                        {
                            stack.Peek().Index++;
                        }
                        break;

                    case JsonTokenType.StartArray:
                        if (currentPropertyName != null)
                        {
                            var parent = stack.Peek();
                            string newPath = parent.Path == "$" 
                                ? $"$.{currentPropertyName}" 
                                : $"{parent.Path}.{currentPropertyName}";
                            
                            stack.Push(new PathContext { Path = newPath, IsArray = true, Index = 0 });
                            currentPropertyName = null;
                        }
                        else if (stack.Count > 0 && stack.Peek().IsArray)
                        {
                            // Array inside array
                             var parent = stack.Peek();
                             string newPath = $"{parent.Path}[{parent.Index}]";
                             stack.Push(new PathContext { Path = newPath, IsArray = true, Index = 0 });
                        }
                        break;

                    case JsonTokenType.EndArray:
                        if (stack.Count > 1) stack.Pop();
                        
                        // If parent is array, increment index
                        if (stack.Count > 0 && stack.Peek().IsArray)
                        {
                            stack.Peek().Index++;
                        }
                        break;

                    case JsonTokenType.String:
                    case JsonTokenType.Number:
                    case JsonTokenType.True:
                    case JsonTokenType.False:
                    case JsonTokenType.Null:
                         // Simple value.
                         // If we had a property name waiting, this is its value.
                         if (currentPropertyName != null)
                         {
                             // We don't push stack for simple values, just consume the property name.
                             currentPropertyName = null;
                         }
                         else if (stack.Count > 0 && stack.Peek().IsArray)
                         {
                             // Item in array
                             stack.Peek().Index++;
                         }
                        break;
                }
            }
        }
        catch
        {
            // Ignored
        }

        return tokens;
    }

    private class PathContext
    {
        public string Path { get; set; } = "$";
        public bool IsArray { get; set; }
        public int Index { get; set; }
    }

    private static int GetCharIndexFromByteIndex(string json, byte[] jsonBytes, int byteIndex)
    {
        if (byteIndex >= jsonBytes.Length) return json.Length;
        return Encoding.UTF8.GetCharCount(jsonBytes, 0, byteIndex);
    }
}
