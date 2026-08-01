using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JsonEditor.Helpers;

namespace JsonEditor.Models;

/// <summary>
/// 置換ルールの状態です。UIのバッジ表示に使います。
/// </summary>
public enum RuleStatus
{
    /// <summary>未入力、または結果がまだ確定していない。</summary>
    Idle,

    /// <summary>チェックが外されていて適用されない。</summary>
    Disabled,

    /// <summary>置換後の値が未入力。</summary>
    EmptyValue,

    /// <summary>置換後の値がJSONとして解釈できない。</summary>
    InvalidValue,

    /// <summary>対象が1件も見つからなかった。</summary>
    NoMatch,

    /// <summary>置換された。</summary>
    Matched
}

/// <summary>
/// JSON置換ルールを表すクラスです。
///
/// 「対象キー」と「置換後の値」に加えて、UIへ結果を返すための状態
/// （有効/無効、一致件数、値の妥当性）も持ちます。
/// 一致件数は置換処理の結果としてViewModelから書き戻されます。
/// </summary>
public partial class ReplacementRule : ObservableObject
{
    /// <summary>
    /// 置換対象のプロパティ名、またはJSONパス（$で始まる場合）を指定します。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status), nameof(StatusText), nameof(CanQuoteValue))]
    [NotifyPropertyChangedFor(nameof(HasValueType))]
    private string query = string.Empty;

    /// <summary>
    /// 置換後の値を指定します。有効なJSON値である必要があります。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status), nameof(StatusText), nameof(CanQuoteValue))]
    [NotifyPropertyChangedFor(nameof(ValueTypeText), nameof(HasValueType))]
    private string replacementValue = string.Empty;

    /// <summary>
    /// このルールを適用するかどうかです。外すと削除せずに一時的に無効化できます。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status), nameof(StatusText), nameof(CanQuoteValue))]
    private bool isEnabled = true;

    /// <summary>
    /// 直近の置換で一致した件数です。-1は「まだ計測していない」を意味します。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status), nameof(StatusText))]
    private int matchCount = -1;

    /// <summary>
    /// <see cref="ReplacementValue"/> がJSONとして妥当かどうかのキャッシュです。
    /// 打鍵のたびに例外を投げ直さないよう、値の変更時にだけ判定します。
    /// </summary>
    private bool _isValueValidJson;

    /// <summary>
    /// <see cref="ReplacementValue"/> のJSON上の種別です。妥当でない場合は Undefined です。
    /// </summary>
    private JsonValueKind _valueKind = JsonValueKind.Undefined;

    partial void OnReplacementValueChanged(string value)
    {
        _valueKind = DetectValueKind(value);
        _isValueValidJson = _valueKind != JsonValueKind.Undefined;
    }

    /// <summary>
    /// 置換値の種別ラベルです（例: 文字列 / 数値 / 真偽値）。
    /// 「"1" と 1 のどちらを入れたのか」がひと目で分かるようにするためのものです。
    /// </summary>
    public string ValueTypeText => _valueKind switch
    {
        JsonValueKind.String => "文字列",
        JsonValueKind.Number => "数値",
        JsonValueKind.True or JsonValueKind.False => "真偽値",
        JsonValueKind.Null => "null",
        JsonValueKind.Array => "配列",
        JsonValueKind.Object => "オブジェクト",
        _ => string.Empty
    };

    /// <summary>
    /// 種別チップを表示するかどうかです（対象キーがあり、値が妥当なときだけ出します）。
    /// </summary>
    public bool HasValueType => !string.IsNullOrWhiteSpace(Query) && _isValueValidJson;

    /// <summary>
    /// このルールの現在の状態です。
    /// </summary>
    public RuleStatus Status
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Query)) return RuleStatus.Idle;
            if (!IsEnabled) return RuleStatus.Disabled;
            if (string.IsNullOrEmpty(ReplacementValue)) return RuleStatus.EmptyValue;
            if (!_isValueValidJson) return RuleStatus.InvalidValue;
            if (MatchCount < 0) return RuleStatus.Idle;

            return MatchCount == 0 ? RuleStatus.NoMatch : RuleStatus.Matched;
        }
    }

    /// <summary>
    /// バッジに表示する短い状態テキストです。
    /// </summary>
    public string StatusText => Status switch
    {
        RuleStatus.Disabled => "無効",
        RuleStatus.EmptyValue => "値が未入力",
        RuleStatus.InvalidValue => "値がJSONではありません",
        RuleStatus.NoMatch => "一致なし",
        RuleStatus.Matched => $"{MatchCount} 件を置換",
        _ => string.Empty
    };

    /// <summary>
    /// 「文字列にする」修正を提案できる状態かどうかです。
    /// </summary>
    public bool CanQuoteValue => Status == RuleStatus.InvalidValue;

    /// <summary>
    /// よく使う値をワンクリックで入れます（メニューから呼ばれます）。
    /// </summary>
    [RelayCommand]
    private void UseValue(string? value)
    {
        ReplacementValue = value ?? string.Empty;
    }

    /// <summary>
    /// 入力された値をJSON文字列（"..." で囲んだ形）に直します。
    /// 「***」のように囲み忘れて無効になっている状態を1クリックで救済します。
    /// </summary>
    [RelayCommand]
    private void QuoteValue()
    {
        ReplacementValue = JsonEscapeHelper.EscapeAsStringLiteral(ReplacementValue, includeQuotes: true);
    }

    /// <summary>
    /// 文字列をJSON値として解釈し、その種別を返します。
    /// 解釈できない場合は <see cref="JsonValueKind.Undefined"/> を返します。
    /// </summary>
    private static JsonValueKind DetectValueKind(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return JsonValueKind.Undefined;

        try
        {
            var node = JsonNode.Parse(value);

            // null リテラルの場合 JsonNode.Parse は null を返す（例外は出ない）
            return node?.GetValueKind() ?? JsonValueKind.Null;
        }
        catch (JsonException)
        {
            return JsonValueKind.Undefined;
        }
    }
}
