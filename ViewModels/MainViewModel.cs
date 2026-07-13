using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Text.Json;
using JsonEditor.Models;
using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using System.Threading.Tasks;
using JsonEditor.Services;

namespace JsonEditor.ViewModels;

/// <summary>
/// アプリケーションのメイン画面用ViewModelです。
/// JSONの入力、整形、最小化、置換ルールの管理を行います。
/// </summary>
public partial class MainViewModel : ObservableObject
{
    /// <summary>
    /// 入力された生のJSON文字列です。
    /// </summary>
    [ObservableProperty]
    private string inputJson = string.Empty;

    /// <summary>
    /// 整形（Pretty Print）されたJSON文字列です。
    /// </summary>
    [ObservableProperty]
    private string formattedJson = string.Empty;

    /// <summary>
    /// 最小化（Minify）され、置換ルールが適用されたJSON文字列です。
    /// </summary>
    [ObservableProperty]
    private string minifiedJson = string.Empty;

    /// <summary>
    /// 最前面表示を行うかどうかを示します。
    /// </summary>
    [ObservableProperty]
    private bool isTopmost;

    /// <summary>
    /// JSON解析エラー等のメッセージです。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string errorMessage = string.Empty;

    /// <summary>
    /// 現在のカーソル位置に対応するJSONパスです。
    /// </summary>
    [ObservableProperty]
    private string currentJsonPath = "$";

    /// <summary>
    /// フォーカス中エディタのカーソル位置（行/列）です。
    /// </summary>
    [ObservableProperty]
    private string caretStatus = "Ln 1, Col 1";

    /// <summary>
    /// 入力JSONの統計情報（文字数・行数）です。
    /// </summary>
    [ObservableProperty]
    private string documentStats = string.Empty;

    /// <summary>
    /// MinifiedのUTF-8バイトサイズです。
    /// </summary>
    [ObservableProperty]
    private string minifiedSize = string.Empty;

    /// <summary>
    /// パース状態("Empty" / "Valid" / "Invalid")です。
    /// </summary>
    [ObservableProperty]
    private string parseStatus = "Empty";

    /// <summary>
    /// トースト通知のメッセージです。
    /// </summary>
    [ObservableProperty]
    private string toastMessage = string.Empty;

    [ObservableProperty]
    private bool isToastVisible;

    [ObservableProperty]
    private bool isSaveOverlayVisible;

    [ObservableProperty]
    private bool isOverwriteConfirmationVisible;

    [ObservableProperty]
    private string newSaveName = string.Empty;

    [ObservableProperty]
    private string existingJsonContent = string.Empty;
    
    public ObservableCollection<SavedJson> SavedItems { get; } = new();

    /// <summary>
    /// エラーが発生しているかどうかを示します。
    /// </summary>
    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    /// <summary>
    /// 適用する置換ルールのコレクションです。
    /// </summary>
    public ObservableCollection<ReplacementRule> ReplacementRules { get; } = new();

    private CancellationTokenSource? _formatCts;
    private CancellationTokenSource? _minifyCts;
    private CancellationTokenSource? _toastCts;
    private readonly JsonStorageService _storageService;

    // オプションを再利用（パフォーマンス向上のため）
    private static readonly JsonSerializerOptions _formatOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    private static readonly JsonSerializerOptions _minifyOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    public MainViewModel()
    {
        _storageService = new JsonStorageService();
        ReplacementRules.CollectionChanged += ReplacementRules_CollectionChanged;
        AddRule();
        LoadSavedItems();
    }

    private async void LoadSavedItems()
    {
        var items = await _storageService.LoadAsync();
        SavedItems.Clear();
        foreach (var item in items)
        {
            SavedItems.Add(item);
        }
    }

    private void ReplacementRules_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
        {
            foreach (System.ComponentModel.INotifyPropertyChanged item in e.OldItems)
            {
                item.PropertyChanged -= ReplacementRule_PropertyChanged;
            }
        }

