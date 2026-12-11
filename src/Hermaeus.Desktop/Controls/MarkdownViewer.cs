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

/// <summary>
/// Native Avalonia markdown renderer. Uses Markdig as parser; walks the AST
/// and emits Avalonia controls so rendering stays crisp at any DPI/scale.
/// Handles: headings, paragraphs, bold/italic, inline code, fenced code blocks,
/// ordered + unordered lists, blockquotes, thematic breaks, links.
/// </summary>
public sealed partial class MarkdownViewer : ContentControl, IDisposable
{
    public static readonly StyledProperty<string?> MarkdownProperty =
        AvaloniaProperty.Register<MarkdownViewer, string?>(nameof(Markdown));

    public static readonly StyledProperty<bool> IsErrorProperty =
        AvaloniaProperty.Register<MarkdownViewer, bool>(nameof(IsError));

    public static readonly StyledProperty<Func<string, Task<bool>>?> RequestCopyToClipboardProperty =
        AvaloniaProperty.Register<MarkdownViewer, Func<string, Task<bool>>?>(nameof(RequestCopyToClipboard));

    public Func<string, Task<bool>>? RequestCopyToClipboard
    {
        get => GetValue(RequestCopyToClipboardProperty);
        set => SetValue(RequestCopyToClipboardProperty, value);
    }

    /// <summary>
    /// r19 5.4: lets a fenced code block's Save button reach the owning
    /// ChatViewModel. MarkdownViewer stays a dumb, reusable renderer -
    /// (language, code, this viewer's full markdown text) is reported
    /// as-is; naming/writing policy lives entirely in the caller.
    /// </summary>
    public static readonly StyledProperty<Action<string?, string, string>?> RequestSaveCodeBlockProperty =
        AvaloniaProperty.Register<MarkdownViewer, Action<string?, string, string>?>(nameof(RequestSaveCodeBlock));

    public Action<string?, string, string>? RequestSaveCodeBlock
    {
        get => GetValue(RequestSaveCodeBlockProperty);
        set => SetValue(RequestSaveCodeBlockProperty, value);
    }

    private static readonly MarkdownPipeline Pipeline =
        new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();

    private static FontFamily MonoFamily => AppFontService.MonoFont;
    private readonly DispatcherTimer _renderTimer;
    private readonly Func<string, Task<MarkdownDocument>> _parseMarkdown;
    private string _lastRenderedMarkdown = string.Empty;
    private bool _lastRenderedIsError;
    private double _lastRenderedFontSize;
    private int _renderVersion;
    private bool _isAttached;
    private bool _isDisposed;

    // Incremental re-render (r8 03-performance.md 3.5): each top-level block's
    // exact source text is remembered alongside the control it produced, so a
    // streaming append only rebuilds the blocks whose source text actually
    // changed instead of the whole document every debounce tick.
    private readonly List<(string SourceText, Control Control)> _lastRenderedBlocks = [];
    private double _lastBlockRenderFontSize = double.NaN;
    internal int LastReusedBlockCount { get; private set; }
    internal int LastRebuiltBlockCount { get; private set; }

    // Cross-block drag selection: each markdown block (paragraph, code
    // fence, list item, table cell...) renders as its own independently
    // selectable control, so a drag can't natively span block boundaries.
    // Once a drag crosses from its starting block into another, every block
    // is selected as a whole and Ctrl+C copies the message's raw markdown
    // directly instead of relying on whichever single control has focus.
    private Control? _dragAnchorBlock;
    private bool _crossBlockSelectionActive;

    public MarkdownViewer() : this(markdown => Task.Run(() => Markdig.Markdown.Parse(markdown, Pipeline))) { }

    // Control tests can hold a real parse at the asynchronous boundary to
    // exercise detachment and disposal without timing-dependent large inputs.
    internal MarkdownViewer(Func<string, Task<MarkdownDocument>> parseMarkdown)
    {
        ArgumentNullException.ThrowIfNull(parseMarkdown);
        _parseMarkdown = parseMarkdown;
        _renderTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(75)
        };
        _renderTimer.Tick += OnRenderTimerTick;

