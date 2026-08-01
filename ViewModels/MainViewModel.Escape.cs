using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JsonEditor.Helpers;

namespace JsonEditor.ViewModels;

/// <summary>
/// エスケープされたJSON文字列の展開に関する機能です。
///
/// ログやDBから取り出したJSONは <c>"{\"id\":1}"</c> のようにエスケープされていることが多く、
/// 手作業で戻すのは手間がかかるうえミスも起きやすいため、
/// 「検出して1クリックで展開する」導線を用意しています。
/// </summary>
public partial class MainViewModel
{
    /// <summary>
    /// 検出したエスケープの種類です。
    /// </summary>
    public enum EscapeKind
    {
        /// <summary>検出なし。</summary>
        None,

        /// <summary>入力全体がエスケープされたJSON文字列。</summary>
        Whole,

        /// <summary>有効なJSONだが、値の中にJSON文字列が埋め込まれている。</summary>
        Nested
    }

    /// <summary>
    /// 検出バナーに表示するメッセージです。空文字なら非表示です。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEscapeSuggestion))]
    private string escapeSuggestionMessage = string.Empty;

    /// <summary>
    /// 検出バナーの表示可否です。
    /// </summary>
    public bool HasEscapeSuggestion => !string.IsNullOrEmpty(EscapeSuggestionMessage);

    /// <summary>
    /// 展開処理の実行中かどうか（ボタンの二重押し防止）。
    /// </summary>
    [ObservableProperty]
    private bool isExpanding;

    /// <summary>
    /// 現在検出中のエスケープ種別です。
    /// </summary>
    private EscapeKind _escapeKind = EscapeKind.None;

    /// <summary>
    /// 「閉じる」されたテキストの識別子（長さとハッシュ）です。
    /// 同じ内容に対してバナーを再表示しないために保持します。
    /// テキスト自体を持つと大きなJSONで二重にメモリを使うため、指紋だけを持ちます。
    /// </summary>
    private (int Length, int Hash)? _dismissedFingerprint;

    /// <summary>
    /// 入力テキストからエスケープの種別を判定します（バックグラウンドスレッドから呼ばれます）。
    /// 文字列走査だけで判断できる軽量な判定に留め、実際の展開は実行時まで遅延します。
    /// </summary>
    private static EscapeKind DetectEscapeKind(string json, bool isValidJson)
    {
        if (isValidJson)
        {
            // ルート自体が文字列（例: "{\"id\":1}" ）ならJSONとしては有効だが、
            // 実質は「全体がエスケープされたJSON」なのでWholeとして扱う。
            // 多重エスケープでも拾えるよう、この場合だけ判定を緩める。
            var trimmed = json.AsSpan().TrimStart();
            if (trimmed.Length > 0 && trimmed[0] == '"')
            {
                return JsonEscapeHelper.LooksEscapedInString(json) ? EscapeKind.Whole : EscapeKind.None;
            }

            return JsonEscapeHelper.LooksEscapedNested(json) ? EscapeKind.Nested : EscapeKind.None;
        }

        return JsonEscapeHelper.LooksEscapedWhole(json) ? EscapeKind.Whole : EscapeKind.None;
    }

    /// <summary>
    /// 検出結果をバナーへ反映します（UIスレッドから呼ばれます）。
    /// </summary>
    private void ApplyEscapeDetection(string json, EscapeKind kind)
    {
        if (kind == EscapeKind.None)
        {
            _escapeKind = EscapeKind.None;
            EscapeSuggestionMessage = string.Empty;
            return;
        }

        // 同じ内容で一度閉じられているなら蒸し返さない
        if (_dismissedFingerprint is { } fp && fp.Length == json.Length && fp.Hash == json.GetHashCode())
        {
            _escapeKind = EscapeKind.None;
            EscapeSuggestionMessage = string.Empty;
            return;
        }

        _escapeKind = kind;
        EscapeSuggestionMessage = kind == EscapeKind.Whole
            ? "エスケープされた JSON 文字列のようです"
            : "値の中に JSON 文字列が埋め込まれています";
    }

    /// <summary>
    /// 検出バナーの「展開」を実行します。
    /// </summary>
    [RelayCommand]
    private Task ApplyEscapeExpansion() => ExpandAsync(_escapeKind);

    /// <summary>
    /// メニューからの明示実行です。種別が未検出でも、全体→入れ子の順に試します。
    /// </summary>
    [RelayCommand]
    private Task UnescapeInput() => ExpandAsync(_escapeKind == EscapeKind.None ? (EscapeKind?)null : _escapeKind);

    /// <summary>
    /// 検出バナーを閉じます。同じ内容では再表示しません。
    /// </summary>
    [RelayCommand]
    private void DismissEscapeSuggestion()
    {
        var json = InputJson;
        _dismissedFingerprint = (json.Length, json.GetHashCode());
        _escapeKind = EscapeKind.None;
        EscapeSuggestionMessage = string.Empty;
    }

    /// <summary>
    /// エスケープの展開を実行し、結果を入力エディタへ反映します。
    /// エディタのUndo（Ctrl+Z）で元に戻せるよう、テキストの差し替えとして適用します。
    /// </summary>
    /// <param name="kind">試す種別。nullなら全体→入れ子の順に試します。</param>
    private async Task ExpandAsync(EscapeKind? kind)
    {
        if (IsExpanding) return;

        var json = InputJson;
        if (string.IsNullOrWhiteSpace(json))
        {
            ShowToast("展開できる JSON がありません");
            return;
        }

        IsExpanding = true;
        try
        {
            var (text, count) = await Task.Run(() =>
            {
                // 全体展開（入力そのものがエスケープされた文字列）
                if (kind is null or EscapeKind.Whole)
                {
                    if (JsonEscapeHelper.TryUnescapeWhole(json, out var whole))
                    {
                        return (Text: whole, Count: -1);
                    }
                }

                // 入れ子展開（有効なJSONの値がJSON文字列）
                if (kind is null or EscapeKind.Nested)
                {
                    var expanded = JsonEscapeHelper.TryExpandNested(json, out var nested);
                    if (expanded > 0)
                    {
                        return (Text: nested, Count: expanded);
                    }
                }

                return (Text: string.Empty, Count: 0);
            });

            if (string.IsNullOrEmpty(text))
            {
                ShowToast("展開できる JSON 文字列は見つかりませんでした");
                return;
            }

            EscapeSuggestionMessage = string.Empty;
            _escapeKind = EscapeKind.None;
            _dismissedFingerprint = null;

            // 一括投入なので構文エラーは即時表示してよい
            _isErrorDisplayArmed = true;
            InputJson = text;

            ShowToast(count > 0
                ? $"入れ子の JSON を {count} 箇所展開しました"
                : "エスケープを展開しました");
        }
        finally
        {
            IsExpanding = false;
        }
    }

    /// <summary>
    /// 現在のJSONを、コードへ貼り付けられる文字列リテラルとしてコピーします。
    /// （テストコードやログ再現用のデータを作るときに使います）
    /// </summary>
    [RelayCommand]
    private void CopyAsEscaped()
    {
        var source = !string.IsNullOrEmpty(MinifiedJson) ? MinifiedJson
            : !string.IsNullOrEmpty(FormattedJson) ? FormattedJson
            : InputJson;

        if (string.IsNullOrWhiteSpace(source))
        {
            ShowToast("コピーする JSON がありません");
            return;
        }

        var literal = JsonEscapeHelper.EscapeAsStringLiteral(source, includeQuotes: true);
        System.Windows.Clipboard.SetText(literal);
        ShowToast("エスケープした文字列をコピーしました");
    }
}
