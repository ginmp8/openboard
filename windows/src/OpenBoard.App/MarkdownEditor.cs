using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OpenBoard.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace OpenBoard.App;

public sealed class MarkdownEditor
{
    private const string BodyFont = "Segoe UI Variable Text, Segoe UI";
    private const double BodySize = 14;

    private readonly MainWindow shell;
    private readonly Grid root = new();
    private readonly RichEditBox box = new()
    {
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        IsSpellCheckEnabled = true,
        DisabledFormattingAccelerators = DisabledFormattingAccelerators.All,
        ClipboardCopyFormat = RichEditClipboardFormat.PlainText,
        Padding = new Thickness(10, 8, 10, 8),
    };
    private readonly Border preview = new() { Padding = new Thickness(11, 9, 11, 9), CornerRadius = new CornerRadius(4), MinHeight = 34 };
    private readonly List<(string Text, int Start, int Length)> undo = new();
    private readonly List<(string Text, int Start, int Length)> redo = new();
    private string text = "";
    private bool styling;
    private bool editing;
    private int activeFrom = -1, activeTo = -1;
    private DateTime lastTyping;

    public event Action? Changed;
    public event Action? FocusLost;

    public FrameworkElement Element => root;
    public bool IsFocused => editing && box.FocusState != FocusState.Unfocused;

    public string Placeholder
    {
        get => box.PlaceholderText;
        set => box.PlaceholderText = value;
    }

    public double MinEditorHeight
    {
        get => box.MinHeight;
        set
        {
            box.MinHeight = value;
            preview.MinHeight = value;
        }
    }

