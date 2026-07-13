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
    /// バイトオフセット→文字オフセットの変換を前方走査で増分計算するヘルパー。
    /// 毎回先頭から GetCharCount を呼ぶと O(n^2) になるため、
    /// 前回位置からの差分のみをデコードして O(n) に抑える。
    /// ASCIIのみの場合はバイト==文字なので変換自体をスキップする。
    /// </summary>
    private struct Utf8OffsetConverter
    {
        private readonly byte[] _bytes;
        private readonly bool _isAscii;
        private int _byteIndex;
        private int _charIndex;
        private readonly int _charLength;

        public Utf8OffsetConverter(byte[] bytes, int charLength)
        {
            _bytes = bytes;
            _charLength = charLength;
            _isAscii = bytes.Length == charLength;
            _byteIndex = 0;
            _charIndex = 0;
        }

        public int ToCharIndex(int byteIndex)
        {
            if (byteIndex >= _bytes.Length) return _charLength;
            if (_isAscii) return byteIndex;

            if (byteIndex < _byteIndex)
            {
                // 後退した場合のみ先頭から再計算（通常発生しない）
                _byteIndex = 0;
                _charIndex = 0;
            }

            _charIndex += Encoding.UTF8.GetCharCount(_bytes, _byteIndex, byteIndex - _byteIndex);
            _byteIndex = byteIndex;
            return _charIndex;
        }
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
        var jsonBytes = Encoding.UTF8.GetBytes(json);

        // ターゲット文字オフセットをバイトオフセットへ一度だけ変換し、
        // ループ内でのトークン毎のバイト→文字変換（O(n^2)の原因）を排除する。
        int targetByteOffset = offset >= json.Length
            ? jsonBytes.Length
            : Encoding.UTF8.GetByteCount(json.AsSpan(0, offset));

        return ParsePathUntilOffset(jsonBytes, targetByteOffset);
    }

    private static string ParsePathUntilOffset(byte[] jsonBytes, int targetByteOffset)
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
                // ターゲットオフセットを通過したか確認（バイト同士の比較なので変換コストゼロ）
                if (reader.TokenStartIndex > targetByteOffset)
                {
                    // カーソル位置を通過した。最後にわかっているパスがおそらく目的のもの。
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
                             // プロパティの値部分にいる。この値に対するパスを構築する。
                             var parent = stack.Peek();
                             string propPath = parent.Path == "$"
                                ? $"$.{currentPropertyName}"
                                : $"{parent.Path}.{currentPropertyName}";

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
        if (string.IsNullOrEmpty(json)) return new List<JsonTokenInfo>();

        var jsonBytes = Encoding.UTF8.GetBytes(json);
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

        // バイト→文字オフセット変換は前方へ増分計算する（O(n^2)回避）
        var converter = new Utf8OffsetConverter(jsonBytes, originalJson.Length);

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
                        string fullPath = context.Path == "$"
                            ? $"$.{currentPropertyName}"
                            : $"{context.Path}.{currentPropertyName}";

                        // バイトオフセットを文字オフセットに変換（増分計算・単調増加）
                        int charStart = converter.ToCharIndex((int)reader.TokenStartIndex);
                        int charEnd = converter.ToCharIndex((int)reader.BytesConsumed);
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
                         if (currentPropertyName != null)
                         {
                             currentPropertyName = null;
                         }
                         else if (stack.Count > 0 && stack.Peek().IsArray)
                         {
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
}
