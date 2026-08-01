using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Rendering;
using ICSharpCode.AvalonEdit.Search;
using JsonEditor.Models;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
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
    // ConditionalWeakTableを使用してメモリリークを防ぐ（エディタがGCされたら自動解放）
    private static readonly ConditionalWeakTable<TextEditor, FoldingManager> _foldingManagers = new();
    private static readonly ConditionalWeakTable<TextEditor, BraceFoldingStrategy> _foldingStrategies = new();

    #region Debounce

    // 旧実装は打鍵のたびに「CancellationTokenSourceを新規生成 → Task.Delay で待つ →
    // 次の打鍵で即キャンセル」を4系統ぶん繰り返していた。
    // CTSは内部でTimerQueueTimerを登録するため確保コストが小さくなく、
    // エディタ5枚ぶんで1打鍵あたり十数個のCTSとタイマーが生まれては捨てられていた。
    //
    // 現在はエディタ×用途ごとに DispatcherTimer を1つ作って使い回す。
    // 打鍵時に行うのは Stop()/Start() だけで確保はゼロ。
    // CancellationTokenSource はタイマーが発火した時（＝入力が落ち着いた時）にのみ生成する。

    private enum DebounceKind
    {
        Path = 0,
        Token = 1,
        Folding = 2,
        Diff = 3
    }

    private static readonly int[] DebounceIntervalsMs = [100, 300, 500, 200];

    /// <summary>
    /// DispatcherTimerを使い回すデバウンサです。
    /// タイマーはUIスレッドで動くため、コールバックの前半もUIスレッド上で実行されます。
    /// </summary>
    private sealed class Debouncer
    {
        private readonly DispatcherTimer _timer;
        private readonly TextEditor _editor;
        private readonly DebounceKind _kind;
        private CancellationTokenSource? _cts;

        public Debouncer(TextEditor editor, DebounceKind kind)
        {
            _editor = editor;
            _kind = kind;
            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(DebounceIntervalsMs[(int)kind])
            };
            _timer.Tick += OnTick;
        }

        /// <summary>
        /// デバウンスを開始（再スタート）します。確保は発生しません。
        /// </summary>
        public void Trigger()
        {
            // 進行中のバックグラウンド処理があれば無効化する
            _cts?.Cancel();

            _timer.Stop();
            _timer.Start();
        }

        private async void OnTick(object? sender, EventArgs e)
        {
            _timer.Stop();

            // Dispose はしない。直前のトークンをまだ実行中のバックグラウンド処理が
            // 参照している可能性があり、Task.Run の登録解除と競合し得るため。
            // WaitHandle を触っていないCTSは、参照が切れればそのままGCで回収される。
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            try
            {
                await RunAsync(_editor, _kind, token);
            }
            catch (OperationCanceledException)
            {
                // キャンセル時は何もしない（TaskCanceledExceptionもこれに含まれる）
            }
            catch
            {
                // async void のため、想定外の例外でもアプリを落とさない
            }
        }
    }

    /// <summary>
    /// エディタ1つぶんのデバウンサ群です。用途ごとに遅延生成されます。
    /// </summary>
    private sealed class EditorDebouncers
    {
        private readonly Debouncer?[] _items = new Debouncer?[4];

        public Debouncer Get(TextEditor editor, DebounceKind kind)
        {
            int index = (int)kind;
            return _items[index] ??= new Debouncer(editor, kind);
        }
    }

    private static readonly ConditionalWeakTable<TextEditor, EditorDebouncers> _debouncers = new();

    private static void Debounce(TextEditor editor, DebounceKind kind)
    {
        _debouncers.GetOrCreateValue(editor).Get(editor, kind).Trigger();
    }

    /// <summary>
    /// デバウンス満了後に実行される本体です。
    /// ラムダを毎回生成しないよう、種類による分岐で呼び分けています。
    /// </summary>
    private static Task RunAsync(TextEditor editor, DebounceKind kind, CancellationToken token) => kind switch
    {
        DebounceKind.Path => RunPathUpdateAsync(editor, token),
        DebounceKind.Token => RunTokenUpdateAsync(editor, token),
        DebounceKind.Folding => RunFoldingUpdateAsync(editor, token),
        DebounceKind.Diff => RunDiffUpdateAsync(editor, token),
        _ => Task.CompletedTask
    };

    #endregion

    #region Text snapshot cache

    // TextEditor.Text（= TextDocument.Text）のゲッターは rope 全体を新しい string へ
    // materialize するため、呼ぶたびにドキュメント全長のコピーが発生する。
    // 旧実装は 1打鍵につき TextChanged / バインディング比較 / パス更新 / トークン更新 で
    // 5回近く呼んでおり、10MBのJSONでは打鍵ごとに数十MBをUIスレッドで確保していた。
    // ドキュメント変更は必ず TextChanged を経由するため、そこで取得した文字列を
    // エディタ単位でキャッシュし、以降は再 materialize せずに使い回す。
    private static readonly ConditionalWeakTable<TextEditor, StrongBox<string>> _textSnapshots = new();

    /// <summary>
    /// キャッシュ済みのテキストを返します。未キャッシュの場合のみ実体を取得します。
    /// </summary>
    private static string GetCachedText(TextEditor editor)
    {
        if (_textSnapshots.TryGetValue(editor, out var box)) return box.Value;

        var text = editor.Text;
        _textSnapshots.Add(editor, new StrongBox<string>(text));
        return text;
    }

    private static void SetCachedText(TextEditor editor, string text)
    {
        if (_textSnapshots.TryGetValue(editor, out var box)) box.Value = text;
        else _textSnapshots.Add(editor, new StrongBox<string>(text));
    }

    #endregion

    #region LongLineGuard

    // AvalonEditは「1ドキュメント行 = 1 VisualLine」で描画し、行の内部は仮想化できない。
    // 最小化JSONは全体が1行になるため、WordWrap=True のままだと
    // 5MBの行が数万個の TextLine に展開され、UIスレッドが数秒〜数十秒固まる
    // （バックグラウンド化では回避できない。処理しているのはAvalonEditのレイアウト層）。
    // シンタックスハイライトも行単位で正規表現を回すため、超長行では同じ問題が起きる。
    //
    // そこで「1行の長さが閾値を超えたら WordWrap とシンタックスハイライトを自動で切る」
    // 縮退モードを設ける。横スクロール表示になり色は付かなくなるが、
    // 置換ルールのハイライト（LineTransformer）は独立しているため残る。

    /// <summary>
    /// 縮退モードへ切り替える1行あたりの文字数しきい値です。0以下で無効。
    /// 元の表示設定は縮退する直前に退避するため、XAML上の記述順は問いません。
    /// </summary>
    public static readonly DependencyProperty LongLineThresholdProperty =
        DependencyProperty.RegisterAttached(
            "LongLineThreshold",
            typeof(int),
            typeof(TextEditorBehavior),
            new PropertyMetadata(0, OnLongLineThresholdChanged));

    public static int GetLongLineThreshold(DependencyObject d) => (int)d.GetValue(LongLineThresholdProperty);

    public static void SetLongLineThreshold(DependencyObject d, int value) => d.SetValue(LongLineThresholdProperty, value);

    /// <summary>
    /// 縮退前の表示設定を退避しておくための状態です。
    /// </summary>
    private sealed class LongLineGuardState
    {
        public bool OriginalWordWrap;
        public IHighlightingDefinition? OriginalHighlighting;
        public bool IsDegraded;
    }

    private static readonly ConditionalWeakTable<TextEditor, LongLineGuardState> _guardStates = new();

    private static void OnLongLineThresholdChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextEditor editor) return;

        if (GetLongLineThreshold(editor) <= 0)
        {
            _guardStates.Remove(editor);
            return;
        }

        if (!_guardStates.TryGetValue(editor, out _))
        {
            _guardStates.Add(editor, new LongLineGuardState());
        }

        ApplyLongLineGuard(editor, GetCachedText(editor));
    }

    /// <summary>
    /// テキストの内容に応じて縮退モードを切り替えます。
    /// レイアウトが走る前（テキスト設定と同じ同期ブロック内）に呼ぶ必要があります。
    /// </summary>
    private static void ApplyLongLineGuard(TextEditor editor, string text)
    {
        int threshold = GetLongLineThreshold(editor);
        if (threshold <= 0) return;
        if (!_guardStates.TryGetValue(editor, out var state)) return;

        bool shouldDegrade = HasLongLine(text, threshold);
        if (shouldDegrade == state.IsDegraded) return;

        state.IsDegraded = shouldDegrade;

        if (shouldDegrade)
        {
            // 縮退する直前に元の設定を退避する。
            // こうすることでXAML上の属性の記述順に依存しない。
            state.OriginalWordWrap = editor.WordWrap;
            state.OriginalHighlighting = editor.SyntaxHighlighting;

            editor.WordWrap = false;
            editor.SyntaxHighlighting = null;
        }
        else
        {
            editor.WordWrap = state.OriginalWordWrap;
            editor.SyntaxHighlighting = state.OriginalHighlighting;
        }
    }

    /// <summary>
    /// しきい値を超える長さの行が1つでもあるかを判定します。
    /// 残り長さがしきい値以下になった時点で打ち切るため、
    /// 通常のJSONではごく短いスキャンで済みます（IndexOfはSIMD化されています）。
    /// </summary>
    private static bool HasLongLine(string text, int threshold)
    {
        if (text.Length <= threshold) return false;

        ReadOnlySpan<char> span = text;
        while (true)
        {
            int newline = span.IndexOf('\n');
            if (newline < 0) return span.Length > threshold;
            if (newline > threshold) return true;

            span = span[(newline + 1)..];
            if (span.Length <= threshold) return false;
        }
    }

    #endregion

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

            // editor.Text を読むと全文コピーが発生するため、キャッシュ済みスナップショットと比較する。
            // エディタ起点の変更（TextChanged→SetTextBinding）で呼び戻された場合は
            // 同一インスタンスが返るため、参照比較だけで抜けられる。
            var current = GetCachedText(editor);
            bool isSameContent = ReferenceEquals(current, newText)
                                 || string.Equals(current, newText, StringComparison.Ordinal);

            if (editor.Document != null && !isSameContent)
            {
                // ViewModel起点の変更: エディタへ反映し、各更新をトリガーする。
                // 縮退判定はレイアウトが走る前（この同期ブロック内）に済ませる必要がある。
                ApplyLongLineGuard(editor, newText);
                ApplyTextDifferentially(editor.Document, current, newText);
                SetCachedText(editor, newText);
                editor.TextChanged += TextEditor_TextChanged;

                TriggerTokenUpdate(editor);
                TriggerFoldingUpdate(editor);
            }
            else
            {
                // テキストは既に一致しており、各更新はTextChanged側でトリガー済み。
                // ここで再トリガーするとデバウンスCTSの無駄な生成・キャンセルが毎打鍵発生するためスキップする。
                editor.TextChanged += TextEditor_TextChanged;
            }
        }
    }



    /// <summary>
    /// ドキュメントへテキストを反映します。
    ///
    /// <c>editor.Text = value</c> はドキュメント全体を置換するため、
    /// スクロール位置・折りたたみ状態・Undo履歴が毎回リセットされていました
    /// （Input側で1文字打つたびにFormattedペインが先頭へ跳ぶ原因）。
    /// ここでは共通の先頭・末尾を除いた「実際に変わった範囲」だけを Replace します。
    /// 変更範囲の外にあるアンカー（折りたたみ・キャレット・スクロール）はそのまま維持されます。
    /// </summary>
    private static void ApplyTextDifferentially(TextDocument document, string oldText, string newText)
    {
        // 共通の先頭
        int prefix = oldText.AsSpan().CommonPrefixLength(newText.AsSpan());

        // 共通の末尾（先頭と重ならない範囲まで）
        int maxSuffix = Math.Min(oldText.Length, newText.Length) - prefix;
        int suffix = 0;
        while (suffix < maxSuffix &&
               oldText[oldText.Length - 1 - suffix] == newText[newText.Length - 1 - suffix])
        {
            suffix++;
        }

        // サロゲートペアを分断しないよう境界を1つ内側へ戻す
        if (prefix > 0 && prefix < oldText.Length && char.IsLowSurrogate(oldText[prefix])) prefix--;
        if (suffix > 0 && suffix < oldText.Length && char.IsLowSurrogate(oldText[oldText.Length - suffix])) suffix--;

        int removeLength = oldText.Length - prefix - suffix;
        int insertLength = newText.Length - prefix - suffix;

        if (removeLength <= 0 && insertLength <= 0)
        {
            // 内容が同一（呼び出し元で弾かれているはずだが念のため）
            return;
        }

        // 境界の補正で範囲が不正になった場合は安全側に倒して全置換する
        if (removeLength < 0 || insertLength < 0 || prefix + removeLength > oldText.Length)
        {
            document.Text = newText;
            return;
        }

        document.Replace(prefix, removeLength, newText.Substring(prefix, insertLength));
    }

    private static void TextEditor_TextChanged(object? sender, EventArgs e)
    {
        if (sender is TextEditor editor)
        {
            // 全文の materialize はここでの1回だけに集約し、各トリガーへ使い回す。
            var text = editor.Text;
            SetCachedText(editor, text);
            ApplyLongLineGuard(editor, text);

            SetTextBinding(editor, text);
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

    private static void TriggerDiffUpdate(TextEditor editor)
    {
        if (GetDiffMode(editor) == DiffMode.None) return;

        Debounce(editor, DebounceKind.Diff);
    }

    private static async Task RunDiffUpdateAsync(TextEditor editor, CancellationToken token)
    {
        var diffMode = GetDiffMode(editor);
        if (diffMode == DiffMode.None) return;

        // GetTextBinding は既存の文字列参照を返すだけでコピーは発生しない。
        // フォールバックもキャッシュ済みスナップショットを使い、全文コピーを避ける。
        // デバウンス満了後に読むため、常に最新の内容で比較される。
        var compareText = GetCompareText(editor) ?? string.Empty;
        var currentText = GetTextBinding(editor) ?? GetCachedText(editor);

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
            // 左(Old)は削除行、右(New)は挿入行を強調する
            var wanted = diffMode == DiffMode.Old ? DiffType.Deleted : DiffType.Inserted;

            foreach (var d in diffs)
            {
                if (d.Type == wanted)
                {
                    lines.Add(d.LineIndex + 1); // AvalonEdit is 1-based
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
        Color highlightColor = diffMode == DiffMode.Old
            ? Color.FromArgb(40, 255, 0, 0)  // Faint Red
            : Color.FromArgb(40, 0, 255, 0); // Faint Green

        // Add new renderer
        if (highlightLines.Count > 0)
        {
            layer.Add(new DiffBackgroundRenderer(highlightLines, highlightColor));
        }

        editor.TextArea.TextView.Redraw();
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

    /// <summary>
    /// カーソル位置のJSONパス更新をデバウンスして予約します。
    /// </summary>
    private static void TriggerPathUpdate(TextEditor editor)
    {
        // CurrentPathBinding が設定されていないエディタ（保存ダイアログの差分ビューなど）では、
        // 計算しても書き出す先が無い。全文パースする前にここで打ち切る。
        if (editor.GetValue(CaretHandlerProperty) == null) return;

        // Input / Formatted / Minified の3つが同じ CurrentJsonPath へ TwoWay バインドされているため、
        // 全部で計算すると2つ分は必ず捨てられ、しかも最後に書いた者勝ちで表示が非決定的になる。
        // フォーカスのあるエディタだけが計算する。
        if (!editor.TextArea.IsKeyboardFocusWithin) return;

        Debounce(editor, DebounceKind.Path);
    }

    private static async Task RunPathUpdateAsync(TextEditor editor, CancellationToken token)
    {
        var offset = editor.CaretOffset;
        var text = GetCachedText(editor);

        // 重いパス計算処理はバックグラウンドで実行。
        // UTF-8バイト列は JsonPathHelper 側で文字列インスタンス単位にキャッシュされるため、
        // カーソル移動のたびに全文を再変換することはない。
        var path = await Task.Run(() => JsonPathHelper.GetPathAtOffset(text, offset), token);

        if (token.IsCancellationRequested) return;

        // Back on UI thread
        SetCurrentPathBinding(editor, path);
    }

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
        // CaretStatus も3エディタ共通のVMプロパティのため、フォーカス中のものだけが更新する。
        // （テキストの差し替えでも Caret.PositionChanged は飛ぶので、
        //   ガードしないと非フォーカスのエディタが表示を上書きしてしまう）
        if (!editor.TextArea.IsKeyboardFocusWithin) return;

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
        // トークンはテキストに基づいているため有効なまま（再解析は不要）。
        // マッチ結果のキャッシュだけを作り直してから再描画する。
        InvalidateTransformerRules(editor);
        editor.TextArea.TextView.Redraw();
    }

    private static void OnRulePropertyChanged(TextEditor editor, object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ReplacementRule.Query) or nameof(ReplacementRule.IsEnabled))
        {
            // クエリまたは有効/無効が変わった場合、マッチングを再確認する。トークンは有効。
            InvalidateTransformerRules(editor);
            editor.TextArea.TextView.Redraw();
        }
    }

    /// <summary>
    /// エディタに載っているハイライト用トランスフォーマを取得します（未設置ならnull）。
    /// </summary>
    private static ReplacementRuleHighlightingTransformer? FindTransformer(TextEditor editor)
    {
        return editor.TextArea.TextView.LineTransformers
            .OfType<ReplacementRuleHighlightingTransformer>()
            .FirstOrDefault();
    }

    /// <summary>
    /// ハイライト用トランスフォーマのマッチ結果キャッシュを無効化します。
    /// </summary>
    private static void InvalidateTransformerRules(TextEditor editor)
    {
        FindTransformer(editor)?.InvalidateRules();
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

    /// <summary>
    /// ハイライト用トークンの再計算をデバウンスして予約します。
    /// </summary>
    private static void TriggerTokenUpdate(TextEditor editor)
    {
        // ハイライト用トランスフォーマが載っていないエディタ（保存ダイアログの差分ビューなど）では
        // トークンの行き先が無い。旧実装は全文をパースしてから結果を捨てていたため、
        // 打鍵ごとに無駄な全走査が発生していた。
        if (FindTransformer(editor) == null) return;

        Debounce(editor, DebounceKind.Token);
    }

    private static async Task RunTokenUpdateAsync(TextEditor editor, CancellationToken token)
    {
        var text = GetCachedText(editor);

        // Parse in background
        var tokens = await Task.Run(() => JsonPathHelper.ParseJsonPaths(text), token);

        if (token.IsCancellationRequested) return;

        // Update transformer
        var transformer = FindTransformer(editor);
        if (transformer != null)
        {
            transformer.UpdateTokens(tokens);
            editor.TextArea.TextView.Redraw();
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
                    ApplySearchPanelTextBoxStyle(panel);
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

    /// <summary>
    /// 検索パネル内のTextBoxにのみ適用されるスタイルをパネルのリソースへ登録します。
    /// アプリ全体のTextBox暗黙スタイル(padding 8,6)のままだと、
    /// AvalonEditの検索ボックス(高さ24px固定)で文字の下半分が隠れてしまうため。
    /// </summary>
    private static void ApplySearchPanelTextBoxStyle(SearchPanel panel)
    {
        if (Application.Current?.TryFindResource("SearchPanelTextBoxStyle") is Style style)
        {
            panel.Resources[typeof(TextBox)] = style;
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

    /// <summary>
    /// 折り畳み情報を更新します。
    /// ブレース走査はドキュメントに触れない純粋な文字列処理としてバックグラウンドで実行し、
    /// UIスレッドでは結果の適用のみを行います。
    /// （旧実装は document.GetCharAt を全文字ぶんUIスレッドで回しており、
    ///   大きなJSONで確実にフリーズしていました）
    /// </summary>
    private static void TriggerFoldingUpdate(TextEditor editor)
    {
        if (!GetEnableFolding(editor)) return;

        Debounce(editor, DebounceKind.Folding);
    }

    private static async Task RunFoldingUpdateAsync(TextEditor editor, CancellationToken token)
    {
        if (!_foldingManagers.TryGetValue(editor, out var manager)) return;

        var text = GetCachedText(editor);

        // 重いブレース走査をバックグラウンドで実行
        var foldings = await Task.Run(() => BraceFoldingStrategy.CreateFoldings(text), token);

        if (token.IsCancellationRequested) return;

        // 計算中にドキュメントが変わっていた場合、オフセットが範囲外になり得るため適用しない。
        // （その場合は後続のTriggerFoldingUpdateが最新テキストで再計算する）
        if (editor.Document == null || editor.Document.TextLength != text.Length) return;

        BraceFoldingStrategy.ApplyFoldings(manager, foldings);
    }

    #endregion
}

