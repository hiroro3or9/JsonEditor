using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JsonEditor.Helpers;
using JsonEditor.Models;

namespace JsonEditor.ViewModels;

/// <summary>
/// 置換ルール欄の入力補助に関する機能です。
///
/// 「対象キーの書き方」「置換値がJSONであること」は初見では分かりにくいため、
/// 候補からの追加と、カーソル位置のパス挿入で入力そのものを肩代わりします。
/// 候補は、JSONが入力されていればそのキーから作ります
/// （固定の例だと存在しないキーを指定してしまい、一致なしになりがちなため）。
/// </summary>
public partial class MainViewModel
{
    /// <summary>
    /// 候補（よく使う例）を表示するかどうかです。
    /// まだ1件も対象キーが入力されていないときだけ出します。
    /// </summary>
    [ObservableProperty]
    private bool showRuleSamples = true;

    /// <summary>
    /// 画面に出しているキー候補です（すでにルールに書かれたキーは除外済み）。
    /// 空の場合は固定の例を表示します。
    /// </summary>
    public ObservableCollection<RuleSample> RuleSamples { get; } = new();

    /// <summary>
    /// 直近のJSONから抽出した候補の全件です。
    /// 表示分（<see cref="RuleSamples"/>）は、ここから使用済みのキーを除いて作ります。
    /// </summary>
    private List<RuleSample> _keyCandidates = new();

    /// <summary>
    /// 一度に並べる候補の上限です。多すぎると行が埋まってしまうため絞ります。
    /// </summary>
    private const int MaxVisibleSamples = 8;

    /// <summary>
    /// 候補からルールを追加します。
    /// </summary>
    /// <param name="parameter">
    /// <see cref="RuleSample"/>（JSONから抽出した候補）か、
    /// "対象キー|置換値" 形式の文字列（XAMLに直接書いた固定の例）を受け取ります。
    /// </param>
    [RelayCommand]
    private void AddSampleRule(object? parameter)
    {
        string query;
        string value;

        switch (parameter)
        {
            case RuleSample sample:
                query = sample.Query;
                value = sample.Value;
                break;

            case string spec when !string.IsNullOrWhiteSpace(spec):
                var parts = spec.Split('|', 2);
                query = parts[0];
                value = parts.Length > 1 ? parts[1] : "\"***\"";
                break;

            default:
                return;
        }

        // 空いている行があればそこへ入れる（行が無駄に増えないように）
        var target = ReplacementRules.FirstOrDefault(r => string.IsNullOrWhiteSpace(r.Query));
        if (target == null)
        {
            target = new ReplacementRule();
            ReplacementRules.Add(target);
        }

        target.IsEnabled = true;
        target.Query = query;
        target.ReplacementValue = value;

        // 続けて入力できるよう、常に空行を1つ残す
        if (!ReplacementRules.Any(r => string.IsNullOrWhiteSpace(r.Query)))
        {
            ReplacementRules.Add(new ReplacementRule());
        }
    }

    /// <summary>
    /// エディタのカーソル位置のJSONパスを、指定行の対象キーへ入れます。
    /// </summary>
    [RelayCommand]
    private void UseCurrentPath(ReplacementRule? rule)
    {
        if (rule == null) return;

        if (string.IsNullOrEmpty(CurrentJsonPath) || CurrentJsonPath == "$")
        {
            ShowToast("エディタで対象のキーをクリックしてから押してください");
            return;
        }

        rule.Query = CurrentJsonPath;
        rule.IsEnabled = true;

        ShowToast($"{CurrentJsonPath} を対象にしました");
    }

    /// <summary>
    /// 抽出した候補を保持し、表示分を作り直します（UIスレッドから呼びます）。
    /// </summary>
    private void SetKeyCandidates(List<RuleSample>? candidates)
    {
        _keyCandidates = candidates ?? new List<RuleSample>();
        RebuildRuleSamples();
    }

    /// <summary>
    /// 候補からルールに書き済みのキーを除いて、表示用の一覧を作り直します。
    /// 追加した候補がその場で消えるので、どれをまだ使っていないかが分かります。
    /// </summary>
    private void RebuildRuleSamples()
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in ReplacementRules)
        {
            if (!string.IsNullOrWhiteSpace(rule.Query)) used.Add(rule.Query);
        }

        RuleSamples.Clear();

        foreach (var candidate in _keyCandidates)
        {
            if (RuleSamples.Count >= MaxVisibleSamples) break;
            if (used.Contains(candidate.Query)) continue;

            RuleSamples.Add(candidate);
        }
    }
}
