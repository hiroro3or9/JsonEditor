namespace JsonEditor.Models;

/// <summary>
/// 置換ルールの入力候補（チップ1つ分）です。
/// 「よく使う例」と、入力中のJSONから抽出したキー候補の両方に使います。
/// </summary>
public sealed class RuleSample
{
    /// <summary>対象キー（プロパティ名）です。</summary>
    public required string Query { get; init; }

    /// <summary>置換後の値（JSONリテラル）です。</summary>
    public required string Value { get; init; }

    /// <summary>チップに表示する文言です。</summary>
    public string Label => $"{Query} → {Value}";

    /// <summary>補足説明（出現回数や値の型）です。</summary>
    public string Tooltip { get; init; } = string.Empty;
}
