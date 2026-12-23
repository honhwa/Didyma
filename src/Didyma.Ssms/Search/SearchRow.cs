using System.Globalization;
using Didyma.Core.Completion;
using Didyma.Core.Search;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;

namespace Didyma.Ssms.Search;

/// <summary>One row of the results: an object, and whether its name or its code matched.</summary>
internal sealed class SearchRow
{
    public SearchRow(SearchHit hit)
    {
        Hit = hit;
        var o = hit.Object;
        // A column or constraint is read with its table, a step with its job.
        Object = o.Kind switch
        {
            CodeKind.JobStep => $"{o.Parent} \u203A {o.Name}",
            CodeKind.Column or CodeKind.ComputedColumn => $"{CodeScript.TableOf(o)}.{o.Name}",
            _ => o.Name,
        };
        InCode = hit.MatchKind == "Code";
    }

    public SearchHit Hit { get; }
    public bool InCode { get; }
    public string Object { get; }
    public string Schema => Hit.Object.Schema;
    public string Database => Hit.Object.Database;
    public string Type => CodeKinds.Label(Hit.Object.Kind);
    public string MatchesOn => InCode ? "Code" : "Name";
    public int Hits => Hit.HitCount;
    public int Line => InCode ? Hit.FirstLine : 0;
    public string LineText => InCode ? Hit.FirstLine.ToString("N0", CultureInfo.CurrentCulture) : "";
    public string Detail => InCode ? Hit.Detail : "";

    public string FullName
    {
        get
        {
            var o = Hit.Object;
            if (o.Kind == CodeKind.JobStep) return Object;
            var name = o.Kind is CodeKind.Column or CodeKind.ComputedColumn
                ? $"{SqlIdentifier.Quote(CodeScript.TableOf(o))}.{SqlIdentifier.Quote(o.Name)}"
                : SqlIdentifier.Quote(o.Name);
            return $"{SqlIdentifier.Quote(o.Database)}.{(o.Schema.Length == 0 ? "" : SqlIdentifier.Quote(o.Schema) + ".")}{name}";
        }
    }

    public ImageMoniker Icon => Hit.Object.Kind switch
    {
        CodeKind.Table => KnownMonikers.Table,
        CodeKind.View => KnownMonikers.View,
        CodeKind.Procedure => KnownMonikers.StoredProcedure,
        CodeKind.Function => KnownMonikers.TableFunction,
        CodeKind.Trigger => KnownMonikers.Trigger,
        CodeKind.CheckConstraint => KnownMonikers.CheckConstraint,
        CodeKind.DefaultConstraint => KnownMonikers.DefaultConstraint,
        CodeKind.ComputedColumn => KnownMonikers.ComputedColumn,
        CodeKind.Column => KnownMonikers.DatabaseColumn,
        _ => KnownMonikers.TransferJob,
    };

    /// <summary>Whether the other row stands for the same object and match, though its server may have been read again since.</summary>
    public bool Same(SearchRow other) => InCode == other.InCode && Hit.Object.Kind == other.Hit.Object.Kind && Object == other.Object && Schema == other.Schema && Database == other.Database;
}
