using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Rendering;
using ICSharpCode.AvalonEdit.Search;
using JsonEditor.Models;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace JsonEditor.Helpers;

public enum DiffMode
{
    None,
    Old, // Left side: Show Deletions (Red)
    New  // Right side: Show Insertions (Green)
}

public class TextEditorBehavior
{
    // 各エディタインスタンス用のCancellationTokenSourceを格納
    // ConditionalWeakTableを使用してメモリリークを防ぐ（エディタがGCされたら自動解放）
    private static readonly ConditionalWeakTable<TextEditor, CancellationTokenSource> _tokenParseCts = new();
    private static readonly ConditionalWeakTable<TextEditor, CancellationTokenSource> _pathUpdateCts = new();
    private static readonly ConditionalWeakTable<TextEditor, CancellationTokenSource> _foldingUpdateCts = new();
    private static readonly ConditionalWeakTable<TextEditor, CancellationTokenSource> _diffUpdateCts = new(); // For Diff
    private static readonly ConditionalWeakTable<TextEditor, FoldingManager> _foldingManagers = new();
    private static readonly ConditionalWeakTable<TextEditor, BraceFoldingStrategy> _foldingStrategies = new();

    #region TextBinding

    public static readonly DependencyProperty TextBindingProperty =
        DependencyProperty.RegisterAttached(
            "TextBinding",
            typeof(string),
            typeof(TextEditorBehavior),
            new FrameworkPropertyMetadata(
                default(string),
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnTextBindingChanged));

    public static string GetTextBinding(DependencyObject d)
    {
        return (string)d.GetValue(TextBindingProperty);
    }

    public static void SetTextBinding(DependencyObject d, string value)
    {
        d.SetValue(TextBindingProperty, value);
    }