        if (e.NewItems != null)
        {
            foreach (System.ComponentModel.INotifyPropertyChanged item in e.NewItems)
            {
                item.PropertyChanged += ReplacementRule_PropertyChanged;
            }
        }

        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            foreach (var item in ReplacementRules)
            {
                item.PropertyChanged += ReplacementRule_PropertyChanged;
            }
        }
        
        TriggerMinifyUpdate();
    }

    private void ReplacementRule_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        TriggerMinifyUpdate();
    }

    [RelayCommand]
    private void AddRule()
    {
        ReplacementRules.Add(new ReplacementRule { Query = "", ReplacementValue = "" });
    }

    [RelayCommand]
    private void RemoveRule(ReplacementRule rule)
    {
        if (ReplacementRules.Contains(rule))
        {
            ReplacementRules.Remove(rule);
        }
    }


    [RelayCommand]
    private void PasteToInput()
    {
        if (System.Windows.Clipboard.ContainsText())
        {
            InputJson = System.Windows.Clipboard.GetText();
        }
    }

    [RelayCommand]
    private void ClearInput()
    {
        InputJson = string.Empty;
        FormattedJson = string.Empty;
        MinifiedJson = string.Empty;
        ErrorMessage = string.Empty;
    }

    [RelayCommand]
    private void CopyMinified()
    {
        if (!string.IsNullOrEmpty(MinifiedJson))
        {
            System.Windows.Clipboard.SetText(MinifiedJson);
            ShowToast("Minified JSON copied to clipboard");
        }
    }

    /// <summary>
    /// トースト通知を表示し、一定時間後に自動で閉じます。
    /// </summary>
    private async void ShowToast(string message)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();
        var token = _toastCts.Token;

        ToastMessage = message;
        IsToastVisible = true;

        try
        {
            await Task.Delay(1800, token);
            IsToastVisible = false;
        }
        catch (TaskCanceledException)
        {
            // 次のトーストに置き換えられた
        }
    }

    [RelayCommand]
    private void ShowSaveOverlay()
    {
        NewSaveName = $"Record_{DateTime.Now:yyyyMMdd_HHmmss}";
        IsSaveOverlayVisible = true;
    }

    [RelayCommand]
    private void CancelSave()
    {
        IsSaveOverlayVisible = false;
    }

    [RelayCommand]
    private async Task ConfirmSave()
    {
        if (string.IsNullOrWhiteSpace(NewSaveName)) return;

        // Check for existing item
        var existing = SavedItems.FirstOrDefault(x => x.Name.Equals(NewSaveName, StringComparison.OrdinalIgnoreCase));
        
        if (existing != null)
        {
            ExistingJsonContent = existing.Content;
            IsOverwriteConfirmationVisible = true;
            return;
        }

        // New Item Save
        await PerformSave(new SavedJson { Name = NewSaveName, CreatedAt = DateTime.Now });
    }

    [RelayCommand]
    private async Task ExecuteOverwrite()
    {
        var existing = SavedItems.FirstOrDefault(x => x.Name.Equals(NewSaveName, StringComparison.OrdinalIgnoreCase));
        var item = existing ?? new SavedJson { Name = NewSaveName, CreatedAt = DateTime.Now };
        
        await PerformSave(item);
    }

    [RelayCommand]
    private void CancelOverwrite()
    {
        IsOverwriteConfirmationVisible = false;
    }

    private async Task PerformSave(SavedJson item)
    {
        item.Content = InputJson;
        await _storageService.SaveAsync(item);
        
        // Reload to ensure we have correct file path/ID and list state
        LoadSavedItems();
        
        IsSaveOverlayVisible = false;
        IsOverwriteConfirmationVisible = false;

        ShowToast($"Saved \"{item.Name}\"");
    }

    [RelayCommand]
    private void LoadJson(SavedJson item)
    {
        if (item != null)
        {
            InputJson = item.Content;
        }
    }

    [RelayCommand]
    private async Task DeleteSavedJson(SavedJson item)
    {
        if (SavedItems.Contains(item))
        {
            await _storageService.DeleteAsync(item);
            SavedItems.Remove(item);
        }
    }

    [RelayCommand]
    private void CopyPath()
    {
        if (CurrentJsonPath != "$")
        {
            System.Windows.Clipboard.SetText(CurrentJsonPath);
            ShowToast("Path copied to clipboard");
        }
    }

    [RelayCommand]
    private void DismissError()
    {
        ErrorMessage = string.Empty;
    }

    partial void OnInputJsonChanged(string value)
    {
        ErrorMessage = string.Empty;
        TriggerFormatUpdate(value);
    }

    partial void OnFormattedJsonChanged(string value)
    {
        ErrorMessage = string.Empty;
        TriggerMinifyUpdate();
    }

    private async void TriggerFormatUpdate(string json)
    {
        _formatCts?.Cancel();
        _formatCts = new CancellationTokenSource();
        var token = _formatCts.Token;

        try
        {
            // デバウンス（入力完了を少し待つ）
            await Task.Delay(300, token);

            if (token.IsCancellationRequested) return;

            if (string.IsNullOrWhiteSpace(json))
            {
                FormattedJson = string.Empty;
                ErrorMessage = string.Empty;
                ParseStatus = "Empty";
                DocumentStats = string.Empty;
                return;
            }

            // 重い解析処理をバックグラウンド実行
            var result = await Task.Run(() =>
            {
                // 統計情報もバックグラウンドで計算（UIスレッドでのO(n)走査を避ける）
                int lineCount = 1;
                foreach (var c in json)
                {
                    if (c == '\n') lineCount++;
                }
                var stats = $"{json.Length:N0} chars, {lineCount:N0} lines";

                try
                {
                    using var doc = JsonDocument.Parse(json);
                    var formatted = JsonSerializer.Serialize(doc.RootElement, _formatOptions);
                    return (Formatted: formatted, Error: string.Empty, Stats: stats);
                }
                catch (JsonException ex)
                {
                    return (Formatted: (string?)null, Error: $"Error: {ex.Message}", Stats: stats);
                }
            }, token);

            if (token.IsCancellationRequested) return;

            DocumentStats = result.Stats;

            if (result.Error != string.Empty)
            {
                ErrorMessage = result.Error;
                ParseStatus = "Invalid";
                // エラー時は古いFormattedJsonを保持する仕様とする（点滅防止）
            }
            else if (result.Formatted != null)
            {
                FormattedJson = result.Formatted;
                ErrorMessage = string.Empty; // 成功時はエラークリア
                ParseStatus = "Valid";
            }
        }
        catch (TaskCanceledException)
        {
            // キャンセル時は何もしない
        }
    }

    private async void TriggerMinifyUpdate()
    {
        _minifyCts?.Cancel();
        _minifyCts = new CancellationTokenSource();
        var token = _minifyCts.Token;
        var json = FormattedJson;
        // ルールのスナップショットを作成し、別スレッドでの処理中のコレクション変更による競合を回避
        var rulesSnapshot = ReplacementRules.ToList();

        try
        {
            // 連鎖更新のため、わずかに短いデバウンス時間を設定
            await Task.Delay(200, token);

            if (token.IsCancellationRequested) return;

            if (string.IsNullOrWhiteSpace(json))
            {
                MinifiedJson = string.Empty;
                MinifiedSize = string.Empty;
                return;
            }

            var result = await Task.Run(() =>
            {
                try
                {
                    var node = JsonNode.Parse(json);
                    if (node != null && rulesSnapshot.Count > 0)
                    {
                        // スレッドセーフなスナップショット（List）を適用
                        Helpers.JsonReplacer.ApplyReplacements(node, rulesSnapshot);
                    }

                    var minified = node?.ToJsonString(_minifyOptions) ?? string.Empty;
                    var bytes = System.Text.Encoding.UTF8.GetByteCount(minified);
                    return (Minified: minified, Error: string.Empty, Size: FormatByteSize(bytes));
                }
                catch (JsonException ex)
                {
                    return (Minified: (string?)null, Error: $"Error: {ex.Message}", Size: string.Empty);
                }
            }, token);

            if (token.IsCancellationRequested) return;

            if (result.Error != string.Empty)
            {
                ErrorMessage = result.Error;
            }
            else if (result.Minified != null)
            {
                MinifiedJson = result.Minified;
                MinifiedSize = result.Size;
            }
        }
        catch (TaskCanceledException)
        {
            // キャンセル時は何もしない
        }
    }

    private static string FormatByteSize(int bytes)
    {
        if (bytes < 1024) return $"{bytes:N0} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:N1} KB";
        return $"{bytes / (1024.0 * 1024.0):N2} MB";
    }
}

