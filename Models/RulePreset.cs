using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;

namespace JsonEditor.Models;

/// <summary>
/// 置換ルールの保存単位（プリセット）です。
/// マスキングや環境差し替えなど、繰り返し使うルールの組を名前を付けて保管します。
/// </summary>
public partial class RulePreset : ObservableObject
{
    /// <summary>
    /// プリセット名です。一覧での識別子を兼ねます（大文字小文字を区別しない一意）。
    /// </summary>
    [ObservableProperty]
    private string name = string.Empty;

    /// <summary>
    /// 最終更新日時です。一覧の並び順に使用します。
    /// </summary>
    [ObservableProperty]
    private System.DateTime updatedAt;

    /// <summary>
    /// 保存されたルールの内容です。
    /// UI用の <see cref="ReplacementRule"/> ではなく永続化用のプレーンな型を持たせ、
    /// 保存フォーマットをUIの都合から切り離しています。
    /// </summary>
    public List<RuleEntry> Rules { get; set; } = new();

    /// <summary>
    /// 一覧やツールチップ表示用の要約です。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Summary => Rules.Count == 1 ? "1 rule" : $"{Rules.Count} rules";
}

/// <summary>
/// プリセットに含まれる1件の置換ルール（永続化用）です。
/// </summary>
public class RuleEntry
{
    public string Query { get; set; } = string.Empty;

    public string ReplacementValue { get; set; } = string.Empty;

    /// <summary>
    /// 有効/無効の状態です。この項目が無い古い保存データは有効として扱われます。
    /// </summary>
    public bool IsEnabled { get; set; } = true;
}
