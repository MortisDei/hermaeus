using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Highlighting;
using CommunityToolkit.Mvvm.DependencyInjection;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Desktop;

namespace Hermaeus.Desktop.Controls;

public sealed partial class MarkdownViewer
{
    private Border CodeBorder(string code, string? lang)
    {
        var lineCount = code.Split('\n').Length;
        var normalizedLanguage = NormalizeFenceLanguage(lang);

        // r19 5.4: every code block gets a Save button, not just labeled
        // ones, so the header row is always built now (it used to be null
        // for an unlabeled fence).
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 6) };
        if (!string.IsNullOrWhiteSpace(lang))
        {
            header.Children.Add(new TextBlock
            {
                Text = lang,
                FontSize = 11,
                Opacity = 0.5,
                FontFamily = MonoFamily,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        var saveButton = new Button
        {
            Content = "Save",
            FontSize = 10,
            Padding = new Thickness(6, 1),
            Opacity = 0.55
        };
        // Bound imperatively (not via a XAML binding) since this control tree is
        // built entirely in code; RequestSaveCodeBlock is read live at click
        // time so it reflects whatever the host currently has wired up.
        saveButton.Click += (_, _) => RequestSaveCodeBlock?.Invoke(lang, code, Markdown ?? string.Empty);
        header.Children.Add(saveButton);

        var codeFontSize = FontSize - 1;
        const double maxEditorHeight = 420;
        var minHeight = Math.Max(28, (FontSize + 4) * Math.Max(1, lineCount));

        // Every code block renders as a SelectableTextBlock inside a bounded
        // ScrollViewer, regardless of length or language.
        //
        // This used to switch to AvaloniaEdit's TextEditor for blocks over 20 lines
        // with a recognized language, to get syntax colouring. That path rendered
        // *nothing*: the block reserved its full height and painted no text, so a
        // 47-line C# file looked like a large empty panel while its Save button and
        // the saved artifact both worked fine. The configuration was not the problem
        // (csharp does map to a real "C#" definition), so the cause is AvaloniaEdit's
        // TextView being realized inside the virtualized chat message list with an
        // unbounded measure from its parent StackPanel.
        //
        // Colourless code the user can read beats colourful code they cannot, and the
        // short-block path was already proving this control renders correctly here.
        // Syntax highlighting is worth revisiting, but not by keeping a branch that
        // silently swallows the content.
        var codeText = new SelectableTextBlock
        {
            Text = code,
            FontFamily = MonoFamily,
            FontSize = codeFontSize,
            TextWrapping = TextWrapping.NoWrap,
            Foreground = Brushes.WhiteSmoke
        };

        Control codeBlock = new ScrollViewer
        {
            Content = codeText,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = maxEditorHeight
        };

        Control child = new StackPanel { Spacing = 0, Children = { header, codeBlock } };

        return new Border
        {
            Classes = { "code-block" },
            Background = new SolidColorBrush(Color.FromArgb(60, 100, 100, 100)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 10),
            Margin = new Thickness(0, 4),
            Child = child
        };
    }

    public static string? NormalizeFenceLanguage(string? lang)
    {
        var key = (lang ?? string.Empty)
            .Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?
            .Trim()
            .TrimStart('.')
            .ToLowerInvariant();
        return key switch
        {
            "cs" or "csharp" => "C#",
            "fs" or "fsharp" => "F#",
            "vb" or "visualbasic" => "VB",
            "py" or "python" => "Python",
            "js" or "javascript" => "JavaScript",
            "ts" or "typescript" => "JavaScript",
            "bash" or "sh" or "shell" or "zsh" => "Bash",
            "json" => "JavaScript",
            "xml" or "xaml" or "axaml" => "XML",
            "html" or "htm" => "HTML",
            "css" or "scss" => "CSS",
            "sql" => "SQL",
            "diff" or "patch" => "Patch",
            "md" or "markdown" => "MarkDown",
            "cpp" or "cxx" or "cc" or "hpp" or "h" => "C++",
            "c" => "C++",
            "java" => "Java",
            _ => null
        };
    }

    private Panel RenderList(ListBlock list)
    {
        var panel = new StackPanel { Spacing = 3, Margin = new Thickness(8, 2, 0, 2) };
        var n = int.TryParse(list.OrderedStart, out var orderedStart) ? orderedStart : 1;

        foreach (var item in list.OfType<ListItemBlock>())
        {
            var bullet = list.IsOrdered ? $"{n++}." : "•";
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

            var bulletTb = new TextBlock
            {
                Text = bullet,
                FontSize = FontSize,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 0, 6, 0),
                MinWidth = list.IsOrdered ? 20 : 12
            };

            var inner = new StackPanel { Spacing = 2 };
            Grid.SetColumn(inner, 1);
            foreach (var b in item) inner.Children.Add(RenderBlock(b));

            row.Children.Add(bulletTb);
            row.Children.Add(inner);
            panel.Children.Add(row);
        }
        return panel;
    }

    private Border RenderQuote(QuoteBlock quote)
    {
        var inner = new StackPanel { Spacing = 4 };
        foreach (var b in quote) inner.Children.Add(RenderBlock(b));
        return new Border
        {
            BorderThickness = new Thickness(3, 0, 0, 0),
            BorderBrush = new SolidColorBrush(Color.FromArgb(180, 150, 150, 150)),
            Padding = new Thickness(10, 4),
            Margin = new Thickness(0, 4),
            Child = inner
        };
    }

    private Control RenderTable(Table table)
    {
        var columnCount = table.ColumnDefinitions.Count > 0
            ? table.ColumnDefinitions.Count
            : table.OfType<TableRow>().Select(r => r.Count).DefaultIfEmpty(0).Max();
        if (columnCount == 0)
            return RenderFallback(table);

        var grid = new Grid { RowSpacing = 2, ColumnSpacing = 16 };
        for (var c = 0; c < columnCount; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(c == columnCount - 1 ? GridLength.Star : GridLength.Auto));

        var rowIndex = 0;
        foreach (var row in table.OfType<TableRow>())
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var columnIndex = 0;
            foreach (var cellBlock in row)
            {
                if (cellBlock is TableCell cell)
                {
                    var cellControl = RenderTableCell(cell, row.IsHeader);
                    Grid.SetRow(cellControl, rowIndex);
                    Grid.SetColumn(cellControl, columnIndex);
                    grid.Children.Add(cellControl);
                }
                columnIndex++;
            }

            rowIndex++;
            if (row.IsHeader)
            {
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                var separator = new Border
                {
                    Height = 1,
                    Background = new SolidColorBrush(Color.FromArgb(90, 128, 128, 128)),
                    Margin = new Thickness(0, 2)
                };
                Grid.SetRow(separator, rowIndex);
                Grid.SetColumnSpan(separator, columnCount);
                grid.Children.Add(separator);
                rowIndex++;
            }
        }

        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 4),
            Content = grid
        };
    }

    private StackPanel RenderTableCell(TableCell cell, bool isHeader)
    {
        var panel = new StackPanel { Spacing = 2, Margin = new Thickness(0, 2, 0, 2) };
        foreach (var block in cell)
            panel.Children.Add(RenderBlock(block));

        if (isHeader)
            foreach (var child in panel.Children.OfType<SelectableTextBlock>())
                child.FontWeight = FontWeight.Bold;

        return panel;
    }

    // ── Inline rendering ─────────────────────────────────────────────────────

    private InlineCollection BuildInlines(ContainerInline? container)
    {
        var col = new InlineCollection();
        if (container is null) return col;
        foreach (var inline in container)
            AddInline(col, inline);
        return col;
    }

    private void AddInline(InlineCollection col, Markdig.Syntax.Inlines.Inline inline)
    {
        switch (inline)
        {
            case LiteralInline lit:
                col.Add(new Run { Text = lit.Content.ToString() });
                break;

            case CodeInline code:
                col.Add(new Run
                {
                    Text = code.Content,
                    FontFamily = MonoFamily,
                    FontSize = FontSize - 1,
                    Background = new SolidColorBrush(Color.FromArgb(55, 128, 128, 128))
                });
                break;

            case EmphasisInline em:
                var span = new Span();
                foreach (var child in em)
                    AddInline(span.Inlines, child);
                if (em.DelimiterCount >= 2)
                    span.FontWeight = FontWeight.Bold;
                else
                    span.FontStyle = FontStyle.Italic;
                col.Add(span);
                break;

            case LinkInline link:
                col.Add(BuildLinkInline(link));
                break;

            case HtmlInline:
                break; // skip raw HTML

            case LineBreakInline lb:
                col.Add(lb.IsHard ? new LineBreak() : new Run { Text = " " });
                break;

            case ContainerInline ci:
                foreach (var child in ci)
                    AddInline(col, child);
                break;
        }
    }

    /// <summary>
    /// Only http/https links are made clickable; everything else (file:,
    /// javascript:, data:, or an unparsable URL) renders as plain styled
    /// text so a malicious or malformed link can never be launched.
    /// </summary>
    public static bool IsSafeLinkScheme(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    private static readonly SolidColorBrush LinkBrush = new(Color.Parse("#4FC3F7"));

    private Avalonia.Controls.Documents.Inline BuildLinkInline(LinkInline link)
    {
        var url = link.Url ?? string.Empty;
        if (!IsSafeLinkScheme(url))
            return BuildPlainLinkSpan(link);

        var textBlock = new TextBlock
        {
            Inlines = BuildInlines(link),
            FontSize = FontSize,
            Foreground = LinkBrush,
            TextDecorations = Avalonia.Media.TextDecorations.Underline
        };

        var button = new Button
        {
            Content = textBlock,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = new Cursor(StandardCursorType.Hand),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(button, url);
        button.Click += (_, _) => OpenUrl(url);

        return new InlineUIContainer(button);
    }

    private Span BuildPlainLinkSpan(LinkInline link)
    {
        var span = new Span { Foreground = LinkBrush };
        foreach (var child in link)
            AddInline(span.Inlines, child);
        return span;
    }

    private static void OpenUrl(string url)
    {
        if (!IsSafeLinkScheme(url))
            return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch
        {
            // Best-effort: no OS handler registered, or the launch failed; nothing more to do from here.
        }
    }
}
