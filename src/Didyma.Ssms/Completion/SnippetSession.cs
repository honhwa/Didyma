using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using Didyma.Core.Snippets;

namespace Didyma.Ssms.Completion;

/// <summary>Declares the layer snippet fields are outlined on, under the text.</summary>
[Export(typeof(IWpfTextViewCreationListener))]
[ContentType("SQL")]
[TextViewRole(PredefinedTextViewRoles.Editable)]
internal sealed class SnippetFieldLayer : IWpfTextViewCreationListener
{
    public const string Name = "DidymaSnippetFields";

#pragma warning disable CS0649, CS0169 // MEF reads the attributes of this field; it is never assigned
    [Export(typeof(AdornmentLayerDefinition))]
    [Name(Name)]
    [Order(Before = PredefinedAdornmentLayers.Text)]
    private AdornmentLayerDefinition? _layer;
#pragma warning restore CS0649, CS0169

    public void TextViewCreated(IWpfTextView textView)
    {
    }
}

/// <summary>
/// The fields of a snippet just inserted: Tab and Shift+Tab move between them, typing in one
/// changes every place with the same name, Enter puts the caret where the snippet wants it, and
/// Esc or a click elsewhere just ends. The fields are outlined while the session lasts.
/// </summary>
internal sealed class SnippetSession
{
    private static readonly object Key = typeof(SnippetSession);
    private static readonly Brush Outline = Frozen(Color.FromArgb(0xC0, 0x8C, 0x7B, 0xFF));
    private static readonly Brush CurrentFill = Frozen(Color.FromArgb(0x30, 0x8C, 0x7B, 0xFF));

    private readonly IWpfTextView _view;
    private readonly List<(string Name, ITrackingSpan Span)> _fields;
    private readonly List<string> _names;
    private readonly ITrackingPoint _finish;
    private readonly IAdornmentLayer _layer;
    private int _current;
    private bool _mirrorPending;
    private bool _mirroring;

    private SnippetSession(IWpfTextView view, IReadOnlyList<SnippetField> fields, int finish)
    {
        _view = view;
        var snapshot = view.TextSnapshot;
        // Edge-inclusive, so typing at either end of a field stays inside it.
        _fields = fields.Select(f => (f.Name, snapshot.CreateTrackingSpan(f.Start, f.Length, SpanTrackingMode.EdgeInclusive))).ToList();
        _names = fields.Select(f => f.Name).Distinct().ToList();
        _finish = snapshot.CreateTrackingPoint(Math.Max(0, Math.Min(finish, snapshot.Length)), PointTrackingMode.Positive);
        _layer = view.GetAdornmentLayer(SnippetFieldLayer.Name);
        view.TextBuffer.Changed += OnChanged;
        view.TextBuffer.PostChanged += OnPostChanged;
        view.Caret.PositionChanged += OnCaretMoved;
        view.LayoutChanged += OnLayout;
        view.Closed += OnClosed;
    }

    public static SnippetSession? For(ITextView view) => view.Properties.TryGetProperty(Key, out SnippetSession session) ? session : null;