    private static void OnTextBindingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextEditor editor)
        {
            var newText = (string?)e.NewValue ?? string.Empty;

            // 多重登録を防ぐため一旦解除してから登録し直す（初回バインディング時の登録も兼ねる）
            editor.TextChanged -= TextEditor_TextChanged;

            if (editor.Document != null && editor.Text != newText)
            {
                // ViewModel起点の変更: エディタへ反映し、各更新をトリガーする
                editor.Text = newText;
                editor.TextChanged += TextEditor_TextChanged;

                TriggerTokenUpdate(editor);
                TriggerFoldingUpdate(editor);
            }
            else
            {
                // エディタ起点の変更（TextChanged→SetTextBinding）で呼び戻された場合、
                // テキストは既に一致しており、各更新はTextChanged側でトリガー済み。
                // ここで再トリガーするとデバウンスCTSの無駄な生成・キャンセルが毎打鍵発生するためスキップする。
                editor.TextChanged += TextEditor_TextChanged;
            }
        }
    }



    private static void TextEditor_TextChanged(object? sender, EventArgs e)
    {
        if (sender is TextEditor editor)
        {
            SetTextBinding(editor, editor.Text);
            // パス更新もテキスト変更時にトリガーする（構造が変わる可能性があるため）
            // 全てデバウンス処理を行う
            TriggerPathUpdate(editor);
            TriggerTokenUpdate(editor);
            TriggerFoldingUpdate(editor);
            TriggerDiffUpdate(editor); // Diff trigger
        }
    }

    #endregion

    #region Diff Binding

    public static readonly DependencyProperty DiffModeProperty =
        DependencyProperty.RegisterAttached(
            "DiffMode",
            typeof(DiffMode),
            typeof(TextEditorBehavior),
            new PropertyMetadata(DiffMode.None, OnDiffPropertyChanged));

    public static DiffMode GetDiffMode(DependencyObject d)
    {
        return (DiffMode)d.GetValue(DiffModeProperty);
    }

    public static void SetDiffMode(DependencyObject d, DiffMode value)
    {
        d.SetValue(DiffModeProperty, value);
    }

    public static readonly DependencyProperty CompareTextProperty =
        DependencyProperty.RegisterAttached(
            "CompareText",
            typeof(string),
            typeof(TextEditorBehavior),
            new PropertyMetadata(null, OnDiffPropertyChanged));

    public static string GetCompareText(DependencyObject d)
    {
        return (string)d.GetValue(CompareTextProperty);
    }

    public static void SetCompareText(DependencyObject d, string value)
    {
        d.SetValue(CompareTextProperty, value);
    }

    private static void OnDiffPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextEditor editor)
        {
            TriggerDiffUpdate(editor);
        }
    }

    private static async void TriggerDiffUpdate(TextEditor editor)
    {
        var diffMode = GetDiffMode(editor);
        if (diffMode == DiffMode.None) return;

        var compareText = GetCompareText(editor);
        var currentText = GetTextBinding(editor) ?? editor.Text; // Use binding value if available, or editor content

        // If either is null/empty and we are in early init, wait?
        // Actually, empty string is valid for diff.

        if (_diffUpdateCts.TryGetValue(editor, out var existingCts))
        {
            existingCts.Cancel();
        }

        var cts = new CancellationTokenSource();
        _diffUpdateCts.Remove(editor);
        _diffUpdateCts.Add(editor, cts);
        
        var token = cts.Token;
        
        try
        {
            await Task.Delay(200, token); // Debounce
            if (token.IsCancellationRequested) return;

            // BACKGROUND THREAD
            var highlightLines = await Task.Run(() => 
            {
                // Determine Old vs New
                string oldText, newText;
                if (diffMode == DiffMode.Old)
                {
                    oldText = currentText;
                    newText = compareText;
                }
                else // New
                {
                    oldText = compareText;
                    newText = currentText;
                }
                
                if (string.IsNullOrEmpty(oldText)) oldText = "";
                if (string.IsNullOrEmpty(newText)) newText = "";

                var diffs = DiffHelper.ComputeDiff(oldText, newText);
                var lines = new List<int>();

                // Convert Diff result to line numbers for THIS editor
                // Myers' Algorithm / LCS gives results relative to source indices.
                // Our DiffHelper returns LineIndex
                
                foreach (var d in diffs)
                {
                    // If we are Old editor: show Deleted (and Modified-Old part)
                    if (diffMode == DiffMode.Old)
                    {
                        if (d.Type == DiffType.Deleted)
                        {
                            lines.Add(d.LineIndex + 1); // AvalonEdit is 1-based
                        }
                    }
                    // If we are New editor: show Inserted (and Modified-New part)
                    else if (diffMode == DiffMode.New)
                    {
                        if (d.Type == DiffType.Inserted)
                        {
                            lines.Add(d.LineIndex + 1); // AvalonEdit is 1-based
                        }
                    }
                }
                return lines;
            }, token);

            if (token.IsCancellationRequested) return;

            // UI THREAD
            // Remove old renderer
            var layer = editor.TextArea.TextView.BackgroundRenderers;
            for (int i = layer.Count - 1; i >= 0; i--)
            {
                if (layer[i] is DiffBackgroundRenderer)
                {
                    layer.RemoveAt(i);
                }
            }

            // Compute Color
            Color highlightColor;
            if (diffMode == DiffMode.Old)
                highlightColor = Color.FromArgb(40, 255, 0, 0); // Faint Red
            else
                highlightColor = Color.FromArgb(40, 0, 255, 0); // Faint Green
            
            // Add new renderer
            if (highlightLines.Count > 0)
            {
                var renderer = new DiffBackgroundRenderer(highlightLines, highlightColor);
                layer.Add(renderer);
            }
            
            editor.TextArea.TextView.Redraw();

        }
        catch (TaskCanceledException) { }
        catch { }
    }

    #endregion

    #region CurrentPathBinding

    public static readonly DependencyProperty CurrentPathBindingProperty =
        DependencyProperty.RegisterAttached(
            "CurrentPathBinding",
            typeof(string),
            typeof(TextEditorBehavior),
            new FrameworkPropertyMetadata(
                default(string),
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnCurrentPathBindingChanged));

    public static string GetCurrentPathBinding(DependencyObject d)
    {
        return (string)d.GetValue(CurrentPathBindingProperty);
    }

    public static void SetCurrentPathBinding(DependencyObject d, string value)
    {
        d.SetValue(CurrentPathBindingProperty, value);
    }

    private static readonly DependencyProperty CaretHandlerProperty =
        DependencyProperty.RegisterAttached(
            "CaretHandler",
            typeof(EventHandler),
            typeof(TextEditorBehavior),
            new PropertyMetadata(null));

    private static void OnCurrentPathBindingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextEditor editor)
        {
            // イベントハンドラの登録
            // Behaviorがアタッチされたときに一度だけ登録したい。
            // TwoWayバインディングやSetValueでパスが変更されたときにもこのコールバックが呼ばれるため、
            // 既に登録済みかチェックが必要。
            
            var existingHandler = (EventHandler)editor.GetValue(CaretHandlerProperty);
            if (existingHandler == null)
            {
                // Define handler capturing editor
                EventHandler newHandler = (s, args) =>
                {
                    TriggerPathUpdate(editor);
                    UpdateCaretStatus(editor);
                };

                editor.TextArea.Caret.PositionChanged += newHandler;
                editor.SetValue(CaretHandlerProperty, newHandler);
                UpdateCaretStatus(editor);
            }
        }
    }

    private static async void TriggerPathUpdate(TextEditor editor)
    {
        if (_pathUpdateCts.TryGetValue(editor, out var existingCts))
        {
            existingCts.Cancel();
        }
        
        var cts = new CancellationTokenSource();
        _pathUpdateCts.Remove(editor);
        _pathUpdateCts.Add(editor, cts);
        
        var token = cts.Token;
        // Small debounce for cursor movement
        try
        {
            await Task.Delay(100, token);
            if (token.IsCancellationRequested) return;

            var offset = editor.CaretOffset;
            var text = editor.Text;

            // 重いパス計算処理はバックグラウンドで実行
            // GetPathAtOffset は Encoding.UTF8.GetBytes を使用するため、巨大な文字列ではコストがかかる可能性がある。
            var path = await Task.Run(() => JsonPathHelper.GetPathAtOffset(text, offset), token);
            
            if (token.IsCancellationRequested) return;

            // Back on UI thread
            SetCurrentPathBinding(editor, path);
        }
        catch (TaskCanceledException) { }
        catch
        {
            // Ignore errors
        }
    }

    // Removed synchronous UpdateCurrentPath

    #endregion

    #region CaretStatusBinding

    public static readonly DependencyProperty CaretStatusBindingProperty =
        DependencyProperty.RegisterAttached(
            "CaretStatusBinding",
            typeof(string),
            typeof(TextEditorBehavior),
            new FrameworkPropertyMetadata(
                default(string),
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static string GetCaretStatusBinding(DependencyObject d)
    {
        return (string)d.GetValue(CaretStatusBindingProperty);
    }

    public static void SetCaretStatusBinding(DependencyObject d, string value)
    {
        d.SetValue(CaretStatusBindingProperty, value);
    }

    /// <summary>
    /// カーソルの行/列をステータス文字列として更新します。
    /// Caret.Line/Columnの取得は軽量なため、デバウンス不要で同期実行します。
    /// </summary>
    private static void UpdateCaretStatus(TextEditor editor)
    {
        var caret = editor.TextArea.Caret;
        SetCaretStatusBinding(editor, $"Ln {caret.Line}, Col {caret.Column}");
    }

    #endregion

    #region ReplacementRules

    // エディタのTagやプライベート添付プロパティにTransformerを格納することもできるが、
    // TextArea.TextView.LineTransformers から直接探す方がシンプル。
    
    public static readonly DependencyProperty ReplacementRulesProperty =
        DependencyProperty.RegisterAttached(
            "ReplacementRules",
            typeof(ObservableCollection<ReplacementRule>),
            typeof(TextEditorBehavior),
            new PropertyMetadata(null, OnReplacementRulesChanged));

    public static ObservableCollection<ReplacementRule> GetReplacementRules(DependencyObject obj)
    {
        return (ObservableCollection<ReplacementRule>)obj.GetValue(ReplacementRulesProperty);
    }

    public static void SetReplacementRules(DependencyObject obj, ObservableCollection<ReplacementRule> value)
    {
        obj.SetValue(ReplacementRulesProperty, value);
    }

    /// <summary>
    /// エディタ毎のルール購読情報。
    /// ラムダを直接 += / -= すると別インスタンスのため解除が効かず、
    /// ハンドラが蓄積してリーク・多重発火の原因になる。
    /// デリゲートを保持しておき、確実に解除できるようにする。
    /// </summary>
    private class RulesSubscription
    {
        public required NotifyCollectionChangedEventHandler CollectionHandler;
        public required PropertyChangedEventHandler ItemHandler;
        public required ObservableCollection<ReplacementRule> Rules;
    }

    private static readonly ConditionalWeakTable<TextEditor, RulesSubscription> _rulesSubscriptions = new();

    private static void OnReplacementRulesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextEditor editor)
        {
            var newRules = e.NewValue as ObservableCollection<ReplacementRule>;

            // Remove old listeners/transformer
            RemoveTransformer(editor);

            if (_rulesSubscriptions.TryGetValue(editor, out var oldSub))
            {
                oldSub.Rules.CollectionChanged -= oldSub.CollectionHandler;
                foreach (var rule in oldSub.Rules)
                {
                    rule.PropertyChanged -= oldSub.ItemHandler;
                }
                _rulesSubscriptions.Remove(editor);
            }

            // Add new listeners/transformer
            if (newRules != null)
            {
                InstallTransformer(editor, newRules);

                var sub = new RulesSubscription
                {
                    Rules = newRules,
                    CollectionHandler = (s, args) => OnRulesCollectionChanged(editor, s, args),
                    ItemHandler = (s, args) => OnRulePropertyChanged(editor, s, args)
                };
                _rulesSubscriptions.Add(editor, sub);

                newRules.CollectionChanged += sub.CollectionHandler;

                // Subscribe to existing items
                foreach (var rule in newRules)
                {
                    rule.PropertyChanged += sub.ItemHandler;
                }
            }
        }
    }

    private static void OnRulesCollectionChanged(TextEditor editor, object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_rulesSubscriptions.TryGetValue(editor, out var sub))
        {
            if (e.NewItems != null)
            {
                foreach (ReplacementRule item in e.NewItems)
                {
                    item.PropertyChanged += sub.ItemHandler;
                }
            }
            if (e.OldItems != null)
            {
                foreach (ReplacementRule item in e.OldItems)
                {
                    item.PropertyChanged -= sub.ItemHandler;
                }
            }
        }

        // ルールが変更されたため、再ハイライトが必要。
        // トークンはテキストに基づいているため有効なまま。
        // 再描画（Redraw）をトリガーするだけでよい。
        editor.TextArea.TextView.Redraw();
    }

    private static void OnRulePropertyChanged(TextEditor editor, object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ReplacementRule.Query))
        {
             // クエリが変更された場合、マッチングを再確認する。トークンは有効。
            editor.TextArea.TextView.Redraw();
        }
    }

    private static void InstallTransformer(TextEditor editor, ObservableCollection<ReplacementRule> rules)
    {
        var transformer = new ReplacementRuleHighlightingTransformer(rules);
        editor.TextArea.TextView.LineTransformers.Add(transformer);
        // Initial token calculation
        TriggerTokenUpdate(editor);
    }

    private static void RemoveTransformer(TextEditor editor)
    {
        var transformer = editor.TextArea.TextView.LineTransformers
            .OfType<ReplacementRuleHighlightingTransformer>()
            .FirstOrDefault();

        if (transformer != null)
        {
            editor.TextArea.TextView.LineTransformers.Remove(transformer);
        }
    }

    private static async void TriggerTokenUpdate(TextEditor editor)
    {
        // Debounce token parsing
        if (_tokenParseCts.TryGetValue(editor, out var existingCts))
        {
            existingCts.Cancel();
        }
        
        var cts = new CancellationTokenSource();
        _tokenParseCts.Remove(editor);
        _tokenParseCts.Add(editor, cts);
        
        var token = cts.Token;
        var text = editor.Text;

        try
        {
            await Task.Delay(300, token);
            if (token.IsCancellationRequested) return;

            // Parse in background
            var tokens = await Task.Run(() => JsonPathHelper.ParseJsonPaths(text), token);

            if (token.IsCancellationRequested) return;

            // Update transformer
            var transformer = editor.TextArea.TextView.LineTransformers
                .OfType<ReplacementRuleHighlightingTransformer>()
                .FirstOrDefault();

            if (transformer != null)
            {
                transformer.UpdateTokens(tokens);
                editor.TextArea.TextView.Redraw();
            }
        }
        catch (TaskCanceledException) { }
        catch
        {
             // Ignore
        }
    }

    #endregion

    #region Search

    /// <summary>
    /// エディタ内検索パネル(Ctrl+F)の有効/無効を制御する添付プロパティです。
    /// AvalonEdit標準のSearchPanelをTextAreaにインストールします。
    /// </summary>
    public static readonly DependencyProperty EnableSearchProperty =
        DependencyProperty.RegisterAttached(
            "EnableSearch",
            typeof(bool),
            typeof(TextEditorBehavior),
            new PropertyMetadata(false, OnEnableSearchChanged));

    public static bool GetEnableSearch(DependencyObject d)
    {
        return (bool)d.GetValue(EnableSearchProperty);
    }

    public static void SetEnableSearch(DependencyObject d, bool value)
    {
        d.SetValue(EnableSearchProperty, value);
    }

    private static readonly ConditionalWeakTable<TextEditor, SearchPanel> _searchPanels = new();

    private static void OnEnableSearchChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextEditor editor)
        {
            if ((bool)e.NewValue)
            {
                if (!_searchPanels.TryGetValue(editor, out _))
                {
                    var panel = SearchPanel.Install(editor.TextArea);
                    _searchPanels.Add(editor, panel);
                }
            }
            else if (_searchPanels.TryGetValue(editor, out var panel))
            {
                panel.Uninstall();
                _searchPanels.Remove(editor);
            }
        }
    }

    #endregion

    #region Folding

    public static readonly DependencyProperty EnableFoldingProperty =
        DependencyProperty.RegisterAttached(
            "EnableFolding",
            typeof(bool),
            typeof(TextEditorBehavior),
            new PropertyMetadata(false, OnEnableFoldingChanged));

    public static bool GetEnableFolding(DependencyObject d)
    {
        return (bool)d.GetValue(EnableFoldingProperty);
    }

    public static void SetEnableFolding(DependencyObject d, bool value)
    {
        d.SetValue(EnableFoldingProperty, value);
    }

    private static void OnEnableFoldingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextEditor editor)
        {
            if ((bool)e.NewValue)
            {
                InstallFolding(editor);
            }
            else
            {
                UninstallFolding(editor);
            }
        }
    }

    private static void InstallFolding(TextEditor editor)
    {
        if (_foldingManagers.TryGetValue(editor, out _)) return;

        var foldingManager = FoldingManager.Install(editor.TextArea);
        var strategy = new BraceFoldingStrategy();
        
        _foldingManagers.Add(editor, foldingManager);
        _foldingStrategies.Add(editor, strategy);

        // Initial update
        strategy.UpdateFoldings(foldingManager, editor.Document);
    }

    private static void UninstallFolding(TextEditor editor)
    {
        if (_foldingManagers.TryGetValue(editor, out var manager))
        {
            FoldingManager.Uninstall(manager);
            _foldingManagers.Remove(editor);
            _foldingStrategies.Remove(editor);
        }
    }

    private static async void TriggerFoldingUpdate(TextEditor editor)
    {
        if (!GetEnableFolding(editor)) return;

        if (_foldingUpdateCts.TryGetValue(editor, out var existingCts))
        {
            existingCts.Cancel();
        }

        var cts = new CancellationTokenSource();
        _foldingUpdateCts.Remove(editor);
        _foldingUpdateCts.Add(editor, cts);
        
        var token = cts.Token;

        try
        {
            await Task.Delay(500, token); // Slower debounce for folding
            if (token.IsCancellationRequested) return;

            if (_foldingManagers.TryGetValue(editor, out var manager) && 
                _foldingStrategies.TryGetValue(editor, out var strategy))
            {
                // Must run on UI thread as manager updates UI
                strategy.UpdateFoldings(manager, editor.Document);
            }
        }
        catch (TaskCanceledException) { }
        catch
        {
            // Ignore
        }
    }

    #endregion
}

