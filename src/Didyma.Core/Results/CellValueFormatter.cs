using System;
using System.IO;
using System.Text;
using System.Xml;

namespace Didyma.Core.Results;

public enum CellValueKind
{
    Text,
    Json,
    Xml,
}

/// <summary>A cell's value for the cell viewer: pretty-printed when it is valid JSON or XML, as it is otherwise.</summary>
public static class CellValueFormatter
{
    public static (CellValueKind Kind, string Text) Pretty(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length > 1 && trimmed[0] is '{' or '[' && JsonPrinter.TryFormat(trimmed, out var json)) return (CellValueKind.Json, json);
        if (trimmed.Length > 1 && trimmed[0] == '<' && TryXml(trimmed, out var xml)) return (CellValueKind.Xml, xml);
        return (CellValueKind.Text, value);
    }

    // Fragments too: FOR XML without ROOT gives several top-level elements.
    private static bool TryXml(string value, out string formatted)
    {
        formatted = "";
        var read = new XmlReaderSettings { ConformanceLevel = ConformanceLevel.Fragment, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true };
        var write = new XmlWriterSettings { ConformanceLevel = ConformanceLevel.Auto, Indent = true, IndentChars = "  ", NewLineChars = "\r\n", NewLineHandling = NewLineHandling.None, OmitXmlDeclaration = true };
        var text = new StringBuilder();
        try
        {
            using (var reader = XmlReader.Create(new StringReader(value), read))
            using (var writer = XmlWriter.Create(text, write))
            {
                writer.WriteNode(reader, defattr: true);
            }
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException)
        {
            return false;
        }

        formatted = text.ToString();
        return true;
    }

    /// <summary>Validates JSON (RFC 8259) while re-indenting it with two spaces; strings and numbers are copied as written.</summary>
    private sealed class JsonPrinter
    {
        // Deeper nesting is shown as text rather than risk the stack.
        private const int MaxDepth = 256;

        private readonly string _s;
        private readonly StringBuilder _out = new();
        private int _i;

        private JsonPrinter(string s) => _s = s;

        public static bool TryFormat(string s, out string formatted)
        {
            var printer = new JsonPrinter(s);
            var ok = printer.Value(0);
            printer.SkipSpace();
            ok = ok && printer._i == s.Length;
            formatted = ok ? printer._out.ToString() : "";
            return ok;
        }

        private bool Value(int depth)
        {
            SkipSpace();
            if (_i >= _s.Length || depth > MaxDepth) return false;
            return _s[_i] switch
            {
                '{' => Container(depth, '}', members: true),
                '[' => Container(depth, ']', members: false),
                '"' => String(),
                _ => Word("true") || Word("false") || Word("null") || Number(),
            };
        }

        private bool Container(int depth, char close, bool members)
        {
            _out.Append(_s[_i++]);
            SkipSpace();
            if (Take(close))
            {
                _out.Append(close);
                return true;
            }

            while (true)
            {
                NewLine(depth + 1);
                if (members)
                {
                    SkipSpace();
                    if (!Peek('"') || !String()) return false;
                    SkipSpace();
                    if (!Take(':')) return false;
                    _out.Append(": ");
                }

                if (!Value(depth + 1)) return false;
                SkipSpace();
                if (Take(','))
                {
                    _out.Append(',');
                    continue;
                }

                if (!Take(close)) return false;
                NewLine(depth);
                _out.Append(close);
                return true;
            }
        }

        private bool String()
        {
            var start = _i++;
            while (_i < _s.Length)
            {
                var c = _s[_i++];
                if (c == '"')
                {
                    _out.Append(_s, start, _i - start);
                    return true;
                }

                if (c < ' ') return false;
                if (c != '\\') continue;
                if (_i >= _s.Length) return false;
                var escape = _s[_i++];
                if (escape == 'u')
                {
                    for (var k = 0; k < 4; k++)
                    {
                        if (_i >= _s.Length || !Uri.IsHexDigit(_s[_i++])) return false;
                    }
                }
                else if ("\"\\/bfnrt".IndexOf(escape) < 0)
                {
                    return false;
                }
            }

            return false;
        }

        private bool Word(string word)
        {
            if (string.CompareOrdinal(_s, _i, word, 0, word.Length) != 0) return false;
            _i += word.Length;
            _out.Append(word);
            return true;
        }

        private bool Number()
        {
            var start = _i;
            Take('-');
            if (!Take('0') && !Digits()) return false;
            if (Take('.') && !Digits()) return false;
            if (Take('e') || Take('E'))
            {
                if (!Take('+')) Take('-');
                if (!Digits()) return false;
            }

            _out.Append(_s, start, _i - start);
            return true;
        }

        private bool Digits()
        {
            var start = _i;
            while (_i < _s.Length && _s[_i] >= '0' && _s[_i] <= '9') _i++;
            return _i > start;
        }

        private bool Peek(char c) => _i < _s.Length && _s[_i] == c;

        private bool Take(char c)
        {
            if (!Peek(c)) return false;
            _i++;
            return true;
        }

        private void SkipSpace()
        {
            while (_i < _s.Length && _s[_i] is ' ' or '\t' or '\r' or '\n') _i++;
        }

        private void NewLine(int depth) => _out.Append("\r\n").Append(' ', depth * 2);
    }
}
