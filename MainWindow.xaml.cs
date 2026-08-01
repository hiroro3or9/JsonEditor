using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;

namespace JsonEditor;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        var viewModel = new ViewModels.MainViewModel();
        DataContext = viewModel;

        viewModel.CaretJumpRequested += OnCaretJumpRequested;

        // 構文エラーバナーは入力中に出すと点滅してうるさいため、
        // エディタのフォーカスアウト時に表示を許可する（LostFocusはTextAreaからバブルしてくる）
        InputEditor.LostFocus += (_, _) => viewModel.NotifyEditorLostFocus();
        FormattedEditor.LostFocus += (_, _) => viewModel.NotifyEditorLostFocus();

        // プリセットの「Save as…」を開いたら、そのまま名前を打てるようフォーカスを移す。
        // 表示直後はまだレイアウトが完了していないため、入力可能になる優先度まで待ってから当てる。
        PresetNameBox.IsVisibleChanged += (_, _) =>
        {
            if (!PresetNameBox.IsVisible) return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                PresetNameBox.Focus();
                PresetNameBox.SelectAll();
            }), System.Windows.Threading.DispatcherPriority.Input);
        };

        // ファイルのドラッグ&ドロップ読み込み。
        // AvalonEditはテキストD&Dを自前処理するため、Preview(トンネル)イベントで
        // FileDropのみ先取りする。
        PreviewDragOver += OnPreviewDragOver;
        PreviewDrop += OnPreviewDrop;

        CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand, OnCloseWindow));
        CommandBindings.Add(new CommandBinding(SystemCommands.MaximizeWindowCommand, OnMaximizeWindow, OnCanResizeWindow));
        CommandBindings.Add(new CommandBinding(SystemCommands.MinimizeWindowCommand, OnMinimizeWindow, OnCanMinimizeWindow));
        CommandBindings.Add(new CommandBinding(SystemCommands.RestoreWindowCommand, OnRestoreWindow, OnCanResizeWindow));
    }

    private void OnCanResizeWindow(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = this.ResizeMode == ResizeMode.CanResize || this.ResizeMode == ResizeMode.CanResizeWithGrip;
    }

    private void OnCanMinimizeWindow(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = this.ResizeMode != ResizeMode.NoResize;
    }

    private void OnCloseWindow(object target, ExecutedRoutedEventArgs e)
    {
        SystemCommands.CloseWindow(this);
    }

    private void OnMaximizeWindow(object target, ExecutedRoutedEventArgs e)
    {
        if (this.WindowState == WindowState.Maximized)
        {
            SystemCommands.RestoreWindow(this);
        }
        else
        {
            SystemCommands.MaximizeWindow(this);
        }
    }

    private void OnMinimizeWindow(object target, ExecutedRoutedEventArgs e)
    {
        SystemCommands.MinimizeWindow(this);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwndSource = (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(this);
        hwndSource.AddHook(HookProc);

        ApplyDwmWindowDecorations(hwndSource.Handle);
    }

    /// <summary>
    /// 角丸とドロップシャドウをOS(DWM)に任せます。
    /// 以前のAllowsTransparency+透明マージン方式は、見た目の縁と実際のウィンドウ端が
    /// ずれてリサイズしづらい問題があったため、ウィンドウ端＝見た目の縁とし装飾はDWMで行う。
    /// Windows 10など未対応OSでは呼び出しが失敗するだけで害はない（角が直角になるのみ）。
    /// </summary>
    private static void ApplyDwmWindowDecorations(IntPtr hwnd)
    {
        try
        {
            // Windows 11: 角丸 (DWMWCP_ROUND)。角丸適用時はDWMが影も描画する。
            int cornerPreference = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPreference, sizeof(int));
        }
        catch
        {
            // dwmapi が利用できない環境では無視
        }
    }

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [System.Runtime.InteropServices.DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private IntPtr HookProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_GETMINMAXINFO)
        {
            // システムにウィンドウの最小・最大サイズを通知する。
            // WPFのデフォルト実装は、WindowStyle=None かつ AllowsTransparency=True の場合、
            // セカンダリモニタでの最大化やタスクバーがある環境で正しく動作しないことがあるため。
            
            MINMAXINFO mmi = (MINMAXINFO)System.Runtime.InteropServices.Marshal.PtrToStructure(lParam, typeof(MINMAXINFO))!;

            // ウィンドウが現在配置されているモニタを取得
            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);

            if (monitor != IntPtr.Zero)
            {
                MONITORINFO monitorInfo = new MONITORINFO();
                monitorInfo.cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(MONITORINFO));

                GetMonitorInfo(monitor, ref monitorInfo);

                RECT rcWorkArea = monitorInfo.rcWork;
                RECT rcMonitorArea = monitorInfo.rcMonitor;

                // 最大化サイズをワークエリア（タスクバーを除いた領域）のサイズに設定
                mmi.ptMaxPosition.x = Math.Abs(rcWorkArea.left - rcMonitorArea.left);
                mmi.ptMaxPosition.y = Math.Abs(rcWorkArea.top - rcMonitorArea.top);
                mmi.ptMaxSize.x = Math.Abs(rcWorkArea.right - rcWorkArea.left);
                mmi.ptMaxSize.y = Math.Abs(rcWorkArea.bottom - rcWorkArea.top);

                // 必要であれば最小トラッキングサイズも設定可能（オプション）
                // mmi.ptMinTrackSize.x = (int)this.MinWidth;
                // mmi.ptMinTrackSize.y = (int)this.MinHeight;
            }

            System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, lParam, true);
            handled = true;
        }

        return IntPtr.Zero;
    }

    #region Win32 API Definitions

    private const int WM_GETMINMAXINFO = 0x0024;
    private const int MONITOR_DEFAULTTONEAREST = 0x00000002;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr handle, int flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT
    {
        public int left;
        public int top;
        public int right;
        public int bottom;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    #endregion

    private void OnRestoreWindow(object target, ExecutedRoutedEventArgs e)
    {
        SystemCommands.RestoreWindow(this);
    }

    /// <summary>
    /// エラーバナークリック時に、エラー発生元エディタの該当位置へカーソルを移動します。
    /// </summary>
    private void OnCaretJumpRequested(object? sender, ViewModels.CaretJumpRequestedEventArgs e)
    {
        var editor = e.Target == ViewModels.EditorTarget.Formatted ? FormattedEditor : InputEditor;
        if (editor.Document == null) return;

        var line = Math.Clamp(e.Line, 1, editor.Document.LineCount);
        var docLine = editor.Document.GetLineByNumber(line);
        // BytePositionInLine由来のため、マルチバイト文字を含む行では近似値になる
        var column = Math.Clamp(e.Column, 1, docLine.Length + 1);

        editor.TextArea.Caret.Line = line;
        editor.TextArea.Caret.Column = column;
        editor.ScrollTo(line, column);
        editor.Focus();
    }

    // ===== Formatted / Minified ペインの折りたたみ =====
    // GridSplitterがColumnDefinition.Widthを直接書き換えるため、
    // バインディングではなくコードビハインドで幅を退避/復元する。

    private const double PaneMinWidth = 150;
    private const double SpacerWidth = 15;

    private bool _isFormattedCollapsed;
    private bool _isMinifiedCollapsed;
    private GridLength _savedFormattedWidth = new(1, GridUnitType.Star);
    private GridLength _savedMinifiedWidth = new(1, GridUnitType.Star);

    private void OnCollapseFormattedClick(object sender, RoutedEventArgs e)
    {
        _savedFormattedWidth = FormattedCol.Width;
        _isFormattedCollapsed = true;
        UpdatePaneLayout();
    }

    private void OnExpandFormattedClick(object sender, RoutedEventArgs e)
    {
        _isFormattedCollapsed = false;
        UpdatePaneLayout();
    }

    private void OnCollapseMinifiedClick(object sender, RoutedEventArgs e)
    {
        _savedMinifiedWidth = MinifiedCol.Width;
        _isMinifiedCollapsed = true;
        UpdatePaneLayout();
    }

    private void OnExpandMinifiedClick(object sender, RoutedEventArgs e)
    {
        _isMinifiedCollapsed = false;
        UpdatePaneLayout();
    }

    /// <summary>
    /// 折りたたみ状態に応じて列幅・可視性をまとめて更新します。
    /// 折りたたまれたペインに隣接するGridSplitterは誤動作を防ぐため非表示にします。
    /// </summary>
    private void UpdatePaneLayout()
    {
        ApplyPaneState(_isFormattedCollapsed, FormattedCol, FormattedSpacerCol, _savedFormattedWidth,
                       FormattedHeader, FormattedCard, FormattedRestoreStrip);
        ApplyPaneState(_isMinifiedCollapsed, MinifiedCol, MinifiedSpacerCol, _savedMinifiedWidth,
                       MinifiedHeader, MinifiedCard, MinifiedRestoreStrip);

        // FormattedSplitterはInput/Formatted間、MinifiedSplitterはFormatted/Minified間を担当。
        // Formatted折りたたみ中はどちらも対象列がAuto幅になるため両方無効化する。
        FormattedSplitter.Visibility = _isFormattedCollapsed ? Visibility.Collapsed : Visibility.Visible;
        MinifiedSplitter.Visibility = (_isFormattedCollapsed || _isMinifiedCollapsed)
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private static void ApplyPaneState(bool collapsed, ColumnDefinition col, ColumnDefinition spacerCol,
        GridLength savedWidth, UIElement header, UIElement card, UIElement restoreStrip)
    {
        if (collapsed)
        {
            col.MinWidth = 0;
            col.Width = GridLength.Auto;
            spacerCol.Width = new GridLength(0);
            header.Visibility = Visibility.Collapsed;
            card.Visibility = Visibility.Collapsed;
            restoreStrip.Visibility = Visibility.Visible;
        }
        else
        {
            col.MinWidth = PaneMinWidth;
            col.Width = savedWidth;
            spacerCol.Width = new GridLength(SpacerWidth);
            header.Visibility = Visibility.Visible;
            card.Visibility = Visibility.Visible;
            restoreStrip.Visibility = Visibility.Collapsed;
        }
    }

    private void OnPreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private async void OnPreviewDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            e.Handled = true;
            if (DataContext is ViewModels.MainViewModel vm)
            {
                await vm.LoadFileAsync(files[0]);
            }
        }
    }
}