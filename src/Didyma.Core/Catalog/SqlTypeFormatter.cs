using System;

namespace Didyma.Core.Catalog;

/// <summary>Formats a column type from sys.columns the way a person writes it: NVARCHAR(150).</summary>
public static class SqlTypeFormatter
{
    public static string Format(string type, short maxLength, byte precision, byte scale)
    {
        var upper = type.ToUpperInvariant();
        switch (upper)
        {
            case "CHAR":
            case "VARCHAR":
            case "BINARY":
            case "VARBINARY":
                return $"{upper}({(maxLength == -1 ? "MAX" : maxLength.ToString())})";
            case "NCHAR":
            case "NVARCHAR":
                // sys.columns counts bytes; NCHAR/NVARCHAR store two per character.
                return $"{upper}({(maxLength == -1 ? "MAX" : (maxLength / 2).ToString())})";
            case "DECIMAL":
            case "NUMERIC":
                return $"{upper}({precision},{scale})";
            case "DATETIME2":
            case "TIME":
            case "DATETIMEOFFSET":
                return $"{upper}({scale})";
            default:
                return upper;
        }
    }

    internal static string QuoteName(string name) => "[" + name.Replace("]", "]]") + "]";

    internal static bool IsTrue(object value) => value is bool b ? b : Convert.ToInt32(value) != 0;
}
