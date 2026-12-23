using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Didyma.Core.Parsing;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Language.StandardClassification;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;

namespace Didyma.Ssms.Search;

/// <summary>
/// Code shown read-only in an editor of SSMS's own, so a script of any length opens at once and has the user's font,
/// colours, zoom and selection; matches are marked, the current one stronger. Its content type is not "SQL": none of
/// Didyma's or SSMS's editing features attach to it.
/// </summary>
internal sealed class CodeView : Border, ITagger<TextMarkerTag>
{
    public const string ContentType = "DidymaCode";
    public const string MatchFormat = "Didyma/SearchMatch";
    public const string CurrentFormat = "Didyma/CurrentSearchMatch";

    private static readonly TextMarkerTag MatchTag = new(MatchFormat);
    private static readonly TextMarkerTag CurrentTag = new(CurrentFormat);

    private readonly ITextBuffer _buffer;
    private readonly IWpfTextView _view;
    private readonly IEditorOperations _keys;
    private IReadOnlyList<(int Start, int Length)> _matches = Array.Empty<(int, int)>();

    public CodeView()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var mef = (IComponentModel)Package.GetGlobalService(typeof(SComponentModel));
        var editors = mef.GetService<ITextEditorFactoryService>();
        _buffer = mef.GetService<ITextBufferFactoryService>().CreateTextBuffer("", mef.GetService<IContentTypeRegistryService>().GetContentType(ContentType));
        _buffer.Properties[typeof(CodeView)] = this; // where the marker provider below finds it
        // Without the Document role the editor shows no line numbers.
        _view = editors.CreateTextView(_buffer, editors.CreateTextViewRoleSet(PredefinedTextViewRoles.Interactive, PredefinedTextViewRoles.Zoomable, PredefinedTextViewRoles.Document));
        _keys = mef.GetService<IEditorOperationsFactoryService>().GetEditorOperations(_view);
        var options = _view.Options;
        options.SetOptionValue(DefaultTextViewOptions.ViewProhibitUserInputId, true);
        options.SetOptionValue(DefaultTextViewOptions.WordWrapStyleId, WordWrapStyles.None);
        options.SetOptionValue(DefaultTextViewHostOptions.LineNumberMarginId, true);
        options.SetOptionValue(DefaultTextViewHostOptions.GlyphMarginId, false);
        options.SetOptionValue(DefaultTextViewHostOptions.SelectionMarginId, false);
        options.SetOptionValue(DefaultTextViewHostOptions.ChangeTrackingId, false);
        options.SetOptionValue(DefaultTextViewHostOptions.OutliningMarginId, false);
        // The bar under a document: zoom, problems found, line, column and line endings.
        options.SetOptionValue(DefaultTextViewHostOptions.ZoomControlId, false);
        options.SetOptionValue(DefaultTextViewHostOptions.EnableFileHealthIndicatorOptionId, false);
        options.SetOptionValue(DefaultTextViewHostOptions.EditingStateMarginOptionId, false);
        var host = editors.CreateTextViewHost(_view, setFocus: false);
        host.HostControl.PreviewKeyDown += OnKey;
        Child = host.HostControl;
    }

    public event EventHandler<SnapshotSpanEventArgs>? TagsChanged;

    public int MatchCount => _matches.Count;

    /// <summary>The current match's index; -1 without one.</summary>
    public int Current { get; private set; } = -1;

    /// <summary>Shows <paramref name="text"/> at match <paramref name="current"/>; at its top without matches.</summary>
    public void Show(string text, IReadOnlyList<(int Start, int Length)> matches, int current)
    {
        _matches = Array.Empty<(int, int)>();
        Current = -1;
        _view.Selection.Clear();
        if (_buffer.CurrentSnapshot.Length != text.Length || _buffer.CurrentSnapshot.GetText() != text)
        {
            _buffer.Replace(new Span(0, _buffer.CurrentSnapshot.Length), text);
        }

        _matches = matches;
        if (matches.Count == 0)
        {
            _view.Caret.MoveTo(new SnapshotPoint(_buffer.CurrentSnapshot, 0));
            _view.ViewportLeft = 0;
            Scroll(new SnapshotSpan(_buffer.CurrentSnapshot, 0, 0), EnsureSpanVisibleOptions.ShowStart);
            MarksChanged();
        }
        else
        {
            GoTo(current);
        }
    }

    /// <summary>Makes match <paramref name="index"/> the current one, counting past either end around to the other.</summary>
    public void GoTo(int index)
    {
        if (_matches.Count == 0) return;
        Current = ((index % _matches.Count) + _matches.Count) % _matches.Count;
        var span = new SnapshotSpan(_buffer.CurrentSnapshot, _matches[Current].Start, _matches[Current].Length);
        _view.Selection.Clear();
        _view.Caret.MoveTo(span.Start);
        _view.ViewportLeft = 0;
        Scroll(span, EnsureSpanVisibleOptions.AlwaysCenter);
        MarksChanged();
    }

    public void Close() => _view.Close();

    public IEnumerable<ITagSpan<TextMarkerTag>> GetTags(NormalizedSnapshotSpanCollection spans)
    {
        if (spans.Count == 0 || spans[0].Snapshot != _buffer.CurrentSnapshot) yield break;
        var snapshot = spans[0].Snapshot;
        // Matches are in order and do not overlap: only the ones in the lines asked for are looked at.
        foreach (var span in spans)
        {
            for (var i = FirstEndingAfter(span.Start); i < _matches.Count && _matches[i].Start < span.End; i++)
            {
                if (_matches[i].Start + _matches[i].Length > snapshot.Length) yield break;
                yield return new TagSpan<TextMarkerTag>(new SnapshotSpan(snapshot, _matches[i].Start, _matches[i].Length), i == Current ? CurrentTag : MatchTag);
            }
        }
    }

    private int FirstEndingAfter(int position)
    {
        var (low, high) = (0, _matches.Count);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_matches[middle].Start + _matches[middle].Length <= position) low = middle + 1;
            else high = middle;
        }

        return low;
    }

    private void MarksChanged() => TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(_buffer.CurrentSnapshot, 0, _buffer.CurrentSnapshot.Length)));

    /// <summary>Scrolls to a span, once the view has a size when it has none yet (the window is still being laid out).</summary>
    private void Scroll(SnapshotSpan span, EnsureSpanVisibleOptions how)
    {
        if (_view.ViewportHeight > 0)
        {
            _view.ViewScroller.EnsureSpanVisible(span, how);
            return;
        }

        void OnSized(object sender, EventArgs e)
        {
            _view.ViewportHeightChanged -= OnSized;
            if (span.Snapshot == _buffer.CurrentSnapshot) _view.ViewScroller.EnsureSpanVisible(span, how);
        }

        _view.ViewportHeightChanged += OnSized;
    }

    // An editor outside a document window gets no commands from the shell, so its few reading keys are handled here.
    private void OnKey(object sender, KeyEventArgs e)
    {
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        switch (e.Key)
        {
            case Key.C when ctrl: _keys.CopySelection(); break;
            case Key.A when ctrl: _keys.SelectAll(); break;
            case Key.Home when ctrl: _keys.MoveToStartOfDocument(shift); break;
            case Key.End when ctrl: _keys.MoveToEndOfDocument(shift); break;
            case Key.Home: _keys.MoveToHome(shift); break;
            case Key.End: _keys.MoveToEndOfLine(shift); break;
            case Key.Up: _keys.MoveLineUp(shift); break;
            case Key.Down: _keys.MoveLineDown(shift); break;
            case Key.Left when ctrl: _keys.MoveToPreviousWord(shift); break;
            case Key.Right when ctrl: _keys.MoveToNextWord(shift); break;
            case Key.Left: _keys.MoveToPreviousCharacter(shift); break;
            case Key.Right: _keys.MoveToNextCharacter(shift); break;
            case Key.PageUp: _keys.PageUp(shift); break;
            case Key.PageDown: _keys.PageDown(shift); break;
            default: return;
        }

        e.Handled = true;
    }
}