    public MarkdownEditor(MainWindow shell)
    {
        this.shell = shell;
        root.Children.Add(preview);
        root.Children.Add(box);
        box.Document.UndoLimit = 0;
        box.TextChanged += (_, _) => OnTextChanged();
        box.SelectionChanged += (_, _) =>
        {
            if (!styling) RestyleIfCaretMoved();
        };
        box.GotFocus += (_, _) =>
        {
            editing = true;
            Restyle(force: true);
        };
        box.LostFocus += (_, _) =>
        {
            if (box.FocusState != FocusState.Unfocused) return;
            editing = false;
            ShowMode();
            FocusLost?.Invoke();
        };
        box.Paste += OnPaste;
        box.PreviewKeyDown += OnKeyDown;
        preview.Tapped += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && IsInteractive(source)) return;
            BeginEditing();
        };
        preview.PointerEntered += (_, _) => preview.Background = Ui.SubtleSecondary;
        preview.PointerExited += (_, _) => preview.Background = Ui.Transparent;
        ShowMode();
    }

    public string Text
    {
        get => text;
        set
        {
            var normalized = value ?? "";
            if (normalized == text && (editing || preview.Child is not null)) return;
            text = normalized;
            undo.Clear();
            redo.Clear();
            SetBoxText(text, text.Length, 0);
            ShowMode();
        }
    }


    public void RefreshTheme()
    {
        if (editing || text.Length == 0) Restyle(force: true);
        else RenderPreview();
    }

    private void ShowMode()
    {
        var showsEditor = editing || text.Length == 0;
        box.Opacity = showsEditor ? 1 : 0;
        box.IsHitTestVisible = showsEditor;
        box.IsTabStop = true;
        preview.Visibility = showsEditor ? Visibility.Collapsed : Visibility.Visible;
        if (!showsEditor) RenderPreview();
        else Restyle(force: true);
    }

    private void BeginEditing()
    {
        editing = true;
        ShowMode();
        box.Focus(FocusState.Pointer);
        box.Document.Selection.SetRange(text.Length, text.Length);
    }

    private static bool IsInteractive(DependencyObject source)
    {
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase or CheckBox) return true;
            if (node is Border { Tag: "preview" }) return false;
        }
        return false;
    }


    private string BoxText()
    {
        box.Document.GetText(TextGetOptions.None, out var raw);
        if (raw.EndsWith('\r')) raw = raw[..^1];
        return raw.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    private void SetBoxText(string value, int start, int length)
    {
        styling = true;
        try
        {
            box.Document.SetText(TextSetOptions.None, value);
            box.Document.Selection.SetRange(start, start + length);
        }
        finally
        {
            styling = false;
        }
        activeFrom = activeTo = -1;
        Restyle(force: true);
    }

    private void OnTextChanged()
    {
        if (styling) return;
        var current = BoxText();
        if (current == text) return;
        var now = DateTime.UtcNow;
        if (undo.Count == 0 || now - lastTyping > TimeSpan.FromSeconds(1)) Remember(undo, text);
        lastTyping = now;
        redo.Clear();
        text = current;
        activeFrom = activeTo = -1;
        Restyle(force: true);
        Changed?.Invoke();
    }

    private void Remember(List<(string, int, int)> stack, string value)
    {
        var selection = box.Document.Selection;
        stack.Add((value, Math.Min(selection.StartPosition, value.Length), 0));
        if (stack.Count > 200) stack.RemoveAt(0);
    }

    private void Replace(string value, int start, int length)
    {
        Remember(undo, text);
        redo.Clear();
        lastTyping = DateTime.MinValue;
        text = value;
        SetBoxText(value, start, length);
        Changed?.Invoke();
    }

    private void Step(List<(string Text, int Start, int Length)> from, List<(string Text, int Start, int Length)> to)
    {
        if (from.Count == 0) return;
        var (value, start, length) = from[^1];
        from.RemoveAt(from.Count - 1);
        Remember(to, text);
        text = value;
        lastTyping = DateTime.MinValue;
        SetBoxText(value, Math.Min(start, value.Length), length);
        Changed?.Invoke();
    }

    private async void OnPaste(object sender, TextControlPasteEventArgs e)
    {
        e.Handled = true;
        var content = Clipboard.GetContent();
        if (!content.Contains(StandardDataFormats.Text)) return;
        var pasted = (await content.GetTextAsync()).Replace("\r\n", "\n").Replace('\r', '\n');
        var selection = box.Document.Selection;
        var start = Math.Min(selection.StartPosition, text.Length);
        var end = Math.Min(selection.EndPosition, text.Length);
        Replace(text[..start] + pasted + text[end..], start + pasted.Length, 0);
    }

    private static bool IsDown(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = IsDown(VirtualKey.Control);
        var shift = IsDown(VirtualKey.Shift);
        if (!ctrl || IsDown(VirtualKey.Menu)) return;
        var selection = box.Document.Selection;
        var start = Math.Min(selection.StartPosition, text.Length);
        var length = Math.Min(selection.EndPosition, text.Length) - start;
        switch (e.Key)
        {
            case VirtualKey.B:
            case VirtualKey.I:
                var wrapped = MarkdownStyler.Wrap(text, start, length, e.Key == VirtualKey.B ? "**" : "*");
                Replace(wrapped.Text, wrapped.SelectionStart, wrapped.SelectionLength);
                e.Handled = true;
                break;
            case VirtualKey.Z when !shift:
                Step(undo, redo);
                e.Handled = true;
                break;
            case VirtualKey.Y:
            case VirtualKey.Z when shift:
                Step(redo, undo);
                e.Handled = true;
                break;
            case VirtualKey.U:
                e.Handled = true;
                break;
        }
    }


    private (int From, int To) ActiveLines()
    {
        var selection = box.Document.Selection;
        var start = Math.Min(selection.StartPosition, text.Length);
        var end = Math.Min(selection.EndPosition, text.Length);
        var from = text.LastIndexOf('\n', Math.Max(0, start - 1)) + 1;
        if (start == 0) from = 0;
        var to = text.IndexOf('\n', end);
        return (from, to < 0 ? text.Length : to);
    }

    private void RestyleIfCaretMoved()
    {
        var (from, to) = ActiveLines();
        if (from == activeFrom && to == activeTo) return;
        Restyle(force: true);
    }

    private static Color ColorOf(MdColor color) => color switch
    {
        MdColor.Secondary => ((SolidColorBrush)Ui.TextSecondary).Color,
        MdColor.Tertiary => ((SolidColorBrush)Ui.TextTertiary).Color,
        MdColor.Accent or MdColor.Link => ((SolidColorBrush)Ui.AccentText).Color,
        MdColor.Purple => Ui.Token("purple"),
        MdColor.Pink => Ui.Token("pink"),
        MdColor.Teal => Ui.Token("teal"),
        MdColor.Blue => Ui.Token("blue"),
        MdColor.Orange => Ui.Token("orange"),
        _ => Ui.Token("red"),
    };

    private static Brush BrushOf(MdColor color) => Ui.Solid(ColorOf(color));

    private void Restyle(bool force)
    {
        if (!force) return;
        var document = box.Document;
        styling = true;
        try
        {
            var selection = document.Selection;
            var start = Math.Min(selection.StartPosition, text.Length);
            var length = Math.Min(selection.EndPosition, text.Length) - start;
            (activeFrom, activeTo) = ActiveLines();
            var result = MarkdownStyler.Style(text, editing ? start : null, length);
            document.BatchDisplayUpdates();
            var all = document.GetRange(0, text.Length + 1);
            var format = all.CharacterFormat;
            format.Name = BodyFont;
            format.Size = (float)BodySize;
            format.Bold = FormatEffect.Off;
            format.Italic = FormatEffect.Off;
            format.Strikethrough = FormatEffect.Off;
            format.Hidden = FormatEffect.Off;
            format.ForegroundColor = Ui.TextPrimaryColor;
            format.BackgroundColor = Microsoft.UI.Colors.Transparent;
            all.ParagraphFormat.SpaceAfter = 2;
            all.ParagraphFormat.SetIndents(0, 0, 0);
            var codeBackground = Ui.IsDark ? Ui.Argb(0x22, 0xFF, 0xFF, 0xFF) : Ui.Argb(0x10, 0, 0, 0);
            foreach (var line in result.Lines)
            {
                var range = document.GetRange(line.Start, line.Start + line.Length);
                if (line.HeadingLevel > 0)
                {
                    range.CharacterFormat.Size = (float)MarkdownStyler.HeadingSizes[line.HeadingLevel - 1];
                    range.CharacterFormat.Bold = FormatEffect.On;
                }
                if (line.CodeBlock > 0)
                {
                    range.CharacterFormat.Name = Ui.MonoFont;
                    range.CharacterFormat.Size = 13;
                    range.CharacterFormat.BackgroundColor = codeBackground;
                }
                if (line.IsQuote) range.CharacterFormat.ForegroundColor = ((SolidColorBrush)Ui.TextSecondary).Color;
                if (line.IsRule && !line.IsActive) range.CharacterFormat.ForegroundColor = ((SolidColorBrush)Ui.TextTertiary).Color;
                if (line.Symbol != MdSymbol.None && !line.IsActive)
                {
                    var marker = document.GetRange(line.Start, line.Start + line.SymbolLength);
                    marker.CharacterFormat.ForegroundColor = ((SolidColorBrush)Ui.AccentText).Color;
                    marker.CharacterFormat.Bold = FormatEffect.On;
                }
            }
            foreach (var span in result.Spans)
            {
                if (span.Length <= 0) continue;
                var range = document.GetRange(span.Start, span.Start + span.Length);
                var character = range.CharacterFormat;
                if (span.Style.HasFlag(MdStyle.Hidden)) character.Hidden = FormatEffect.On;
                if (span.Style.HasFlag(MdStyle.Bold)) character.Bold = FormatEffect.On;
                if (span.Style.HasFlag(MdStyle.Italic)) character.Italic = FormatEffect.On;
                if (span.Style.HasFlag(MdStyle.Strike)) character.Strikethrough = FormatEffect.On;
                if (span.Style.HasFlag(MdStyle.Code))
                {
                    character.Name = Ui.MonoFont;
                    character.Size = 13;
                    character.BackgroundColor = codeBackground;
                }
                if (span.Style.HasFlag(MdStyle.Mono)) character.Name = Ui.MonoFont;
                if (span.Style.HasFlag(MdStyle.Small)) character.Size = 11;
                if (span.Color is { } color) character.ForegroundColor = ColorOf(color);
                if (span.Link is not null) character.Underline = UnderlineType.Single;
            }
            document.ApplyDisplayUpdates();
            ApplyHangingIndents(document, result.Lines);
        }
        finally
        {
            styling = false;
        }
    }


    private void RenderPreview()
    {
        var result = MarkdownStyler.Style(text, null);
        var column = new StackPanel { Spacing = 2 };
        var lines = result.Lines;
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            if (line.CodeBlock > 0)
            {
                var block = line.CodeBlock;
                var codeLines = new List<MdLine>();
                var language = line.Language;
                while (index < lines.Count && lines[index].CodeBlock == block)
                {
                    if (!lines[index].IsFence) codeLines.Add(lines[index]);
                    else if (lines[index].Language.Length > 0) language = lines[index].Language;
                    index++;
                }
                index--;
                column.Children.Add(CodePanel(result, codeLines, language, result.CodeBlocks.GetValueOrDefault(block, "")));
                continue;
            }
            if (line.IsRule)
            {
                column.Children.Add(new Border { Height = 1, Background = Ui.Divider, Margin = new Thickness(0, 8, 0, 8) });
                continue;
            }
            column.Children.Add(LineView(result, line));
        }
        preview.Tag = "preview";
        preview.Child = column;
        preview.Background = Ui.Transparent;
    }

    private FrameworkElement LineView(MdResult result, MdLine line)
    {
        var block = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = BodySize, Foreground = line.IsQuote ? Ui.TextSecondary : Ui.TextPrimary };
        if (line.HeadingLevel > 0)
        {
            block.FontSize = MarkdownStyler.HeadingSizes[line.HeadingLevel - 1];
            block.FontWeight = FontWeights.SemiBold;
            block.Margin = new Thickness(0, line.Start == 0 ? 0 : 6, 0, 2);
        }
        var from = line.Start + (line.Symbol != MdSymbol.None ? line.SymbolLength : line.IsNumbered ? line.HangLength : 0);
        AddRuns(block.Inlines, result, from, line.Start + line.Length);
        if (line.Length == 0) block.Text = " ";
        if (line.Symbol == MdSymbol.Checked) block.Foreground = Ui.TextSecondary;

        FrameworkElement content = block;
        if (line.Symbol is MdSymbol.Bullet)
        {
            var indent = text.Substring(line.Start, line.Length).TakeWhile(char.IsWhiteSpace).Count();
            content = Ui.Columns("auto,*", Ui.Text("•", BodySize, FontWeights.Bold, Ui.TextSecondary).Align(HorizontalAlignment.Left, VerticalAlignment.Top).Margin(indent * 6 + 4, 0, 10, 0), block);
        }
        else if (line.IsNumbered)
        {
            var rawPrefix = text.Substring(line.Start, line.HangLength);
            var indent = rawPrefix.TakeWhile(char.IsWhiteSpace).Count();
            var marker = rawPrefix.Trim();
            content = Ui.Columns("auto,*", Ui.Text(marker, BodySize, null, Ui.TextSecondary).Align(HorizontalAlignment.Left, VerticalAlignment.Top).Margin(indent * 6, 0, 6, 0), block);
        }
        else if (line.Symbol is MdSymbol.Unchecked or MdSymbol.Checked)
        {
            var indent = text.Substring(line.Start, line.Length).TakeWhile(char.IsWhiteSpace).Count();
            var check = new CheckBox
            {
                IsChecked = line.Symbol == MdSymbol.Checked,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                Margin = new Thickness(indent * 6, -6, 4, -6),
                VerticalAlignment = VerticalAlignment.Top,
            }.Id($"notes-check-{line.Start}");
            var start = line.Start;
            var checkIndex = line.CheckIndex;
            check.Click += (_, _) =>
            {
                text = MarkdownStyler.ToggleCheck(text, start, checkIndex);
                SetBoxText(text, text.Length, 0);
                RenderPreview();
                Changed?.Invoke();
                FocusLost?.Invoke();
            };
            content = Ui.Columns("auto,*", check, block);
        }
        if (line.IsQuote)
        {
            return new Border
            {
                Child = content,
                BorderBrush = Ui.ControlStrong,
                BorderThickness = new Thickness(3, 0, 0, 0),
                Padding = new Thickness(10, 2, 0, 2),
                Margin = new Thickness(0, 2, 0, 2),
            };
        }
        return content;
    }

    private void ApplyHangingIndents(RichEditTextDocument document, IReadOnlyList<MdLine> lines)
    {
        foreach (var line in lines)
        {
            if (line.HangLength <= 0) continue;
            var markerWidth = HangingIndentPoints(document, line);
            var range = document.GetRange(line.Start, line.Start + line.Length);
            if (line.IsQuote && !line.IsActive) range.ParagraphFormat.SetIndents(0, markerWidth, 0);
            else range.ParagraphFormat.SetIndents(-markerWidth, markerWidth, 0);
        }
    }

    private float HangingIndentPoints(RichEditTextDocument document, MdLine line)
    {
        var scale = (float)(BodySize / 14.0);
        if (!line.IsActive && line.IsQuote) return 12f * scale;
        var end = Math.Min(line.Start + line.HangLength, text.Length);
        if (editing && box.ActualWidth > 0 && end > line.Start)
        {
            try
            {
                var startRange = document.GetRange(line.Start, line.Start);
                var endRange = document.GetRange(end, end);
                startRange.GetRect(PointOptions.ClientCoordinates, out var startRect, out _);
                endRange.GetRect(PointOptions.ClientCoordinates, out var endRect, out _);
                var measuredDips = endRect.X - startRect.X;
                if (measuredDips > 1.0 && Math.Abs(endRect.Y - startRect.Y) < BodySize)
                {
                    return (float)(measuredDips * 72.0 / 96.0);
                }
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // RichEditBox can throw before first layout; fall back to scaled character widths.
            }
        }
        var prefix = text.Substring(line.Start, Math.Min(line.HangLength, text.Length - line.Start));
        float width = 0f;
        foreach (var ch in prefix)
        {
            width += ch switch
            {
                '\t' => 14f,
                ' ' => 3.5f,
                '.' or ')' or '-' or '*' or '+' or '[' or ']' => 4.5f,
                _ => 6.5f,
            };
        }
        return Math.Max(width * scale, 12f * scale);
    }

    private void AddRuns(InlineCollection inlines, MdResult result, int from, int to)
    {
        if (to <= from) return;
        var styles = new MdStyle[to - from];
        var colors = new MdColor?[to - from];
        var links = new string?[to - from];
        foreach (var span in result.Spans)
        {
            var start = Math.Max(span.Start, from);
            var end = Math.Min(span.Start + span.Length, to);
            for (var i = start; i < end; i++)
            {
                styles[i - from] |= span.Style;
                if (span.Color is not null) colors[i - from] = span.Color;
                if (span.Link is not null) links[i - from] = span.Link;
            }
        }
        var position = from;
        while (position < to)
        {
            var style = styles[position - from];
            var color = colors[position - from];
            var link = links[position - from];
            var end = position + 1;
            while (end < to && styles[end - from] == style && colors[end - from] == color && links[end - from] == link) end++;
            if (!style.HasFlag(MdStyle.Hidden))
            {
                var run = new Run { Text = text[position..end] };
                if (style.HasFlag(MdStyle.Bold)) run.FontWeight = FontWeights.SemiBold;
                if (style.HasFlag(MdStyle.Italic)) run.FontStyle = Windows.UI.Text.FontStyle.Italic;
                if (style.HasFlag(MdStyle.Strike)) run.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough;
                if (style.HasFlag(MdStyle.Code) || style.HasFlag(MdStyle.Mono))
                {
                    run.FontFamily = Ui.Mono;
                    run.FontSize = 13;
                    if (style.HasFlag(MdStyle.Code) && color is null) run.Foreground = BrushOf(MdColor.Pink);
                }
                if (style.HasFlag(MdStyle.Small)) run.FontSize = 11;
                if (color is { } value) run.Foreground = BrushOf(value);
                if (link is not null && Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto")
                {
                    var hyperlink = new Hyperlink { NavigateUri = uri };
                    hyperlink.Inlines.Add(run);
                    inlines.Add(hyperlink);
                }
                else
                {
                    inlines.Add(run);
                }
            }
            position = end;
        }
    }

    private FrameworkElement CodePanel(MdResult result, List<MdLine> lines, string language, string code)
    {
        var body = new StackPanel();
        foreach (var line in lines)
        {
            var block = new TextBlock { FontFamily = Ui.Mono, FontSize = 13, Foreground = Ui.TextPrimary, TextWrapping = TextWrapping.Wrap };
            AddRuns(block.Inlines, result, line.Start, line.Start + line.Length);
            if (line.Length == 0) block.Text = " ";
            body.Children.Add(block);
        }
        var copy = new Button
        {
            Content = Ui.Row(6, Ui.Icon("", 12), Ui.Text("Copy", 12)),
            Padding = new Thickness(8, 3, 8, 3),
            Background = Ui.Transparent,
            BorderThickness = new Thickness(0),
        }.Tip("Copy code").Id("notes-copy-code");
        copy.Click += async (_, _) =>
        {
            var package = new DataPackage();
            package.SetText(code);
            Clipboard.SetContent(package);
            copy.Content = Ui.Row(6, Ui.Icon("", 12), Ui.Text("Copied", 12));
            await Task.Delay(1500);
            copy.Content = Ui.Row(6, Ui.Icon("", 12), Ui.Text("Copy", 12));
        };
        var header = Ui.Columns("*,auto", Ui.Caption(language.Length == 0 ? "code" : language, Ui.TextTertiary).Align(vertical: VerticalAlignment.Center), copy);
        return new Border
        {
            Child = Ui.Column(4, header, body),
            Background = Ui.IsDark ? Ui.Solid(Ui.Argb(0x26, 0xFF, 0xFF, 0xFF)) : Ui.Solid(Ui.Argb(0x0B, 0, 0, 0)),
            BorderBrush = Ui.CardStroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(MarkdownStyler.CodePadding, 6, 6, MarkdownStyler.CodePadding),
            Margin = new Thickness(0, 4, 0, 4),
        };
    }
}
