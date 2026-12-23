using System;
using System.Collections.Generic;
using System.Linq;

namespace Didyma.Core.Search;

/// <summary>How people read and pick a <see cref="CodeKind"/>.</summary>
public static class CodeKinds
{
    /// <summary>The types SQL Search filters by, in the order it lists them; a constraint is one type to its user, two to the index.</summary>
    public static IReadOnlyList<(string Label, IReadOnlyList<CodeKind> Kinds)> Groups { get; } = new (string, IReadOnlyList<CodeKind>)[]
    {
        ("Tables", new[] { CodeKind.Table }),
        ("Views", new[] { CodeKind.View }),
        ("Procedures", new[] { CodeKind.Procedure }),
        ("Functions", new[] { CodeKind.Function }),
        ("Triggers", new[] { CodeKind.Trigger }),
        ("Constraints", new[] { CodeKind.CheckConstraint, CodeKind.DefaultConstraint }),
        ("Computed columns", new[] { CodeKind.ComputedColumn }),
        ("Columns", new[] { CodeKind.Column }),
        ("Job steps", new[] { CodeKind.JobStep }),
    };

    /// <summary>One object's type in words.</summary>
    public static string Label(CodeKind kind) => kind switch
    {
        CodeKind.CheckConstraint => "Check constraint",
        CodeKind.DefaultConstraint => "Default constraint",
        CodeKind.ComputedColumn => "Computed column",
        CodeKind.JobStep => "Job step",
        _ => kind.ToString(),
    };

    /// <summary>The kinds a singular word stands for ("procedure", "constraint", "job"); null for no word or one that is not known.</summary>
    public static IReadOnlyCollection<CodeKind>? Named(string? word)
    {
        var name = (word ?? "").Trim();
        return name.ToLowerInvariant() switch
        {
            "column" => new[] { CodeKind.Column, CodeKind.ComputedColumn },
            "constraint" => new[] { CodeKind.CheckConstraint, CodeKind.DefaultConstraint },
            "job" => new[] { CodeKind.JobStep },
            _ => Enum.GetNames(typeof(CodeKind)).FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } match
                ? new[] { (CodeKind)Enum.Parse(typeof(CodeKind), match) }
                : null,
        };
    }
}
