using ICSharpCode.AvalonEdit;
using System.Windows;

namespace JsonEditor.Helpers;

public class TextEditorBehavior
{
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
                // Caret position might be lost if we replace text.
                // For simple full-replacement, let's just set it.
                // Ideally, diffing could happen, but for this use-case, full refresh is expected from VM logic.
                editor.Text = newText ?? string.Empty;
            }
            editor.TextChanged += TextEditor_TextChanged;
        }
    }

    private static void TextEditor_TextChanged(object? sender, EventArgs e)
    {
        if (sender is TextEditor editor)
        {
            SetTextBinding(editor, editor.Text);
        }
    }
}
