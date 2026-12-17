using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;
using Didyma.Core.Navigation;
using Didyma.Ssms.Options;

namespace Didyma.Ssms.Editor;

[Export(typeof(ITaggerProvider))]
[ContentType("SQL")]
[TagType(typeof(IOutliningRegionTag))]
internal sealed class RegionTaggerProvider : ITaggerProvider
{
    public ITagger<T>? CreateTagger<T>(ITextBuffer buffer) where T : ITag =>
        buffer.Properties.GetOrCreateSingletonProperty(() => new RegionTagger(buffer)) as ITagger<T>;
}

/// <summary>"--region name" … "--endregion" become collapsible regions that show their name when collapsed.</summary>
internal sealed class RegionTagger : ITagger<IOutliningRegionTag>
{
    private const int HintLines = 30;

    private ITextSnapshot? _snapshot;
    private IReadOnlyList<NamedRegion> _regions = Array.Empty<NamedRegion>();
    private string _shape = "";

    public RegionTagger(ITextBuffer buffer) => buffer.Changed += OnChanged;

    public event EventHandler<SnapshotSpanEventArgs>? TagsChanged;

    public IEnumerable<ITagSpan<IOutliningRegionTag>> GetTags(NormalizedSnapshotSpanCollection spans)
    {
        if (spans.Count == 0 || !UserSettings.Current.NamedRegions) yield break;
        var snapshot = spans[0].Snapshot;
        foreach (var region in RegionsOf(snapshot))
        {
            var span = new SnapshotSpan(snapshot, region.Start, region.End - region.Start);
            if (!spans.IntersectsWith(span)) continue;
            var lines = span.GetText().Split('\n');
            var hint = string.Join("\n", lines.Take(HintLines)) + (lines.Length > HintLines ? "\n…" : "");
            yield return new TagSpan<IOutliningRegionTag>(span,
                new OutliningRegionTag(false, false, region.Name.Length > 0 ? region.Name : "region", hint));
        }
    }

    private IReadOnlyList<NamedRegion> RegionsOf(ITextSnapshot snapshot)
    {
        if (_snapshot != snapshot)
        {
            _regions = NamedRegions.Find(snapshot.GetText());
            _snapshot = snapshot;
        }

        return _regions;
    }

    /// <summary>Retags the whole buffer only when an edit changes which lines regions start and end on, or their names.</summary>
    private void OnChanged(object sender, TextContentChangedEventArgs e)
    {
        try
        {
            var snapshot = e.After;
            var shape = string.Join("|", RegionsOf(snapshot).Select(r =>
                $"{snapshot.GetLineNumberFromPosition(r.Start)},{snapshot.GetLineNumberFromPosition(r.End)},{r.Name}"));
            if (shape == _shape) return;
            _shape = shape;
            TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(snapshot, 0, snapshot.Length)));
        }
        catch (Exception ex)
        {
            Log.Error("Named regions could not be updated.", ex);
        }
    }
}
