using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Rendering;

namespace JsonEditor.Helpers;

public class DiffBackgroundRenderer : IBackgroundRenderer
{
    private readonly HashSet<int> _highlightLines;
    private readonly Brush _backgroundBrush;
    private readonly Pen _borderPen;

    public KnownLayer Layer => KnownLayer.Background;

    public DiffBackgroundRenderer(IEnumerable<int> highlightLines, Color color)
    {
        _highlightLines = new HashSet<int>(highlightLines);
        _backgroundBrush = new SolidColorBrush(color);
        _backgroundBrush.Freeze();

        // Optional: darken border
        var borderColor = Color.FromArgb((byte)(color.A + 50), (byte)(Math.Max(0, color.R - 50)), (byte)(Math.Max(0, color.G - 50)), (byte)(Math.Max(0, color.B - 50)));
        _borderPen = new Pen(new SolidColorBrush(borderColor), 1);
        _borderPen.Freeze();
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (_highlightLines.Count == 0) return;

        textView.EnsureVisualLines();

        foreach (var visualLine in textView.VisualLines)
        {
            var lineNumber = visualLine.FirstDocumentLine.LineNumber;
            if (_highlightLines.Contains(lineNumber))
            {
                var start = visualLine.FirstDocumentLine.Offset;
                var end = visualLine.LastDocumentLine.EndOffset;
                var segment = new SimpleSegment { Offset = start, Length = end - start };
                
                foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, segment))
                {
                    drawingContext.DrawRectangle(_backgroundBrush, null, new Rect(rect.Location, new Size(textView.ActualWidth, rect.Height)));
                }
            }
        }
    }

    private class SimpleSegment : ICSharpCode.AvalonEdit.Document.ISegment
    {
        public int Offset { get; set; }
        public int Length { get; set; }
        public int EndOffset => Offset + Length;
    }
}
