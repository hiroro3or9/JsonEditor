using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.IO;
using System.Text;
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
/// エラー発生元（ジャンプ先）のエディタを示します。
/// </summary>
public enum EditorTarget
{
    Input,
    Formatted
}

/// <summary>
/// エラー位置へのカーソル移動要求の引数です。
/// </summary>
public class CaretJumpRequestedEventArgs : EventArgs
{
    public EditorTarget Target { get; }
    public int Line { get; }
    public int Column { get; }

    public CaretJumpRequestedEventArgs(EditorTarget target, int line, int column)
    {
        Target = target;
        Line = line;
        Column = column;
    }
}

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
    /// 最小化（Minify)され、置換ルールが適用されたJSON文字列です。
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
    /// エラー位置の行番号（1始まり）です。ジャンプ可能な場合のみ値を持ちます。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanJumpToError))]
    private long? errorLine;

    /// <summary>
    /// エラー位置の桁（1始まり、行内バイト位置による近似）です。
    /// </summary>
    [ObservableProperty]
    private long? errorColumn;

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
    /// エラー位置へジャンプ可能かどうかを示します。
    /// </summary>
    public bool CanJumpToError => ErrorLine.HasValue;

    /// <summary>
    /// エラー位置へのカーソル移動をViewに要求するイベントです。
    /// </summary>
    public event EventHandler<CaretJumpRequestedEventArgs>? CaretJumpRequested;

    /// <summary>
    /// 適用する置換ルールのコレクションです。
    /// </summary>
    public ObservableCollection<ReplacementRule> ReplacementRules { get; } = new();

    private CancellationTokenSource? _inputCts;
    private CancellationTokenSource? _formattedEditCts;
    private CancellationTokenSource? _minifyCts;
    private CancellationTokenSource? _toastCts;
    private readonly JsonStorageService _storageService;

    /// <summary>
    /// キャッシュノードを走査するバックグラウンド処理の直列化用ロックです。
    /// </summary>
    private readonly SemaphoreSlim _nodeLock = new(1, 1);

    /// <summary>
    /// 最後に正常パースできたJSONノードです（無変異で保持）。
    /// ルール変更時はこのノードのクローンに置換を適用することで、再パースを回避します。
    /// </summary>
    private JsonNode? _cachedNode;

    /// <summary>
    /// FormattedJsonをコード側から設定中かどうか。
    /// trueの間のOnFormattedJsonChangedは、同一パイプラインでMinify計算済みのためスキップします。
    /// </summary>
    private bool _isFormattedSetByCode;

    /// <summary>
    /// 現在のエラーの発生元エディタです。
    /// </summary>
    private EditorTarget _errorTarget = EditorTarget.Input;

    /// <summary>
    /// フォーカスアウト待ちの構文エラーです（入力中はバナーを出さず保留する）。
    /// </summary>
    private (EditorTarget Target, string Message, long? Line, long? Column)? _pendingError;

    /// <summary>
    /// エラーバナーの表示が許可されているかどうか。
    /// エディタのフォーカスアウトでtrueになり、以降はエラーをリアルタイム表示する。
    /// パース成功またはバナー消去でfalseに戻る。
    /// </summary>
    private bool _isErrorDisplayArmed;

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
            // 一括投入は「入力途中」ではないため、構文エラーを即時表示する
            _isErrorDisplayArmed = true;
            InputJson = System.Windows.Clipboard.GetText();
        }
    }

    [RelayCommand]
    private void ClearInput()
    {
        InputJson = string.Empty;
        SetFormattedByCode(string.Empty);
        MinifiedJson = string.Empty;
        MinifiedSize = string.Empty;
        DocumentStats = string.Empty;
        ErrorMessage = string.Empty;
        ParseStatus = "Empty";
        _cachedNode = null;
        ClearErrorLocation();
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
    /// ファイルダイアログでJSONファイルを開き、入力エディタに読み込みます。
    /// </summary>
    [RelayCommand]
    private async Task OpenFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open JSON File",
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*"
        };

        if (dialog.ShowDialog() == true)
        {
            await LoadFileAsync(dialog.FileName);
        }
    }

    /// <summary>
    /// 指定パスのファイルを入力エディタに読み込みます（ドラッグ&ドロップからも使用）。
    /// </summary>
    public async Task LoadFileAsync(string path)
    {
        try
        {
            // 一括投入は「入力途中」ではないため、構文エラーを即時表示する
            _isErrorDisplayArmed = true;
            InputJson = await File.ReadAllTextAsync(path);
            ShowToast($"Opened \"{Path.GetFileName(path)}\"");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Error: Failed to open file. {ex.Message}";
            ClearErrorLocation();
        }
    }

    /// <summary>
    /// 整形済みJSON（無ければ入力JSON）をファイルに保存します。
    /// </summary>
    [RelayCommand]
    private async Task SaveFile()
    {
        var content = !string.IsNullOrEmpty(FormattedJson) ? FormattedJson : InputJson;
        if (string.IsNullOrWhiteSpace(content)) return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save JSON File",
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
            FileName = "data.json"
        };

        if (dialog.ShowDialog() == true)
        {
            try
            {
                await File.WriteAllTextAsync(dialog.FileName, content);
                ShowToast($"Saved \"{Path.GetFileName(dialog.FileName)}\"");
            }
            catch (Exception ex)
            {
                ErrorMessage = $"Error: Failed to save file. {ex.Message}";
                ClearErrorLocation();
            }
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
            // 一括投入は「入力途中」ではないため、構文エラーを即時表示する
            _isErrorDisplayArmed = true;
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
        ClearErrorLocation();
    }

    /// <summary>
    /// エラー位置への移動をViewに要求します（エラーバナークリック時）。
    /// </summary>
    [RelayCommand]
    private void JumpToError()
    {
        if (ErrorLine is long line)
        {
            var column = (int)Math.Max(1, ErrorColumn ?? 1);
            CaretJumpRequested?.Invoke(this, new CaretJumpRequestedEventArgs(_errorTarget, (int)line, column));
        }
    }

    partial void OnInputJsonChanged(string value)
    {
        // エラーの消去はパイプライン側で行う（打鍵毎に消すとバナーが点滅するため）
        TriggerInputUpdate(value);
    }

    partial void OnFormattedJsonChanged(string value)
    {
        // コード起点の更新（入力パイプライン経由）ではMinifiedも計算済みのため何もしない。
        // ユーザーがFormattedエディタを直接編集した場合のみ再パースする。
        if (_isFormattedSetByCode) return;

        TriggerFormattedEditUpdate(value);
    }

    /// <summary>
    /// エディタのフォーカスアウト時にViewから呼ばれます。
    /// 保留中の構文エラーがあれば表示し、以降のエラー表示を許可します。
    /// </summary>
    public void NotifyEditorLostFocus()
    {
        _isErrorDisplayArmed = true;

        if (_pendingError is { } pending)
        {
            _pendingError = null;
            ErrorMessage = pending.Message;
            SetErrorLocation(pending.Target, pending.Line, pending.Column);
        }
    }

    /// <summary>
    /// 構文エラーを報告します。
    /// 表示が許可されていれば即時バナー表示し、入力中（未許可）なら保留します。
    /// ステータスバーのパース状態は常に即時更新します。
    /// </summary>
    private void ReportParseError(EditorTarget target, string message, long? line, long? column)
    {
        ParseStatus = "Invalid";

        if (_isErrorDisplayArmed)
        {
            _pendingError = null;
            ErrorMessage = message;
            SetErrorLocation(target, line, column);
        }
        else
        {
            _pendingError = (target, message, line, column);
        }
    }

    /// <summary>
    /// OnFormattedJsonChangedの再パースを抑制しつつFormattedJsonを設定します。
    /// </summary>
    private void SetFormattedByCode(string value)
    {
        _isFormattedSetByCode = true;
        try
        {
            FormattedJson = value;
        }
        finally
        {
            _isFormattedSetByCode = false;
        }
    }

    private void SetErrorLocation(EditorTarget target, long? line, long? column)
    {
        _errorTarget = target;
        ErrorLine = line;
        ErrorColumn = column;
    }

    private void ClearErrorLocation()
    {
        ErrorLine = null;
        ErrorColumn = null;
        _pendingError = null;
        _isErrorDisplayArmed = false;
    }

    /// <summary>
    /// パース結果です。成功時はNode（ルートが"null"リテラルの場合はnull）を持ちます。
    /// </summary>
    private sealed record ParseOutcome(
        JsonNode? Node,
        string? Formatted,
        string? Error,
        long? ErrorLine,
        long? ErrorColumn);

    /// <summary>
    /// JSON文字列をパースし、必要に応じて整形文字列も生成します。
    /// </summary>
    private static ParseOutcome TryParse(string json, bool produceFormatted)
    {
        try
        {
            var node = JsonNode.Parse(json);

            // ルート"null"リテラルの場合、JsonNode.Parseはnullを返す（有効なJSON）
            string? formatted = produceFormatted
                ? (node?.ToJsonString(_formatOptions) ?? "null")
                : null;

            return new ParseOutcome(node, formatted, null, null, null);
        }
        catch (JsonException ex)
        {
            // LineNumber/BytePositionInLineは0始まりのため1始まりに変換
            return new ParseOutcome(null, null, $"Error: {ex.Message}",
                ex.LineNumber + 1, ex.BytePositionInLine + 1);
        }
    }

    /// <summary>
    /// パース成功時の共通後処理です。キャッシュを更新し、Minify再計算をチェーンします。
    /// </summary>
    private void ApplyValidParse(JsonNode? node)
    {
        _cachedNode = node;
        ErrorMessage = string.Empty;
        ParseStatus = "Valid";
        ClearErrorLocation();

        if (node == null)
        {
            // ルートが"null"リテラルの場合はMinify結果も自明
            MinifiedJson = "null";
            MinifiedSize = FormatByteSize(4);
        }
        else
        {
            TriggerMinifyUpdate();
        }
    }

    /// <summary>
    /// 入力JSON変更時のパイプラインです。
    /// 1回のパースでFormatted/統計を生成し、Minifyはキャッシュノードから再パースなしで計算します
    /// （旧実装は入力→Format→Minifyで同じJSONを複数回パースしていた）。
    /// </summary>
    private async void TriggerInputUpdate(string json)
    {
        _inputCts?.Cancel();
        _inputCts = new CancellationTokenSource();
        var token = _inputCts.Token;

        try
        {
            // デバウンス（入力完了を少し待つ）
            await Task.Delay(300, token);

            if (token.IsCancellationRequested) return;

            if (string.IsNullOrWhiteSpace(json))
            {
                _cachedNode = null;
                SetFormattedByCode(string.Empty);
                MinifiedJson = string.Empty;
                MinifiedSize = string.Empty;
                ErrorMessage = string.Empty;
                ParseStatus = "Empty";
                DocumentStats = string.Empty;
                ClearErrorLocation();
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

                return (Parse: TryParse(json, produceFormatted: true), Stats: stats);
            }, token);

            if (token.IsCancellationRequested) return;

            DocumentStats = result.Stats;

            if (result.Parse.Error != null)
            {
                // エラー時は古いFormatted/Minifiedを保持する仕様とする（点滅防止）
                ReportParseError(EditorTarget.Input, result.Parse.Error, result.Parse.ErrorLine, result.Parse.ErrorColumn);
            }
            else
            {
                SetFormattedByCode(result.Parse.Formatted!);
                ApplyValidParse(result.Parse.Node);
            }
        }
        catch (TaskCanceledException)
        {
            // キャンセル時は何もしない
        }
        catch (Exception ex)
        {
            // async voidのため、想定外の例外はアプリを落とさずエラー表示する
            ErrorMessage = $"Error: {ex.Message}";
            ClearErrorLocation();
        }
    }

    /// <summary>
    /// ユーザーがFormattedエディタを直接編集した場合の再パースパイプラインです。
    /// </summary>
    private async void TriggerFormattedEditUpdate(string json)
    {
        _formattedEditCts?.Cancel();
        _formattedEditCts = new CancellationTokenSource();
        var token = _formattedEditCts.Token;

        try
        {
            await Task.Delay(200, token);

            if (token.IsCancellationRequested) return;

            if (string.IsNullOrWhiteSpace(json))
            {
                _cachedNode = null;
                MinifiedJson = string.Empty;
                MinifiedSize = string.Empty;
                ErrorMessage = string.Empty;
                ClearErrorLocation();
                return;
            }

            var result = await Task.Run(() => TryParse(json, produceFormatted: false), token);

            if (token.IsCancellationRequested) return;

            if (result.Error != null)
            {
                ReportParseError(EditorTarget.Formatted, result.Error, result.ErrorLine, result.ErrorColumn);
            }
            else
            {
                ApplyValidParse(result.Node);
            }
        }
        catch (TaskCanceledException)
        {
            // キャンセル時は何もしない
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Error: {ex.Message}";
            ClearErrorLocation();
        }
    }

    /// <summary>
    /// Minify再計算です（パース成功後のチェーン、および置換ルール変更時に呼ばれる）。
    /// キャッシュ済みノードを使うため再パースは発生しません。
    /// 置換ルールがある場合のみクローンに適用し、キャッシュノードは常に無変異を保ちます。
    /// </summary>
    private async void TriggerMinifyUpdate()
    {
        _minifyCts?.Cancel();
        _minifyCts = new CancellationTokenSource();
        var token = _minifyCts.Token;

        try
        {
            await Task.Delay(200, token);

            if (token.IsCancellationRequested) return;

            // デバウンス後に最新の状態を読む（進行中のパースパイプラインの結果を反映しやすくするため）
            var node = _cachedNode;
            if (node == null)
            {
                // 有効なパース結果が無い（未入力・エラー中・ルートnull）ため何もしない
                return;
            }

            // 空クエリのルール（未入力のプレースホルダ行）は除外し、不要なクローン/走査を避ける
            var rulesSnapshot = ReplacementRules
                .Where(r => !string.IsNullOrEmpty(r.Query))
                .ToList();

            // キャッシュノードへの並行アクセスを直列化する。
            // JsonNodeは遅延マテリアライズのためスレッドセーフではなく、
            // 前回のTask.Runが完走中に次の走査が始まると競合する可能性がある。
            await _nodeLock.WaitAsync(token);
            try
            {
                var result = await Task.Run(() =>
                {
                    var target = node;
                    if (rulesSnapshot.Count > 0)
                    {
                        target = node.DeepClone();
                        Helpers.JsonReplacer.ApplyReplacements(target, rulesSnapshot);
                    }

                    var minified = target.ToJsonString(_minifyOptions);
                    var bytes = Encoding.UTF8.GetByteCount(minified);
                    return (Minified: minified, Size: FormatByteSize(bytes));
                }, token);

                if (token.IsCancellationRequested) return;

                MinifiedJson = result.Minified;
                MinifiedSize = result.Size;
            }
            finally
            {
                _nodeLock.Release();
            }
        }
        catch (TaskCanceledException)
        {
            // キャンセル時は何もしない
        }
        catch (OperationCanceledException)
        {
            // WaitAsyncのキャンセル
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Error: {ex.Message}";
            ClearErrorLocation();
        }
    }

    private static string FormatByteSize(int bytes)
    {
        if (bytes < 1024) return $"{bytes:N0} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:N1} KB";
        return $"{bytes / (1024.0 * 1024.0):N2} MB";
    }
}
