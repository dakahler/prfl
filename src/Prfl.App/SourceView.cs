using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;

namespace Prfl.App;

/// <summary>What the columns beside a line of code show. The shares are from 0 to 1.</summary>
public sealed record LineShare(double Self, double Total, string Tip);

/// <summary>Source code with the time spent on each line beside it.</summary>
public sealed class SourceView : TextEditor
{
    public static readonly StyledProperty<string?> CodeProperty = AvaloniaProperty.Register<SourceView, string?>(nameof(Code));
    public static readonly StyledProperty<IReadOnlyDictionary<int, LineShare>?> SharesProperty =
        AvaloniaProperty.Register<SourceView, IReadOnlyDictionary<int, LineShare>?>(nameof(Shares));

    private readonly ShareMargin _margin;

    public SourceView()
    {
        IsReadOnly = true;
        ShowLineNumbers = true;
        FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace");
        FontSize = 12;
        Options.EnableHyperlinks = false;
        Options.EnableEmailHyperlinks = false;
        Options.AllowScrollBelowDocument = false;
        _margin = new ShareMargin(this);
        TextArea.LeftMargins.Insert(0, _margin);
        TextArea.TextView.BackgroundRenderers.Add(new HeatRenderer(this));
        TextArea.DoubleTapped += OnDoubleTapped;
        ActualThemeVariantChanged += (_, _) => Redraw();
    }

    protected override Type StyleKeyOverride => typeof(TextEditor);

    public string? Code { get => GetValue(CodeProperty); set => SetValue(CodeProperty, value); }
    public IReadOnlyDictionary<int, LineShare>? Shares { get => GetValue(SharesProperty); set => SetValue(SharesProperty, value); }

    /// <summary>A line was double-clicked.</summary>
    public event Action<int>? LineOpened;

    public void ShowLine(int line) =>
        // The editor can only scroll once it has been laid out.
        Dispatcher.UIThread.Post(() =>
        {
            if (line < 1 || line > Document.LineCount) return;
            TextArea.Caret.Line = line;
            TextArea.Caret.Column = 1;
            UpdateLayout();
            ScrollTo(line, 1);
        }, DispatcherPriority.Background);

    /// <summary>TextEditor's own ScrollToVerticalOffset does nothing.</summary>
    public void ScrollDownTo(double offset)
    {
        if (this.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } viewer) viewer.Offset = viewer.Offset.WithY(offset);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CodeProperty) Text = Code ?? "";
        if (change.Property == SharesProperty) Redraw();
    }

    private void Redraw()
    {
        _margin?.InvalidateVisual();
        TextArea.TextView.InvalidateLayer(KnownLayer.Background);
    }

    private void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        var view = TextArea.TextView;
        if (view.GetVisualLineFromVisualTop(e.GetPosition(view).Y + view.VerticalOffset) is { } line)
            LineOpened?.Invoke(line.FirstDocumentLine.LineNumber);
    }

    private IBrush Brush(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : Brushes.Gray;

    /// <summary>The columns with percentages, to the left of the line numbers.</summary>
    private sealed class ShareMargin(SourceView owner) : AbstractMargin
    {
        private const double ColumnWidth = 52;
        private int _tipLine;

        protected override Size MeasureOverride(Size availableSize) => new(2 * ColumnWidth + 8, 0);

        protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
        {
            if (oldTextView is not null) oldTextView.VisualLinesChanged -= OnLinesChanged;
            base.OnTextViewChanged(oldTextView, newTextView);
            if (newTextView is not null) newTextView.VisualLinesChanged += OnLinesChanged;
            InvalidateVisual();
        }

        private void OnLinesChanged(object? sender, EventArgs e) => InvalidateVisual();

        public override void Render(DrawingContext context)
        {
            // Without a background, the pointer doesn't notice the empty parts.
            context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
            if (TextView is not { VisualLinesValid: true } view || owner.Shares is not { } shares) return;
            foreach (var line in view.VisualLines)
            {
                if (!shares.TryGetValue(line.FirstDocumentLine.LineNumber, out var share)) continue;
                var y = line.VisualTop - view.VerticalOffset;
                Draw(share.Self, ColumnWidth, y);
                Draw(share.Total, 2 * ColumnWidth, y);
            }

            void Draw(double value, double right, double y)
            {
                if (value <= 0) return;
                var text = new FormattedText(value < 0.0005 ? "<0.1%" : $"{100 * value:0.0}%", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    Typeface.Default, 11, owner.Brush(value >= 0.1 ? "InkBrush" : "MutedInkBrush"));
                context.DrawText(text, new Point(right - text.Width, y + (view.DefaultLineHeight - text.Height) / 2));
            }
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var line = TextView?.GetVisualLineFromVisualTop(e.GetPosition(this).Y + TextView.VerticalOffset)?.FirstDocumentLine.LineNumber ?? 0;
            if (line == _tipLine) return;
            _tipLine = line;
            ToolTip.SetIsOpen(this, false);
            ToolTip.SetTip(this, owner.Shares?.GetValueOrDefault(line)?.Tip);
        }
    }

    /// <summary>Shades lines by their share of the time.</summary>
    private sealed class HeatRenderer(SourceView owner) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView textView, DrawingContext context)
        {
            if (!textView.VisualLinesValid || owner.Shares is not { } shares) return;
            foreach (var line in textView.VisualLines)
            {
                if (!shares.TryGetValue(line.FirstDocumentLine.LineNumber, out var share)) continue;
                using (context.PushOpacity(0.06 + 0.3 * Math.Clamp(share.Total, 0, 1)))
                    context.FillRectangle(owner.Brush("HighlightBrush"), new Rect(0, line.VisualTop - textView.VerticalOffset, textView.Bounds.Width, line.Height));
            }
        }
    }
}
