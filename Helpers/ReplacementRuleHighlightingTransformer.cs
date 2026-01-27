using ICSharpCode.AvalonEdit.Rendering;
using ICSharpCode.AvalonEdit.Document;
using System.Windows.Media;
using System.Collections.ObjectModel;
using JsonEditor.Models;
using System.Windows;

namespace JsonEditor.Helpers;

public class ReplacementRuleHighlightingTransformer : DocumentColorizingTransformer
{
    private readonly ObservableCollection<ReplacementRule> _rules;
    private List<JsonPathHelper.JsonTokenInfo> _cachedTokens = new();
    private string _lastText = string.Empty;

    // Hardcoded highlight brush for now (Light Goldenrod Yellow-ish with opacity)
    // Using a solid color that stands out but isn't too aggressive.
    private static readonly SolidColorBrush HighlightBrush = new SolidColorBrush(Color.FromArgb(100, 255, 235, 59)); // Material Yellow 500 equivalent approx with transparency

    public ReplacementRuleHighlightingTransformer(ObservableCollection<ReplacementRule> rules)
    {
        _rules = rules;
        // Should subscribe to changes via the behavior or owner, but for now we rely on explicit Redraw requests triggering Colorize.
        // However, actually calculating tokens is heavy, so we should cache if possible, 
        // OR re-parse only when text changes.
        HighlightBrush.Freeze();
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        if (_rules.Count == 0 || CurrentContext == null || CurrentContext.Document == null) return;

        var fullText = CurrentContext.Document.Text;

        // Simple caching strategy: if text hasn't changed, reuse tokens.
        // Note: usage of 'fullText' here in ColorizeLine (called per line) is potentially heavy if we do it every time.
        // Ideal: The owner of this transformer calls a helper to update tokens when text changes.
        // But to keep it self-contained:
        if (fullText != _lastText)
        {
            _cachedTokens = JsonPathHelper.ParseJsonPaths(fullText);
            _lastText = fullText;
        }

        int lineStartOffset = line.Offset;
        int lineEndOffset = line.EndOffset;

        foreach (var token in _cachedTokens)
        {
            // Only care about Property Names
            if (!token.IsPropertyName) continue;

            // Check if this token's path matches any rule
            // Logic:
            // 1. Strict Path Match (e.g. $.users[0].name)
            // 2. Simple Key Match (e.g. name) - Legacy/Convenience support
            
            bool matches = false;
            foreach (var rule in _rules)
            {
                if (string.IsNullOrEmpty(rule.Query)) continue;

                if (rule.Query.StartsWith("$"))
                {
                    // Strict match
                    if (rule.Query == token.Path)
                    {
                        matches = true;
                        break;
                    }
                }
                else
                {
                    // Simple property name match (matches the last segment)
                    // token.Path is like $.users[0].name
                    // We check if it ends with ".{query}" or is "$.{query}"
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
                                // This method effectively changes the text properties for the element
                                element.TextRunProperties.SetBackgroundBrush(HighlightBrush);
                                // Optionally also change foreground?
                                // element.TextRunProperties.SetForegroundBrush(Brushes.Black);
                            });
                    }
                }
            }
        }
    }

    public void InvalidateCache()
    {
        _lastText = string.Empty; // Force re-parse next time
    }
}