    public static void Start(IWpfTextView view, IReadOnlyList<SnippetField>? fields, int finish)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        For(view)?.End(moveCaret: false);
        if (fields is not { Count: > 0 }) return;
        var session = new SnippetSession(view, fields, finish);
        view.Properties[Key] = session;
        session.Select(0);
    }

    public void Next() => Select((_current + 1) % _names.Count);

    public void Previous() => Select((_current - 1 + _names.Count) % _names.Count);

    /// <summary>Ends the session; Enter also moves the caret to the snippet's $cursor$.</summary>
    public void End(bool moveCaret = true)
    {
        _view.TextBuffer.Changed -= OnChanged;
        _view.TextBuffer.PostChanged -= OnPostChanged;
        _view.Caret.PositionChanged -= OnCaretMoved;
        _view.LayoutChanged -= OnLayout;
        _view.Closed -= OnClosed;
        _layer.RemoveAllAdornments();
        _view.Properties.RemoveProperty(Key);
        if (!moveCaret || _view.IsClosed) return;
        _view.Selection.Clear();
        _view.Caret.MoveTo(_finish.GetPoint(_view.TextSnapshot));
    }

    private IEnumerable<SnapshotSpan> Occurrences(string name) =>
        _fields.Where(f => f.Name == name).Select(f => f.Span.GetSpan(_view.TextSnapshot));

    private void Select(int index)
    {
        _current = index;
        var span = Occurrences(_names[index]).First();
        _view.Selection.Select(span, isReversed: false);
        _view.Caret.MoveTo(span.End);
        Draw();
    }

    private void OnChanged(object sender, TextContentChangedEventArgs e)
    {
        if (_mirroring) return;
        var fields = _fields.Select(f => f.Span.GetSpan(e.After)).ToList();
        // An edit outside every field ends the session: the snippet is no longer being filled in.
        if (e.Changes.Any(c => !fields.Any(f => f.Start <= c.NewPosition && c.NewEnd <= f.End)))
        {
            End(moveCaret: false);
            return;
        }

        _mirrorPending = true;
    }

    /// <summary>After an edit inside a field, the other places with that name take its new text; the buffer can be edited again here.</summary>
    private void OnPostChanged(object sender, EventArgs e)
    {
        if (!_mirrorPending || _mirroring) return;
        _mirrorPending = false;
        var caret = _view.Caret.Position.BufferPosition;
        var name = _fields.FirstOrDefault(f => f.Span.GetSpan(caret.Snapshot).Contains(caret) || f.Span.GetSpan(caret.Snapshot).End == caret).Name;
        if (name is null) return;
        var occurrences = Occurrences(name).ToList();
        var typed = occurrences.First(o => o.Contains(caret) || o.End == caret).GetText();
        if (occurrences.All(o => o.GetText() == typed))
        {
            Draw();
            return;
        }

        _mirroring = true;
        try
        {
            using var edit = _view.TextBuffer.CreateEdit();
            foreach (var o in occurrences.Where(o => !(o.Contains(caret) || o.End == caret)).OrderByDescending(o => o.Start.Position))
            {
                edit.Replace(o, typed);
            }

            edit.Apply();
        }
        finally
        {
            _mirroring = false;
        }

        Draw();
    }

    private void OnCaretMoved(object sender, CaretPositionChangedEventArgs e)
    {
        var caret = e.NewPosition.BufferPosition;
        if (!_fields.Any(f => { var s = f.Span.GetSpan(caret.Snapshot); return s.Start <= caret && caret <= s.End; })) End(moveCaret: false);
    }

    private void OnLayout(object sender, TextViewLayoutChangedEventArgs e) => Draw();

    private void OnClosed(object sender, EventArgs e) => End(moveCaret: false);

    private void Draw()
    {
        _layer.RemoveAllAdornments();
        if (_view.TextViewLines is null) return;
        foreach (var (name, tracking) in _fields)
        {
            var span = tracking.GetSpan(_view.TextSnapshot);
            var geometry = _view.TextViewLines.GetMarkerGeometry(span.Length == 0 ? new SnapshotSpan(span.Start, 0) : span);
            if (geometry is null) continue;
            var box = new Path
            {
                Data = geometry,
                Stroke = Outline,
                StrokeThickness = 1,
                Fill = name == _names[_current] ? CurrentFill : Brushes.Transparent,
                IsHitTestVisible = false,
            };
            _layer.AddAdornment(AdornmentPositioningBehavior.TextRelative, span, null, box, null);
        }
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

/// <summary>The values a snippet's $DATE$, $TIME$, $USER$, $LOGIN$, $SERVER$ and $DB$ take, for the query window in use.</summary>
internal static class SnippetVariables
{
    public static IReadOnlyDictionary<string, string> Current()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var now = DateTime.Now;
        var window = ActiveConnection.Describe();
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["DATE"] = now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            ["TIME"] = now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            ["USER"] = Environment.UserName,
            ["LOGIN"] = window?.Login ?? "",
            ["SERVER"] = window?.Server ?? "",
            ["DB"] = window?.Database ?? "",
        };
    }
}
