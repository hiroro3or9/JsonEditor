using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JsonEditor.Models;
using JsonEditor.Services;

namespace JsonEditor.ViewModels;

/// <summary>
/// 置換ルールのプリセット（名前を付けたルールの組）に関する機能です。
///
/// マスキングや環境ごとの差し替えなど、同じルールを何度も打ち直す作業を無くすため、
/// ルールの組を保存して切り替えられるようにしています。
/// </summary>
public partial class MainViewModel
{
    private readonly RulePresetService _presetService = new();

    /// <summary>
    /// プリセットの適用中かどうか。適用中の変更で「未保存」判定を立てないためのフラグです。
    /// </summary>
    private bool _isApplyingPreset;

    /// <summary>
    /// 保存済みプリセットの一覧です。
    /// </summary>
    public ObservableCollection<RulePreset> RulePresets { get; } = new();

    /// <summary>
    /// 選択中のプリセットです。変更するとルール一覧が置き換わります。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PresetStatus))]
    [NotifyCanExecuteChangedFor(nameof(UpdatePresetCommand))]
    private RulePreset? selectedPreset;

    /// <summary>
    /// 選択中プリセットから内容が変更されているかどうかです。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PresetStatus))]
    [NotifyCanExecuteChangedFor(nameof(UpdatePresetCommand))]
    private bool isPresetDirty;

    /// <summary>
    /// プリセット名の入力欄を表示中かどうかです。
    /// </summary>
    [ObservableProperty]
    private bool isPresetSaveVisible;

    /// <summary>
    /// 新規保存するプリセット名です。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPresetNameDuplicate))]
    private string newPresetName = string.Empty;

