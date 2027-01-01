using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;

namespace Terminal.Tabs;

/// <summary>
/// IME/keyboard capture implementation detail for <see cref="TerminalTabView"/>.
/// The visible terminal surface owns the user-facing Text/Value automation patterns;
/// exposing this transparent proxy as another Edit control makes accessibility clients
/// report it as the focused document even after focus has moved to a sibling editor.
/// </summary>
/// <remarks>
/// It is a one-paragraph rich text box, not a TextBox, so the composition can flow the way the
/// committed text will: the box spans the whole row, the paragraph's first line is indented to the
/// cursor column, and the text wraps at the right edge onto the next rows. A single-line TextBox
/// had to be pushed left when the composition did not fit, drawing it over the text before the
/// cursor. The IME's candidate window follows this layout, since it is the box's own.
/// </remarks>
internal sealed class TerminalInputTextBox : RichTextBox
{
    private readonly Paragraph _paragraph;

    public TerminalInputTextBox()
    {
        AcceptsReturn = false;
        AcceptsTab = false;
        AllowDrop = false;
        IsDocumentEnabled = false;
        _paragraph = CreateParagraph();
        Document = new FlowDocument(_paragraph) { PagePadding = new Thickness(0) };
    }

    /// <summary>The plain text typed into the proxy (the composition, or text waiting to be sent).</summary>
    public string Text
    {
        get
        {
            string text = new TextRange(Document.ContentStart, Document.ContentEnd).Text;
            // A TextRange over the whole document ends with the last paragraph's break.
            return text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2] : text;
        }
    }

    /// <summary>Character offset of the caret in <see cref="Text"/>.</summary>
    public int CaretIndex => new TextRange(Document.ContentStart, CaretPosition).Text.Length;

    /// <summary>
    /// How far the document's text starts from the box's left edge. RichTextBox keeps a few pixels
    /// of page padding for its caret whatever the document asks for (5px, measured), so the box is
    /// placed that much left of the row it covers.
    /// </summary>
    public double ContentInsetLeft => Document.PagePadding.Left;

    public double ContentInsetRight => Document.PagePadding.Right;

    public void Clear()
    {
        _paragraph.Inlines.Clear();
        if (Document.Blocks.Count != 1 || Document.Blocks.FirstBlock != _paragraph)
        {
            // Nothing should add blocks (Enter and paste are the terminal's), but start clean if so.
            Document.Blocks.Clear();
            Document.Blocks.Add(_paragraph);
        }

        CaretPosition = Document.ContentEnd;
    }

    /// <summary>先頭の <paramref name="length"/> 文字だけを除く。続きの仮入力は生かしたままにする。</summary>
    public void RemoveLeadingText(int length)
    {
        TextPointer? position = Document.ContentStart;
        while (position is not null)
        {
            if (position.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text)
            {
                int run = position.GetTextRunLength(LogicalDirection.Forward);
                if (length <= run)
                {
                    new TextRange(Document.ContentStart, position.GetPositionAtOffset(length)).Text = string.Empty;
                    return;
                }

                length -= run;
            }

            position = position.GetNextContextPosition(LogicalDirection.Forward);
        }
    }

    /// <summary>
    /// Lays the text out on the terminal's grid: rows <paramref name="lineHeight"/> high and
    /// <paramref name="rowWidth"/> wide, the first starting <paramref name="firstLineIndent"/> in.
    /// The box is wider than the row by the content insets; place it <see cref="ContentInsetLeft"/>
    /// left of the row afterwards.
    /// </summary>
    public void LayOutOnGrid(double firstLineIndent, double rowWidth, double lineHeight)
    {
        if (_paragraph.TextIndent != firstLineIndent)
        {
            _paragraph.TextIndent = firstLineIndent;
        }

        if (_paragraph.LineHeight != lineHeight)
        {
            _paragraph.LineHeight = lineHeight;
        }

        // The insets only take their real value at the first layout, so a width worked out before
        // it is short by them; lay out again with the settled insets.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            double insetLeft = ContentInsetLeft;
            double insetRight = ContentInsetRight;
            // Half a pixel of slack: text that exactly fills the last cell must not wrap on rounding.
            Width = Math.Max(2, rowWidth + insetLeft + insetRight + 0.5);
            UpdateLayout();
            if (insetLeft == ContentInsetLeft && insetRight == ContentInsetRight)
            {
                break;
            }
        }
    }

    /// <summary>
    /// The caret's position as (row below the first, x from the content's left edge), read from the
    /// laid-out text. False until the box has been laid out.
    /// </summary>
    public bool TryGetCaretLocation(double lineHeight, out int row, out double x) =>
        TryGetLocation(CaretPosition, lineHeight, out row, out x);

    /// <summary>Where the text ends, as (row below the first, x from the content's left edge).</summary>
    public bool TryGetEndLocation(double lineHeight, out int row, out double x) =>
        TryGetLocation(Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward), lineHeight, out row, out x);

    private bool TryGetLocation(TextPointer? position, double lineHeight, out int row, out double x)
    {
        row = 0;
        x = 0;
        if (position is null || lineHeight <= 0)
        {
            return false;
        }

        Rect rect = position.GetCharacterRect(LogicalDirection.Backward);
        if (rect.IsEmpty || double.IsNaN(rect.X) || double.IsNaN(rect.Y))
        {
            return false;
        }

        // The rect's top sits inside its row (glyph ascent below the line top), never across a row.
        row = Math.Max(0, (int)Math.Floor((rect.Y + 0.5) / lineHeight));
        x = rect.X - ContentInsetLeft;
        return true;
    }

    private static Paragraph CreateParagraph() => new()
    {
        Margin = new Thickness(0),
        Padding = new Thickness(0),
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
    };

    protected override AutomationPeer OnCreateAutomationPeer() => new ProxyAutomationPeer(this);

    private sealed class ProxyAutomationPeer(TerminalInputTextBox owner) : RichTextBoxAutomationPeer(owner)
    {
        protected override bool IsControlElementCore() => false;
        protected override bool IsContentElementCore() => false;
    }
}