        AddHandler(PointerPressedEvent, OnViewerPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnViewerPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnViewerPointerReleased, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnViewerKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnViewerPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_crossBlockSelectionActive)
        {
            ClearAllBlockSelections();
            _crossBlockSelectionActive = false;
        }
        _dragAnchorBlock = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            ? HitTestBlock(e.GetPosition(this))
            : null;
    }

    private void OnViewerPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragAnchorBlock is null || _crossBlockSelectionActive) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var current = HitTestBlock(e.GetPosition(this));
        if (current is not null && current != _dragAnchorBlock)
        {
            SelectAllBlocks();
            _crossBlockSelectionActive = true;
        }
    }

    private void OnViewerPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _dragAnchorBlock = null;
    }

    private void OnViewerKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_crossBlockSelectionActive || e.Key != Key.C || e.KeyModifiers != KeyModifiers.Control)
            return;

        e.Handled = true;
        _ = CopyFullMarkdownAsync();
    }

    private async Task CopyFullMarkdownAsync()
    {
        var copied = false;
        try
        {
            if (RequestCopyToClipboard is { } requestCopy)
                copied = await requestCopy(Markdown ?? string.Empty);
            else if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(Markdown ?? string.Empty);
                copied = true;
            }
        }
        catch
        {
            copied = false;
        }

        try
        {
            Ioc.Default.GetService<IToastService>()?.Show(
                copied ? "Markdown copied" : "Could not copy markdown",
                copied ? "The rendered message markdown was copied to the clipboard." : "The clipboard was unavailable.",
                copied ? ToastKind.Success : ToastKind.Warning, 3000);
        }
        catch
        {
            // Feedback is best effort; the copy result itself has already been determined.
        }
    }

    /// <summary>Top-level rendered block (direct child of the content StackPanel) under <paramref name="pointInViewer"/>, or null outside any block.</summary>
    private Control? HitTestBlock(Point pointInViewer)
    {
        if (Content is not StackPanel panel) return null;
        var pointInPanel = this.TranslatePoint(pointInViewer, panel) ?? pointInViewer;
        foreach (var child in panel.Children)
            if (child.Bounds.Contains(pointInPanel))
                return child;
        return null;
    }

    private void SelectAllBlocks()
    {
        if (Content is not Control root) return;
        foreach (var stb in root.GetSelfAndVisualDescendants().OfType<SelectableTextBlock>())
            stb.SelectAll();
        foreach (var editor in root.GetSelfAndVisualDescendants().OfType<TextEditor>())
            editor.SelectAll();
    }

    private void ClearAllBlockSelections()
    {
        if (Content is not Control root) return;
        foreach (var stb in root.GetSelfAndVisualDescendants().OfType<SelectableTextBlock>())
            stb.ClearSelection();
        foreach (var editor in root.GetSelfAndVisualDescendants().OfType<TextEditor>())
            editor.Select(0, 0);
    }

    public string? Markdown
    {
        get => GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public bool IsError
    {
        get => GetValue(IsErrorProperty);
        set => SetValue(IsErrorProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (!_isAttached || _isDisposed)
            return;
        if (change.Property == MarkdownProperty || change.Property == IsErrorProperty
            || change.Property == FontSizeProperty)
        {
            if (change.Property == MarkdownProperty)
            {
                // Throttle, don't debounce: during streaming, content changes faster
                // than the render interval, so restarting the timer on every change
                // would keep pushing the deadline out and never actually fire until
                // the stream pauses. Leaving an already-running timer alone gives a
                // steady render cadence instead.
                if (!_renderTimer.IsEnabled)
                    _renderTimer.Start();
            }
            else
            {
                _renderTimer.Stop();
                Render();
            }
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        if (!_isDisposed)
            _renderTimer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        // Tabs reuse their content. Detachment pauses rendering, not ownership.
        _isAttached = false;
        _renderTimer.Stop();
        ++_renderVersion;
    }

    public void Dispose()
    {
        _isDisposed = true;
        ++_renderVersion;
        _renderTimer.Stop();
        _renderTimer.Tick -= OnRenderTimerTick;
    }

    private async void OnRenderTimerTick(object? sender, EventArgs e)
    {
        _renderTimer.Stop();
        await RenderAsync();
    }

    private void Render()
    {
        _ = RenderAsync();
    }

    private async Task RenderAsync()
    {
        if (!_isAttached || _isDisposed)
            return;
        var md = Markdown ?? string.Empty;
        if (md == _lastRenderedMarkdown
            && IsError == _lastRenderedIsError
            && Math.Abs(FontSize - _lastRenderedFontSize) < 0.01)
        {
            return;
        }

        var version = ++_renderVersion;

        if (string.IsNullOrEmpty(md))
        {
            Content = null;
            RememberRenderedContent(md);
            return;
        }

        if (IsError)
        {
            Content = new SelectableTextBlock
            {
                Text = md,
                TextWrapping = TextWrapping.Wrap,
                FontSize = FontSize,
                Foreground = new SolidColorBrush(Color.Parse("#EF5350"))
            };
            RememberRenderedContent(md);
            return;
        }

        var doc = await _parseMarkdown(md);
        if (version != _renderVersion)
            return;

        try
        {
            Render(doc, md);
        }
        catch (Exception ex)
        {
            LogRenderFailure(ex);
            Content = new SelectableTextBlock
            {
                Text = md,
                TextWrapping = TextWrapping.Wrap,
                FontSize = FontSize
            };
            _lastRenderedBlocks.Clear();
        }
        // Only completed rendering may suppress a later reattach refresh.
        RememberRenderedContent(md);
    }

    private void RememberRenderedContent(string markdown)
    {
        _lastRenderedMarkdown = markdown;
        _lastRenderedIsError = IsError;
        _lastRenderedFontSize = FontSize;
    }

    // A markdown rendering bug must never be fatal to the whole app; this is
    // a last-resort net around any future RenderBlock defect, not a
    // substitute for fixing the specific defect it catches.
    private static void LogRenderFailure(Exception ex)
    {
        try
        {
            var log = Ioc.Default.GetService<IRuntimeLogService>();
            log?.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Error, RuntimeLogCategory.Service,
                $"MarkdownViewer render failed: {ex.GetType().Name}: {ex.Message}"));
        }
        catch
        {
            // Best-effort logging only; never let the fallback path itself throw.
        }
    }

    private void Render(MarkdownDocument doc, string sourceText)
    {
        var blockSources = doc.Select(b => SourceTextFor(b, sourceText)).ToList();

        // A font-size change re-renders every block at the new size; nothing
        // from a previous render at a different size may be reused.
        var fontSizeChanged = Math.Abs(FontSize - _lastBlockRenderFontSize) >= 0.01;
        _lastBlockRenderFontSize = FontSize;

        var previousSources = _lastRenderedBlocks.Select(b => b.SourceText).ToList();
        var reusePrefixLength = fontSizeChanged || Content is not StackPanel
            ? 0
            : ComputeReusePrefixLength(blockSources, previousSources);

        if (Content is not StackPanel panel)
        {
            panel = new StackPanel { Spacing = 4 };
            Content = panel;
            _lastRenderedBlocks.Clear();
        }

        while (panel.Children.Count > reusePrefixLength)
            panel.Children.RemoveAt(panel.Children.Count - 1);
        while (_lastRenderedBlocks.Count > reusePrefixLength)
            _lastRenderedBlocks.RemoveAt(_lastRenderedBlocks.Count - 1);

        for (var i = reusePrefixLength; i < doc.Count; i++)
        {
            var control = RenderBlock(doc[i]);
            panel.Children.Add(control);
            _lastRenderedBlocks.Add((blockSources[i], control));
        }

        LastReusedBlockCount = reusePrefixLength;
        LastRebuiltBlockCount = doc.Count - reusePrefixLength;
    }

    internal static string SourceTextFor(Block block, string sourceText)
    {
        var span = block.Span;
        if (span.Start < 0 || span.Length <= 0 || span.Start + span.Length > sourceText.Length)
            return string.Empty;
        return sourceText.Substring(span.Start, span.Length);
    }

    internal static IReadOnlyList<string> BlockSourceTexts(MarkdownDocument doc, string sourceText) =>
        doc.Select(b => SourceTextFor(b, sourceText)).ToList();

    /// <summary>
    /// Longest common prefix of unchanged block source text between two
    /// renders: this many leading blocks may keep their existing control,
    /// everything from the first mismatch onward must be rebuilt. An empty
    /// source text (an invalid/unavailable span) never counts as a match,
    /// so a bad span forces a safe rebuild instead of a false-positive reuse.
    /// </summary>
    internal static int ComputeReusePrefixLength(IReadOnlyList<string> currentBlockSources, IReadOnlyList<string> previousBlockSources)
    {
        var n = 0;
        while (n < currentBlockSources.Count
               && n < previousBlockSources.Count
               && currentBlockSources[n].Length > 0
               && currentBlockSources[n] == previousBlockSources[n])
        {
            n++;
        }
        return n;
    }

    // ── Block rendering ──────────────────────────────────────────────────────

    private Control RenderBlock(Block block) => block switch
    {
        HeadingBlock h    => RenderHeading(h),
        FencedCodeBlock c => RenderFencedCode(c),
        CodeBlock c       => RenderCodeBlock(c),
        Table t           => RenderTable(t),
        ListBlock l       => RenderList(l),
        QuoteBlock q      => RenderQuote(q),
        ThematicBreakBlock => new Border
        {
            Height = 1,
            Margin = new Thickness(0, 8),
            Background = new SolidColorBrush(Color.FromArgb(60, 128, 128, 128))
        },
        ParagraphBlock p  => RenderParagraph(p),
        _                 => RenderFallback(block)
    };

    private SelectableTextBlock RenderHeading(HeadingBlock h)
    {
        double size = h.Level switch { 1 => 22, 2 => 18, 3 => 16, 4 => 15, _ => FontSize };
        var weight = h.Level <= 2 ? FontWeight.Bold : FontWeight.SemiBold;
        return new SelectableTextBlock
        {
            Inlines = BuildInlines(h.Inline),
            FontSize = size,
            FontWeight = weight,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, h.Level == 1 ? 10 : 6, 0, 3)
        };
    }

    private SelectableTextBlock RenderParagraph(LeafBlock? p) => new()
    {
        Inlines = BuildInlines((p as ParagraphBlock)?.Inline),
        TextWrapping = TextWrapping.Wrap,
        FontSize = FontSize,
        LineHeight = FontSize * 1.65,
        Margin = new Thickness(0, 1)
    };

    /// <summary>
    /// A code fence cut off mid-stream (truncated at the token cap, or a
    /// fence opened right as the render timer ticks) can leave Markdig with
    /// a line group whose Lines array is null; joining that as text must
    /// never throw.
    /// </summary>
    internal static string JoinLines(LeafBlock? block)
    {
        if (block?.Lines.Lines is not { } lines)
            return string.Empty;
        return string.Join("\n", lines.Take(block.Lines.Count).Select(l => l.ToString()));
    }

    private Control RenderFallback(Block block)
    {
        var raw = block is LeafBlock lb ? JoinLines(lb) : string.Empty;
        return new SelectableTextBlock
        {
            Text = raw,
            TextWrapping = TextWrapping.Wrap,
            FontSize = FontSize
        };
    }

    private Border RenderFencedCode(FencedCodeBlock c) => CodeBorder(JoinLines(c), c.Info);

    private Border RenderCodeBlock(CodeBlock c) => CodeBorder(JoinLines(c), null);
}
