using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Rendering;
using JsonEditor.Models;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;

namespace JsonEditor.Helpers;

public class TextEditorBehavior
{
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
            
            // Notify transformer that text changed to invalidate cache if needed, 
            // though Transformer logic currently checks text equality.
            // But we should trigger a redraw to ensure highlights update if text changes drastically.
            editor.TextArea.TextView.Redraw();
        }
    }



    private static void TextEditor_TextChanged(object? sender, EventArgs e)
    {
        if (sender is TextEditor editor)
        {
            SetTextBinding(editor, editor.Text);
            // Also update path when text changes as structure might change
            UpdateCurrentPath(editor);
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
                EventHandler newHandler = (s, args) => UpdateCurrentPath(editor);
                
                editor.TextArea.Caret.PositionChanged += newHandler;
                editor.SetValue(CaretHandlerProperty, newHandler);
            }
        }
    }

    private static void UpdateCurrentPath(TextEditor editor)
    {
        try
        {
            var offset = editor.CaretOffset;
            var text = editor.Text;
            var path = JsonPathHelper.GetPathAtOffset(text, offset);
            SetCurrentPathBinding(editor, path);
        }
        catch
        {
            // Ignore errors during editing
        }
    }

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
        
        InvalidateAndRedraw(editor);
    }

    private static void OnRulePropertyChanged(TextEditor editor, object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ReplacementRule.Query))
        {
            InvalidateAndRedraw(editor);
        }
    }

    private static void InstallTransformer(TextEditor editor, ObservableCollection<ReplacementRule> rules)
    {
        var transformer = new ReplacementRuleHighlightingTransformer(rules);
        editor.TextArea.TextView.LineTransformers.Add(transformer);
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

    private static void InvalidateAndRedraw(TextEditor editor)
    {
        var transformer = editor.TextArea.TextView.LineTransformers
            .OfType<ReplacementRuleHighlightingTransformer>()
            .FirstOrDefault();
            
        // Transformer checks text, but we need to tell it to re-evaluate logic because rules changed.
        // The implementation we wrote checks rules on every line colorize, so just Redraw is enough
        // provided we don't need to invalidate cache if TEXT didn't change.
        // Wait, if TEXT didn't change, the transformer reuses cached tokens (good),
        // and re-runs matching against NEW rules. So we just need Redraw.
        
        editor.TextArea.TextView.Redraw();
    }

    #endregion
}