internal static class CodeContentType
{
    [Export]
    [Name(CodeView.ContentType)]
    [BaseDefinition("text")]
    internal static ContentTypeDefinition? Definition = null;
}

/// <summary>Tools › Options › Fonts and Colors › "Didyma Search Match".</summary>
[Export(typeof(EditorFormatDefinition))]
[Name(CodeView.MatchFormat)]
[UserVisible(true)]
internal sealed class SearchMatchFormat : MarkerFormatDefinition
{
    public SearchMatchFormat()
    {
        DisplayName = "Didyma Search Match";
        Fill = Editor.HighlightedNameFormat.Frozen(Color.FromArgb(0x50, Brand.Gold.R, Brand.Gold.G, Brand.Gold.B));
        ZOrder = 5;
    }
}

/// <summary>Tools › Options › Fonts and Colors › "Didyma Current Search Match".</summary>
[Export(typeof(EditorFormatDefinition))]
[Name(CodeView.CurrentFormat)]
[UserVisible(true)]
internal sealed class CurrentSearchMatchFormat : MarkerFormatDefinition
{
    public CurrentSearchMatchFormat()
    {
        DisplayName = "Didyma Current Search Match";
        // Told apart by its frame: a stronger fill would drown the green of a comment.
        Fill = Editor.HighlightedNameFormat.Frozen(Color.FromArgb(0x50, Brand.Gold.R, Brand.Gold.G, Brand.Gold.B));
        Border = new Pen(Editor.HighlightedNameFormat.Frozen(Brand.Gold), 2);
        Border.Freeze();
        ZOrder = 6;
    }
}

