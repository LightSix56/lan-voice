using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using LanVoice.Core.Protocol;

namespace LanVoice.App.Controls;

/// <summary>
/// Read-only, selectable chat text with Discord-style formatting, clickable links,
/// highlighted @mentions and click-to-reveal spoilers.
/// </summary>
public sealed class MarkupTextView : RichTextBox
{
    private static readonly FontFamily MonoFont = new("Consolas, Cascadia Mono, Courier New");
    private static readonly Brush CodeBackground = Frozen(Color.FromRgb(0x2B, 0x2D, 0x31));
    private static readonly Brush CodeBorder = Frozen(Color.FromRgb(0x1E, 0x1F, 0x22));
    private static readonly Brush MentionBackground = Frozen(Color.FromArgb(0x55, 0x58, 0x65, 0xF2));
    private static readonly Brush MentionForeground = Frozen(Color.FromRgb(0xC9, 0xCD, 0xFB));
    private static readonly Brush LinkForeground = Frozen(Color.FromRgb(0x00, 0xA8, 0xFC));
    private static readonly Brush SpoilerBrush = Frozen(Color.FromRgb(0x3A, 0x3F, 0x4B));

    public static readonly DependencyProperty MarkupProperty = DependencyProperty.Register(
        nameof(Markup), typeof(string), typeof(MarkupTextView), new PropertyMetadata("", (d, _) => ((MarkupTextView)d).Rebuild()));

    public static readonly DependencyProperty MentionNamesProperty = DependencyProperty.Register(
        nameof(MentionNames), typeof(IEnumerable<string>), typeof(MarkupTextView), new PropertyMetadata(null, (d, _) => ((MarkupTextView)d).Rebuild()));

    public MarkupTextView()
    {
        IsReadOnly = true;
        IsDocumentEnabled = true;
        IsTabStop = false;
        BorderThickness = new Thickness(0);
        Background = Brushes.Transparent;
        Padding = new Thickness(0);
        Cursor = Cursors.Arrow;
        CaretBrush = Brushes.Transparent;
        FocusVisualStyle = null;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Document = new FlowDocument { PagePadding = new Thickness(0) };
    }

    public string Markup
    {
        get => (string)GetValue(MarkupProperty);
        set => SetValue(MarkupProperty, value);
    }

    public IEnumerable<string>? MentionNames
    {
        get => (IEnumerable<string>?)GetValue(MentionNamesProperty);
        set => SetValue(MentionNamesProperty, value);
    }

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private void Rebuild()
    {
        var paragraph = new Paragraph { Margin = new Thickness(0), LineHeight = double.NaN };
        foreach (var span in ChatMarkup.Parse(Markup, MentionNames))
            paragraph.Inlines.Add(CreateInline(span));

        var doc = new FlowDocument(paragraph)
        {
            PagePadding = new Thickness(0),
            FontFamily = FontFamily,
            FontSize = FontSize,
            Foreground = Foreground,
            TextAlignment = TextAlignment.Left
        };
        Document = doc;
    }

    private Inline CreateInline(MarkupSpan span)
    {
        switch (span.Kind)
        {
            case MarkupKind.Bold:
                return new Bold(new Run(span.Text));
            case MarkupKind.Italic:
                return new Italic(new Run(span.Text));
            case MarkupKind.Underline:
                return new Underline(new Run(span.Text));
            case MarkupKind.Strike:
                return new Run(span.Text) { TextDecorations = TextDecorations.Strikethrough };
            case MarkupKind.Code:
                return new Run(span.Text) { FontFamily = MonoFont, Background = CodeBackground, FontSize = FontSize * 0.92 };
            case MarkupKind.CodeBlock:
                var box = new TextBox
                {
                    Text = span.Text,
                    IsReadOnly = true,
                    FontFamily = MonoFont,
                    FontSize = FontSize * 0.92,
                    Background = CodeBackground,
                    BorderBrush = CodeBorder,
                    BorderThickness = new Thickness(1),
                    Foreground = Foreground,
                    Padding = new Thickness(8, 6, 8, 6),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 4),
                    MinWidth = 220
                };
                return new InlineUIContainer(box) { BaselineAlignment = BaselineAlignment.Bottom };
            case MarkupKind.Spoiler:
                var spoiler = new Run(span.Text) { Background = SpoilerBrush, Foreground = SpoilerBrush, Cursor = Cursors.Hand, ToolTip = "Нажмите, чтобы показать" };
                spoiler.MouseLeftButtonDown += (_, e) =>
                {
                    spoiler.Foreground = Foreground;
                    spoiler.Background = CodeBackground;
                    spoiler.Cursor = null;
                    spoiler.ToolTip = null;
                    e.Handled = true;
                };
                return spoiler;
            case MarkupKind.Link:
                var link = new Hyperlink(new Run(span.Text)) { Foreground = LinkForeground, Cursor = Cursors.Hand, ToolTip = span.Text };
                if (Uri.TryCreate(span.Text, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    link.NavigateUri = uri;
                    link.RequestNavigate += (_, e) =>
                    {
                        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
                        catch { /* no browser */ }
                        e.Handled = true;
                    };
                }
                return link;
            case MarkupKind.Mention:
                return new Run(span.Text) { Background = MentionBackground, Foreground = MentionForeground, FontWeight = FontWeights.SemiBold };
            default:
                return new Run(span.Text);
        }
    }
}
