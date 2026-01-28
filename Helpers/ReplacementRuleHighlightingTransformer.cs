using ICSharpCode.AvalonEdit.Rendering;
using ICSharpCode.AvalonEdit.Document;
using System.Windows.Media;
using System.Collections.ObjectModel;
using JsonEditor.Models;
using System.Windows;

namespace JsonEditor.Helpers;

/// <summary>
/// 置換ルールに基づいてJSONエディタ内のテキストをハイライトするクラスです。
/// </summary>
public class ReplacementRuleHighlightingTransformer : DocumentColorizingTransformer
{
    private readonly ObservableCollection<ReplacementRule> _rules;
    private List<JsonPathHelper.JsonTokenInfo> _cachedTokens = new();
    private string _lastText = string.Empty;

    // ハイライト用のブラシ（やや透明な薄黄色）
    // あまり主張しすぎないが見やすい色を使用。
    private static readonly SolidColorBrush HighlightBrush = new SolidColorBrush(Color.FromArgb(100, 255, 235, 59)); // Material Yellow 500 相当

    public ReplacementRuleHighlightingTransformer(ObservableCollection<ReplacementRule> rules)
    {
        _rules = rules;
        // 本来はBehaviorやOwner経由で変更を購読すべきだが、現在は明示的な再描画リクエストに依存している。
        // トークン計算は重いためキャッシュしているが、テキスト変更時のみ再解析を行うべき。
        HighlightBrush.Freeze();
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        if (_rules.Count == 0 || CurrentContext == null || CurrentContext.Document == null) return;

        // ここでは解析を行わず、キャッシュされたトークンを直接使用する
        
        int lineStartOffset = line.Offset;
        int lineEndOffset = line.EndOffset;

        foreach (var token in _cachedTokens)
        {
            // プロパティ名のみ対象とする
            if (!token.IsPropertyName) continue;

            // このトークンのパスがいずれかのルールに一致するか確認
            bool matches = false;
            foreach (var rule in _rules)
            {
                if (string.IsNullOrEmpty(rule.Query)) continue;

                if (rule.Query.StartsWith("$"))
                {
                    // 完全一致
                    if (rule.Query == token.Path)
                    {
                        matches = true;
                        break;
                    }
                }
                else
                {
                    // 単純なプロパティ名の一致
                    if (token.Path.EndsWith($".{rule.Query}") || token.Path == $"$.{rule.Query}")
                    {
                        matches = true;
                        break;
                    }
                }
            }

            if (matches)
            {
                // Check if the token intersects with current line
                int tokenStart = token.StartOffset;
                int tokenEnd = token.StartOffset + token.Length;

                if (tokenStart < lineEndOffset && tokenEnd > lineStartOffset)
                {
                    // Calculate intersection to colorize
                    int start = Math.Max(lineStartOffset, tokenStart);
                    int end = Math.Min(lineEndOffset, tokenEnd);
                    
                    if (end > start)
                    {
                        ChangeLinePart(
                            start,
                            end,
                            (VisualLineElement element) =>
                            {
                                element.TextRunProperties.SetBackgroundBrush(HighlightBrush);
                            });
                    }
                }
            }
        }
    }

    public void UpdateTokens(List<JsonPathHelper.JsonTokenInfo> tokens)
    {
        _cachedTokens = tokens;
    }
}
