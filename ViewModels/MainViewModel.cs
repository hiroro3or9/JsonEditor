using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Text.Json;
using JsonEditor.Models;
using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using System.Threading.Tasks;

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
    /// コピーボタンのテキストです。コピー完了時に一時的に変化します。
    /// </summary>
    [ObservableProperty]
    private string copyButtonText = "Copy";

    /// <summary>
    /// 現在のカーソル位置に対応するJSONパスです。
    /// </summary>
    [ObservableProperty]
    private string currentJsonPath = "$";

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
        ReplacementRules.CollectionChanged += ReplacementRules_CollectionChanged;
        AddRule();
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
    private async Task CopyMinified()
    {
        if (!string.IsNullOrEmpty(MinifiedJson))
        {
            System.Windows.Clipboard.SetText(MinifiedJson);
            
            CopyButtonText = "Copied!";
            await Task.Delay(500);
            CopyButtonText = "Copy";
        }
    }

    [RelayCommand]
    private async Task CopyPath()
    {
        if (CurrentJsonPath != "$" && !CurrentJsonPath.StartsWith("Copied!"))
        {
            var path = CurrentJsonPath;
            System.Windows.Clipboard.SetText(path);

            CurrentJsonPath = "Copied to clipboard!";
            await Task.Delay(500);

            if (CurrentJsonPath == "Copied to clipboard!")
            {
                CurrentJsonPath = path;
            }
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
                return;
            }

            // 重い解析処理をバックグラウンド実行
            var result = await Task.Run(() => 
            {
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    var formatted = JsonSerializer.Serialize(doc.RootElement, _formatOptions);
                    return (Formatted: formatted, Error: string.Empty);
                }
                catch (JsonException ex)
                {
                    return (Formatted: (string?)null, Error: $"Error: {ex.Message}");
                }
            }, token);

            if (token.IsCancellationRequested) return;

            if (result.Error != string.Empty)
            {
                ErrorMessage = result.Error;
                // エラー時は古いFormattedJsonを保持する仕様とする（点滅防止）
            }
            else if (result.Formatted != null)
            {
                FormattedJson = result.Formatted;
                ErrorMessage = string.Empty; // 成功時はエラークリア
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
                    return (Minified: minified, Error: string.Empty);
                }
                catch (JsonException ex)
                {
                    return (Minified: (string?)null, Error: $"Error: {ex.Message}");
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
            }
        }
        catch (TaskCanceledException)
        {
            // キャンセル時は何もしない
        }
    }
}