[Export(typeof(ITaggerProvider))]
[ContentType(CodeView.ContentType)]
[TagType(typeof(TextMarkerTag))]
internal sealed class SearchMatchTaggerProvider : ITaggerProvider
{
    public ITagger<T>? CreateTagger<T>(ITextBuffer buffer) where T : ITag =>
        buffer.Properties.TryGetProperty(typeof(CodeView), out CodeView view) ? view as ITagger<T> : null;
}

[Export(typeof(IClassifierProvider))]
[ContentType(CodeView.ContentType)]
internal sealed class CodeClassifierProvider : IClassifierProvider
{
    [Import]
    internal IClassificationTypeRegistryService Types = null!;

    public IClassifier GetClassifier(ITextBuffer textBuffer) => textBuffer.Properties.GetOrCreateSingletonProperty(() => new CodeClassifier(Types));
}

/// <summary>Colours T-SQL with Didyma's own tokenizer; the whole text is read once per version, then answered from memory.</summary>
internal sealed class CodeClassifier : IClassifier
{
    private readonly IClassificationType _keyword, _string, _comment, _operator;
    private ITextSnapshot? _snapshot;
    private IReadOnlyList<Token> _tokens = Array.Empty<Token>();

    public CodeClassifier(IClassificationTypeRegistryService types)
    {
        _keyword = types.GetClassificationType(PredefinedClassificationTypeNames.Keyword);
        _string = types.GetClassificationType(PredefinedClassificationTypeNames.String);
        _comment = types.GetClassificationType(PredefinedClassificationTypeNames.Comment);
        _operator = types.GetClassificationType(PredefinedClassificationTypeNames.Operator);
    }

#pragma warning disable CS0067 // the text only ever changes as a whole, which the editor sees by itself
    public event EventHandler<ClassificationChangedEventArgs>? ClassificationChanged;
#pragma warning restore CS0067

    public IList<ClassificationSpan> GetClassificationSpans(SnapshotSpan span)
    {
        if (_snapshot != span.Snapshot)
        {
            _tokens = SqlTokenizer.Tokenize(span.Snapshot.GetText());
            _snapshot = span.Snapshot;
        }

        var (low, high) = (0, _tokens.Count);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_tokens[middle].End <= span.Start.Position) low = middle + 1;
            else high = middle;
        }

        var spans = new List<ClassificationSpan>();
        for (var i = low; i < _tokens.Count && _tokens[i].Start < span.End.Position; i++)
        {
            var type = _tokens[i].Kind switch
            {
                TokenKind.Keyword => _keyword,
                TokenKind.String => _string,
                TokenKind.Comment => _comment,
                TokenKind.Operator or TokenKind.Comma or TokenKind.OpenParen or TokenKind.CloseParen or TokenKind.Semicolon => _operator,
                _ => null,
            };
            if (type is not null) spans.Add(new ClassificationSpan(new SnapshotSpan(span.Snapshot, _tokens[i].Start, _tokens[i].Length), type));
        }

        return spans;
    }
}
