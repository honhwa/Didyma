using System;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel.Composition;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using Didyma.Core.Catalog;
using Didyma.Core.Completion;
using Didyma.Core.Functions;
using Didyma.Core.Parsing;
using Didyma.Ssms.Catalog;
using Didyma.Ssms.Options;

namespace Didyma.Ssms.Completion;

[Export(typeof(IWpfTextViewCreationListener))]
[ContentType("SQL")]
[TextViewRole(PredefinedTextViewRoles.Editable)]
internal sealed class SignatureHintProvider : IWpfTextViewCreationListener
{
    public const string LayerName = "DidymaSignatureHint";

#pragma warning disable CS0649, CS0169 // MEF reads the attributes of this field; it is never assigned
    [Export(typeof(AdornmentLayerDefinition))]
    [Name(LayerName)]
    [Order(After = PredefinedAdornmentLayers.Caret)]
    private AdornmentLayerDefinition? _layer;
#pragma warning restore CS0649, CS0169

    public void TextViewCreated(IWpfTextView textView) =>
        textView.Properties.GetOrCreateSingletonProperty(() => new SignatureHint(textView));
}

/// <summary>
/// Inside a built-in function's parentheses, a line above the caret shows its parameters with
/// the one being typed in bold: DATEADD(datepart, <b>number</b>, date).
/// </summary>
internal sealed class SignatureHint
{
    private readonly IWpfTextView _view;
    private readonly IAdornmentLayer _layer;
    private readonly DispatcherTimer _timer;

    public SignatureHint(IWpfTextView view)
    {
        _view = view;
        _layer = view.GetAdornmentLayer(SignatureHintProvider.LayerName);
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
        _timer.Tick += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Show();
        };
        view.Caret.PositionChanged += Restart;
        view.TextBuffer.Changed += Restart;
        view.LostAggregateFocus += Hide;
        view.Closed += (_, _) =>
        {
            _timer.Stop();
            view.Caret.PositionChanged -= Restart;
            view.TextBuffer.Changed -= Restart;
            view.LostAggregateFocus -= Hide;
        };
    }

    private void Restart(object sender, EventArgs e)
    {
        _timer.Stop();
        _timer.Start();
    }

    private void Hide(object sender, EventArgs e)
    {
        _timer.Stop();
        _layer.RemoveAllAdornments();
    }

    private void Show()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _timer.Stop();
        _layer.RemoveAllAdornments();
        try
        {
            if (!UserSettings.Current.SignatureHelp || _view.IsClosed || !_view.HasAggregateFocus || !_view.Selection.IsEmpty) return;
            var caret = _view.Caret.Position.BufferPosition;
            var context = ContextAnalyzer.Analyze(caret.Snapshot.GetText(), caret.Position);
            if (context.InsideStringOrComment || Signature(context, caret.Snapshot.GetText(), caret.Position) is not { } signature) return;
            var (name, parameters, argument, start, open, close, description) = signature;

            var label = new TextBlock { FontFamily = new System.Windows.Media.FontFamily("Consolas, Cascadia Mono, Courier New") };
            label.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolTipTextBrushKey);
            label.Inlines.Add(new Run(name + open));
            var current = Math.Min(argument, parameters.Count - 1);
            for (var i = 0; i < parameters.Count; i++)
            {
                if (i > 0) label.Inlines.Add(new Run(", "));
                label.Inlines.Add(i == current
                    ? new Run(parameters[i]) { FontWeight = FontWeights.Bold, Foreground = Brand.AccentBrush }
                    : new Run(parameters[i]));
            }

            label.Inlines.Add(new Run(close));
            if (description.Length > 0) label.Inlines.Add(new Run("   " + description) { FontFamily = Brand.Font, FontStyle = FontStyles.Italic });
            label.FontSize = Math.Max(11, _view.FormattedLineSource.DefaultTextProperties.FontRenderingEmSize * 0.85);

            var badge = new Border { CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), Padding = new Thickness(6, 1, 6, 2), Child = label, IsHitTestVisible = false };
            badge.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolTipBrushKey);
            badge.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolTipBorderBrushKey);
            badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            // Above the line of the caret, at the function's name when it is on that line; below when the view's top is in the way.
            var line = _view.TextViewLines.GetTextViewLineContainingBufferPosition(caret);
            if (line is null) return;
            var left = start >= line.Start.Position && start < line.End.Position
                ? line.GetCharacterBounds(new Microsoft.VisualStudio.Text.SnapshotPoint(caret.Snapshot, start)).Left
                : _view.Caret.Left;
            var top = line.Top - badge.DesiredSize.Height - 2;
            if (top < _view.ViewportTop) top = line.Bottom + 2;
            Canvas.SetLeft(badge, left);
            Canvas.SetTop(badge, top);
            _layer.AddAdornment(AdornmentPositioningBehavior.TextRelative, line.Extent, null, badge, null);
        }
        catch (Exception ex)
        {
            Log.Error("The function signature could not be shown.", ex);
        }
    }

    /// <summary>
    /// What to show: a built-in function, or a user function or procedure from the loaded catalog
    /// (a call "dbo.Fn(" or "EXEC dbo.Proc a, |"). Never waits on the server.
    /// </summary>
    private static (string Name, IReadOnlyList<string> Parameters, int Argument, int Start, string Open, string Close, string Description)? Signature(CaretContext context, string text, int caret)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (context.Call is { } call && SqlFunctions.Find(call.Name) is { Parameters: { Count: > 0 } builtIn } function)
        {
            return (function.Name, builtIn, call.Argument, call.Start, "(", ")", function.Description);
        }

        if (context.Call is null && context.Exec is null && context.Values is null) return null;

        // INSERT ... VALUES (1, |): which column this value goes to; the written list needs no catalog.
        if (context.Values is { Columns: { Count: > 0 } written } row)
        {
            return ("INSERT " + row.Target.Name, written, row.Argument, -1, " (", ")", "");
        }
        var connection = ActiveConnection.Capture();
        if (connection is null) return null;
        var catalog = CatalogStore.For(connection);
        var database = context.UseDatabase ?? connection.Database;
        static IReadOnlyList<string> Describe(DbObject routine) =>
            (routine.Parameters ?? Array.Empty<ParameterInfo>()).Select(p => $"{p.Name} {p.Type}{(p.Output ? " OUTPUT" : "")}").ToList();

        if (context.Values is { } values &&
            ScopeResolver.Resolve(values.Target, catalog, database, ScriptCatalog.Build(text, caret, catalog, database).Database) is { } target)
        {
            var columns = target.Object.Columns.Where(c => c.Insertable && !c.Identity).Select(c => $"{c.Name} {c.Type}").ToList();
            return columns.Count == 0 ? null : ("INSERT " + target.Object.Name, columns, values.Argument, -1, " (", ")", "");
        }

        if (context.Exec is { } exec && Routines.Find(exec.Name, catalog, database, o => o.Kind == ObjectKind.Procedure) is { Parameters.Count: > 0 } procedure)
        {
            return (string.Join(".", exec.Name), Describe(procedure), exec.Argument, -1, " ", "", "");
        }

        if (context.Call is { } userCall && Routines.Find(new[] { userCall.Name }, catalog, database, o => o.Kind is ObjectKind.ScalarFunction or ObjectKind.TableFunction) is { Parameters.Count: > 0 } userFunction)
        {
            return ($"{userFunction.Schema}.{userFunction.Name}", Describe(userFunction), userCall.Argument, userCall.Start, "(", ")", "");
        }

        return null;
    }
}
