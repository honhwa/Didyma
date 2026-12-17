using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;
using Didyma.Core.Navigation;
using Didyma.Ssms.Options;

namespace Didyma.Ssms.Editor;

[Export(typeof(IViewTaggerProvider))]
[ContentType("SQL")]
[TextViewRole(PredefinedTextViewRoles.Editable)]
[TagType(typeof(TextMarkerTag))]
internal sealed class CaretHighlighterProvider : IViewTaggerProvider
{
    public ITagger<T>? CreateTagger<T>(ITextView textView, ITextBuffer buffer) where T : ITag =>
        textView.TextBuffer == buffer
            ? textView.Properties.GetOrCreateSingletonProperty(() => new CaretHighlighter(textView)) as ITagger<T>
            : null;
}

/// <summary>Tools › Options › Fonts and Colors › "Didyma Highlighted Name"; translucent, so it reads on light and dark themes.</summary>
[Export(typeof(EditorFormatDefinition))]
[Name(CaretHighlighter.NameFormat)]
[UserVisible(true)]
internal sealed class HighlightedNameFormat : MarkerFormatDefinition
{
    public HighlightedNameFormat()
    {
        DisplayName = "Didyma Highlighted Name";
        Fill = Frozen(Color.FromArgb(0x30, Brand.Accent.R, Brand.Accent.G, Brand.Accent.B));
        Border = new Pen(Frozen(Color.FromArgb(0x70, Brand.Accent.R, Brand.Accent.G, Brand.Accent.B)), 1);
        Border.Freeze();
        ZOrder = 5;
    }

    internal static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

/// <summary>Tools › Options › Fonts and Colors › "Didyma Matching Keyword".</summary>
[Export(typeof(EditorFormatDefinition))]
[Name(CaretHighlighter.PairFormat)]
[UserVisible(true)]
internal sealed class MatchingKeywordFormat : MarkerFormatDefinition
{
    public MatchingKeywordFormat()
    {
        DisplayName = "Didyma Matching Keyword";
        Fill = HighlightedNameFormat.Frozen(Color.FromArgb(0x40, Brand.Gold.R, Brand.Gold.G, Brand.Gold.B));
        Border = new Pen(HighlightedNameFormat.Frozen(Color.FromArgb(0x90, Brand.Gold.R, Brand.Gold.G, Brand.Gold.B)), 1);
        Border.Freeze();
        ZOrder = 5;
    }
}

/// <summary>
/// A moment after the caret stops: on BEGIN, END or CASE its partner keyword lights up; on a
/// name or @variable, every use of it in the batch. Strings, comments and keywords never do.
/// </summary>
internal sealed class CaretHighlighter : ITagger<TextMarkerTag>
{
    public const string NameFormat = "Didyma/HighlightedName";
    public const string PairFormat = "Didyma/MatchingKeyword";

    private static readonly TextMarkerTag NameTag = new(NameFormat);
    private static readonly TextMarkerTag PairTag = new(PairFormat);

    private readonly ITextView _view;
    private readonly DispatcherTimer _timer;
    private List<TagSpan<TextMarkerTag>> _marks = new();

    public CaretHighlighter(ITextView view)
    {
        _view = view;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
        _timer.Tick += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Update();
        };
        view.Caret.PositionChanged += Restart;
        view.TextBuffer.Changed += OnChanged;
        view.Closed += (_, _) =>
        {
            _timer.Stop();
            view.Caret.PositionChanged -= Restart;
            view.TextBuffer.Changed -= OnChanged;
        };
    }

    public event EventHandler<SnapshotSpanEventArgs>? TagsChanged;

    public IEnumerable<ITagSpan<TextMarkerTag>> GetTags(NormalizedSnapshotSpanCollection spans)
    {
        var marks = _marks;
        if (spans.Count == 0) yield break;
        foreach (var mark in marks)
        {
            // Marks of an older snapshot are dropped on the next update; never shown at shifted places.
            if (mark.Span.Snapshot == spans[0].Snapshot && spans.IntersectsWith(mark.Span)) yield return mark;
        }
    }

    private void Restart(object sender, EventArgs e)
    {
        _timer.Stop();
        _timer.Start();
    }

    private void OnChanged(object sender, TextContentChangedEventArgs e)
    {
        Set(new List<TagSpan<TextMarkerTag>>(), e.After);
        Restart(sender, e);
    }

    private void Update()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _timer.Stop();
        var caret = _view.Caret.Position.BufferPosition;
        var marks = new List<TagSpan<TextMarkerTag>>();
        try
        {
            var settings = UserSettings.Current;
            if (!_view.IsClosed && _view.Selection.IsEmpty && (settings.HighlightOccurrences || settings.HighlightPairs))
            {
                var text = caret.Snapshot.GetText();
                var pair = settings.HighlightPairs ? KeywordPairs.At(text, caret.Position) : null;
                if (pair is not null)
                {
                    marks.Add(Mark(caret.Snapshot, pair.Open, PairTag));
                    marks.Add(Mark(caret.Snapshot, pair.Close, PairTag));
                }
                else if (settings.HighlightOccurrences)
                {
                    foreach (var span in Occurrences.Find(text, caret.Position)) marks.Add(Mark(caret.Snapshot, span, NameTag));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Highlighting at the caret failed.", ex);
        }

        Set(marks, caret.Snapshot);
    }

    private void Set(List<TagSpan<TextMarkerTag>> marks, ITextSnapshot snapshot)
    {
        if (_marks.Count == 0 && marks.Count == 0) return;
        _marks = marks;
        TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(snapshot, 0, snapshot.Length)));
    }

    private static TagSpan<TextMarkerTag> Mark(ITextSnapshot snapshot, TextSpan span, TextMarkerTag tag) =>
        new(new SnapshotSpan(snapshot, span.Start, span.Length), tag);
}
