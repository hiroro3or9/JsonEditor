using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Rendering;
using JsonEditor.Models;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;

namespace JsonEditor.Helpers;

public class TextEditorBehavior
{
    // Store CancellationTokenSources for each editor instance
    private static readonly ConditionalWeakTable<TextEditor, CancellationTokenSource> _tokenParseCts = new();
    private static readonly ConditionalWeakTable<TextEditor, CancellationTokenSource> _pathUpdateCts = new();
    private static readonly ConditionalWeakTable<TextEditor, CancellationTokenSource> _foldingUpdateCts = new();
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
            editor.TextChanged -= TextEditor_TextChanged;
            var newText = (string)e.NewValue;
            if (editor.Document != null && editor.Text != newText)
            {
                editor.Text = newText ?? string.Empty;
            }
            editor.TextChanged += TextEditor_TextChanged;
            
            TriggerTokenUpdate(editor);
            TriggerFoldingUpdate(editor);
        }
    }



    private static void TextEditor_TextChanged(object? sender, EventArgs e)
    {
        if (sender is TextEditor editor)
        {
            SetTextBinding(editor, editor.Text);
            // Also update path when text changes as structure might change
            // Debounce path update as well
            TriggerPathUpdate(editor);
            TriggerTokenUpdate(editor);
            TriggerFoldingUpdate(editor);
        }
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
            // Event handler registration
            // We only want to register the handler once when the behavior is attached.
            // Since this callback also fires when the path changes (due to TwoWay binding or SetValue),
            // we must check if the handler is already registered.
            
            var existingHandler = (EventHandler)editor.GetValue(CaretHandlerProperty);
            if (existingHandler == null)
            {
                // Define handler capturing editor
                EventHandler newHandler = (s, args) => TriggerPathUpdate(editor);
                
                editor.TextArea.Caret.PositionChanged += newHandler;
                editor.SetValue(CaretHandlerProperty, newHandler);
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

            // Run heavy path calc in background? 
            // GetPathAtOffset uses Encoding.UTF8.GetBytes which might be heavy for large strings.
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

    #region ReplacementRules

    // Key to store the transformer in the editor's Tag or a private attached property could work,
    // but simply finding it in TextArea.TextView.LineTransformers is cleaner.
    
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

    private static void OnReplacementRulesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextEditor editor)
        {
            var oldRules = e.OldValue as ObservableCollection<ReplacementRule>;
            var newRules = e.NewValue as ObservableCollection<ReplacementRule>;
            
            // Remove old listeners/transformer
            RemoveTransformer(editor);

            if (oldRules != null)
            {
                oldRules.CollectionChanged -= (s, args) => OnRulesCollectionChanged(editor, s, args);
                foreach (var rule in oldRules)
                {
                    rule.PropertyChanged -= (s, args) => OnRulePropertyChanged(editor, s, args);
                }
            }

            // Add new listeners/transformer
            if (newRules != null)
            {
                InstallTransformer(editor, newRules);
                newRules.CollectionChanged += (s, args) => OnRulesCollectionChanged(editor, s, args);
                
                // Subscribe to existing items
                foreach (var rule in newRules)
                {
                    rule.PropertyChanged += (s, args) => OnRulePropertyChanged(editor, s, args);
                }
            }
        }
    }

    private static void OnRulesCollectionChanged(TextEditor editor, object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null)
        {
            foreach (ReplacementRule item in e.NewItems)
            {
                item.PropertyChanged += (s, args) => OnRulePropertyChanged(editor, s, args);
            }
        }
        if (e.OldItems != null)
        {
            foreach (ReplacementRule item in e.OldItems)
            {
                item.PropertyChanged -= (s, args) => OnRulePropertyChanged(editor, s, args);
            }
        }
        
        // Rules changed, we should re-highlight. 
        // Logic in Transformer is: if rules changed, we need to redraw.
        // The tokens are based on TEXT, so they are still valid.
        // We just need to trigger Redraw.
        editor.TextArea.TextView.Redraw();
    }

    private static void OnRulePropertyChanged(TextEditor editor, object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ReplacementRule.Query))
        {
             // Query changed, re-check matches. Tokens still valid.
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