    /// <summary>
    /// 入力中の名前が既存プリセットと重複しているかどうかです（上書き警告用）。
    /// </summary>
    public bool IsPresetNameDuplicate =>
        !string.IsNullOrWhiteSpace(NewPresetName) &&
        RulePresets.Any(p => p.Name.Equals(NewPresetName.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// ルール欄のヘッダーに出す状態表示です。
    /// </summary>
    public string PresetStatus
    {
        get
        {
            if (SelectedPreset == null) return string.Empty;
            return IsPresetDirty ? $"{SelectedPreset.Name} ・未保存の変更" : SelectedPreset.Name;
        }
    }

    /// <summary>
    /// 起動時にプリセットを読み込みます。
    /// </summary>
    private async Task LoadPresetsAsync()
    {
        var presets = await _presetService.LoadAsync();

        RulePresets.Clear();
        foreach (var preset in presets)
        {
            RulePresets.Add(preset);
        }

        OnPropertyChanged(nameof(IsPresetNameDuplicate));
    }

    /// <summary>
    /// ルールが編集されたことを記録します（プリセット適用中は無視）。
    /// </summary>
    private void MarkRulesDirty()
    {
        if (_isApplyingPreset) return;
        if (SelectedPreset == null) return;

        IsPresetDirty = true;
    }

    /// <summary>
    /// 選択されたプリセットの内容をルール一覧へ反映します。
    /// </summary>
    partial void OnSelectedPresetChanged(RulePreset? value)
    {
        if (_isApplyingPreset) return;

        _isApplyingPreset = true;
        try
        {
            ReplacementRules.Clear();

            if (value != null)
            {
                foreach (var rule in value.Rules)
                {
                    ReplacementRules.Add(new ReplacementRule
                    {
                        Query = rule.Query,
                        ReplacementValue = rule.ReplacementValue,
                        IsEnabled = rule.IsEnabled
                    });
                }
            }

            // 常に1行は空欄を残し、続けて入力できる状態にする
            if (ReplacementRules.Count == 0)
            {
                ReplacementRules.Add(new ReplacementRule());
            }
        }
        finally
        {
            _isApplyingPreset = false;
        }

        IsPresetDirty = false;

        // 適用中は抑止していたため、ここで一度だけ再計算する
        TriggerMinifyUpdate();

        if (value != null)
        {
            ShowToast($"プリセット \"{value.Name}\" を適用しました");
        }
    }

    /// <summary>
    /// プリセット名の入力欄を開きます。
    /// </summary>
    [RelayCommand]
    private void ShowPresetSave()
    {
        NewPresetName = SelectedPreset?.Name ?? $"Preset {RulePresets.Count + 1}";
        IsPresetSaveVisible = true;
    }

    [RelayCommand]
    private void CancelPresetSave()
    {
        IsPresetSaveVisible = false;
        NewPresetName = string.Empty;
    }

    /// <summary>
    /// 入力された名前で現在のルールを保存します。同名があれば上書きします。
    /// </summary>
    [RelayCommand]
    private async Task ConfirmPresetSave()
    {
        var name = NewPresetName.Trim();
        if (string.IsNullOrEmpty(name)) return;

        var entries = SnapshotRules();
        if (entries.Count == 0)
        {
            ShowToast("保存できるルールがありません");
            return;
        }

        var existing = RulePresets.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var target = existing ?? new RulePreset { Name = name };

        target.Rules = entries;
        target.UpdatedAt = DateTime.Now;

        if (existing == null)
        {
            RulePresets.Insert(0, target);
        }

        await _presetService.SaveAllAsync(RulePresets);

        // 保存したプリセットを選択状態にする（再適用は不要なのでフラグで抑止）
        SetSelectedPresetSilently(target);

        IsPresetSaveVisible = false;
        NewPresetName = string.Empty;
        IsPresetDirty = false;

        ShowToast(existing == null
            ? $"プリセット \"{name}\" を保存しました"
            : $"プリセット \"{name}\" を更新しました");
    }

    /// <summary>
    /// 選択中のプリセットを現在のルールで上書き更新します。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanUpdatePreset))]
    private async Task UpdatePreset()
    {
        if (SelectedPreset is not { } preset) return;

        preset.Rules = SnapshotRules();
        preset.UpdatedAt = DateTime.Now;

        await _presetService.SaveAllAsync(RulePresets);

        IsPresetDirty = false;
        ShowToast($"プリセット \"{preset.Name}\" を更新しました");
    }

    private bool CanUpdatePreset() => SelectedPreset != null && IsPresetDirty;

    /// <summary>
    /// プリセットを削除します（編集中のルール自体は残します）。
    /// 一覧の各項目から呼ばれるため、対象を引数で受け取ります
    /// （未指定の場合は選択中のものを削除します）。
    ///
    /// 引数を <see cref="RulePreset"/> 型で受け取らないのは、ComboBoxが未選択のとき
    /// 選択中表示のDataContextに空文字が入り、型付きコマンドのCanExecute評価で
    /// ArgumentExceptionになるためです。ここで型を検査して安全に無視します。
    /// </summary>
    [RelayCommand]
    private async Task DeletePreset(object? parameter)
    {
        var target = parameter switch
        {
            RulePreset preset => preset,
            null => SelectedPreset,
            _ => null
        };

        if (target == null) return;

        RulePresets.Remove(target);
        await _presetService.SaveAllAsync(RulePresets);

        // 選択中のものを消した場合だけ選択解除する（編集中のルールは消さない）
        if (ReferenceEquals(SelectedPreset, target))
        {
            SetSelectedPresetSilently(null);
            IsPresetDirty = false;
        }

        ShowToast($"プリセット \"{target.Name}\" を削除しました");
        OnPropertyChanged(nameof(IsPresetNameDuplicate));
    }

    /// <summary>
    /// 消去できる状態かどうか。
    /// 「空行1つだけ」が初期状態なので、それ以外（入力済み、または空行が2行以上）なら押せます。
    /// </summary>
    private bool CanClearRules()
    {
        if (ReplacementRules.Count > 1) return true;

        var only = ReplacementRules.FirstOrDefault();
        return only != null
            && (!string.IsNullOrWhiteSpace(only.Query) || !string.IsNullOrWhiteSpace(only.ReplacementValue));
    }

    /// <summary>
    /// ルールをすべて消して1行だけの状態に戻します。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanClearRules))]
    private void ClearRules()
    {
        _isApplyingPreset = true;
        try
        {
            ReplacementRules.Clear();
            ReplacementRules.Add(new ReplacementRule());
        }
        finally
        {
            _isApplyingPreset = false;
        }

        SetSelectedPresetSilently(null);
        IsPresetDirty = false;
        TriggerMinifyUpdate();

        ShowToast("ルールをクリアしました");
    }

    /// <summary>
    /// ルール一覧の再適用を伴わずに選択状態だけを変更します。
    /// </summary>
    private void SetSelectedPresetSilently(RulePreset? preset)
    {
        _isApplyingPreset = true;
        try
        {
            SelectedPreset = preset;
        }
        finally
        {
            _isApplyingPreset = false;
        }
    }

    /// <summary>
    /// 現在のルールを永続化用の形へ写します（未入力の行は除外）。
    /// </summary>
    private List<RuleEntry> SnapshotRules()
    {
        return ReplacementRules
            .Where(r => !string.IsNullOrWhiteSpace(r.Query))
            .Select(r => new RuleEntry
            {
                Query = r.Query,
                ReplacementValue = r.ReplacementValue,
                IsEnabled = r.IsEnabled
            })
            .ToList();
    }
}
