using ICSharpCode.AvalonEdit.Rendering;
using ICSharpCode.AvalonEdit.Document;
using System.Windows.Media;
using System.Collections.ObjectModel;
using JsonEditor.Models;

namespace JsonEditor.Helpers;

/// <summary>
/// 置換ルールに基づいてJSONエディタ内のプロパティ名をハイライトするクラスです。
///
/// 旧実装は ColorizeLine（表示行ごとに毎フレーム呼ばれる）の中で
/// 全トークンを走査し、さらにトークンごとに文字列補間 <c>$".{rule.Query}"</c> を
/// 生成してマッチ判定していたため、O(表示行数 × トークン数) の文字列処理が
/// スクロール・再描画のたびに走っていました（10万トークンで1フレーム数百万回）。
///
/// 現在は「マッチ判定」と「描画」を分離しています。
///   - マッチ判定はトークン更新時／ルール変更時に一度だけ実行し、
///     ハイライト対象のオフセット区間を昇順配列にキャッシュする（RebuildMatches）
///   - ColorizeLine は二分探索で該当行に交差する区間だけを取り出す
/// これにより描画は O(その行の該当区間数 + log トークン数) になります。
/// </summary>
public class ReplacementRuleHighlightingTransformer : DocumentColorizingTransformer
{
    private readonly ObservableCollection<ReplacementRule> _rules;

    private List<JsonPathHelper.JsonTokenInfo> _tokens = new();

    /// <summary>
    /// ハイライト対象の文字オフセット区間（StartOffset昇順）。
    /// トークン更新時とルール変更時にのみ再構築されます。
    /// </summary>
    private (int Start, int End)[] _matched = [];

    // ハイライト用のブラシ（やや透明な薄黄色）
    // あまり主張しすぎないが見やすい色を使用。
    private static readonly SolidColorBrush HighlightBrush = CreateHighlightBrush();

    private static SolidColorBrush CreateHighlightBrush()
    {
        var brush = new SolidColorBrush(Color.FromArgb(100, 255, 235, 59)); // Material Yellow 500 相当
        brush.Freeze();
        return brush;
    }

    public ReplacementRuleHighlightingTransformer(ObservableCollection<ReplacementRule> rules)
    {
        _rules = rules;
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        if (_matched.Length == 0) return;

        int lineStartOffset = line.Offset;
        int lineEndOffset = line.EndOffset;

        // この行と交差し得る最初の区間を二分探索で求める
        int index = FindFirstCandidate(lineStartOffset);

        for (int i = index; i < _matched.Length; i++)
        {
            var (tokenStart, tokenEnd) = _matched[i];

            // 区間はStart昇順のため、行末を越えたら以降は交差しない
            if (tokenStart >= lineEndOffset) break;
            if (tokenEnd <= lineStartOffset) continue;

            int start = Math.Max(lineStartOffset, tokenStart);
            int end = Math.Min(lineEndOffset, tokenEnd);

            if (end > start)
            {
                ChangeLinePart(start, end, static element =>
                {
                    element.TextRunProperties.SetBackgroundBrush(HighlightBrush);
                });
            }
        }
    }

    /// <summary>
    /// Start が lineStartOffset 以上になる最初の位置を二分探索し、
    /// 直前の区間（行にまたがっている可能性がある）から開始できるよう1つ手前を返します。
    /// </summary>
    private int FindFirstCandidate(int lineStartOffset)
    {
        int lo = 0;
        int hi = _matched.Length;

        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_matched[mid].Start < lineStartOffset) lo = mid + 1;
            else hi = mid;
        }

        // 1つ手前の区間が行頭をまたいでいる可能性があるため含める
        return lo > 0 ? lo - 1 : 0;
    }

    /// <summary>
    /// トークン一覧を差し替え、マッチ結果を再構築します。
    /// </summary>
    public void UpdateTokens(List<JsonPathHelper.JsonTokenInfo> tokens)
    {
        _tokens = tokens;
        RebuildMatches();
    }

    /// <summary>
    /// 置換ルールが変更されたときに呼び出し、マッチ結果を再構築します。
    /// トークン自体はテキストに依存するため再解析は不要です。
    /// </summary>
    public void InvalidateRules()
    {
        RebuildMatches();
    }

    /// <summary>
    /// 現在のルールとトークンから、ハイライト対象のオフセット区間を組み立てます。
    /// ここでのコストは O(トークン数 × ルール数) ですが、
    /// 描画のたびではなくトークン／ルール変更のたびにしか発生しません。
    /// </summary>
    private void RebuildMatches()
    {
        var tokens = _tokens;

        if (tokens.Count == 0 || _rules.Count == 0)
        {
            _matched = [];
            return;
        }

        // ルールを2種類に前処理する。
        //   exactPaths : "$" 始まりのフルパス指定（完全一致）
        //   nameSuffix : プロパティ名のみの指定（".name" で終わるパスに一致）
        // ".name" 文字列はここで一度だけ生成し、トークンごとの文字列補間を排除する。
        HashSet<string>? exactPaths = null;
        List<string>? nameSuffixes = null;

        foreach (var rule in _rules)
        {
            // 無効化された行は置換もされないため、ハイライトも出さない
            if (!rule.IsEnabled) continue;

            var query = rule.Query;
            if (string.IsNullOrEmpty(query)) continue;

            if (query[0] == '$')
            {
                (exactPaths ??= new HashSet<string>(StringComparer.Ordinal)).Add(query);
            }
            else
            {
                (nameSuffixes ??= new List<string>()).Add("." + query);
            }
        }

        if (exactPaths == null && nameSuffixes == null)
        {
            _matched = [];
            return;
        }

        var matches = new List<(int Start, int End)>();

        foreach (var token in tokens)
        {
            if (!token.IsPropertyName) continue;

            var path = token.Path;
            bool isMatch = exactPaths != null && exactPaths.Contains(path);

            if (!isMatch && nameSuffixes != null)
            {
                foreach (var suffix in nameSuffixes)
                {
                    if (path.EndsWith(suffix, StringComparison.Ordinal))
                    {
                        isMatch = true;
                        break;
                    }
                }
            }

            if (isMatch)
            {
                matches.Add((token.StartOffset, token.StartOffset + token.Length));
            }
        }

        var array = matches.ToArray();

        // トークンは解析順（オフセット昇順）で来るため通常ソート不要だが、
        // 二分探索の前提を壊さないよう念のため検証し、崩れている場合のみ整列する。
        if (!IsSortedByStart(array))
        {
            Array.Sort(array, static (x, y) => x.Start.CompareTo(y.Start));
        }

        _matched = array;
    }

    private static bool IsSortedByStart((int Start, int End)[] items)
    {
        for (int i = 1; i < items.Length; i++)
        {
            if (items[i - 1].Start > items[i].Start) return false;
        }
        return true;
    }
}
