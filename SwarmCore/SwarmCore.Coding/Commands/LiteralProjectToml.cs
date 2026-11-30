using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SwarmCore.Coding.Commands;

/// <summary>Small literal TOML subset for project metadata. Unsupported syntax fails closed.</summary>
internal sealed partial class LiteralProjectToml(string text)
{
    private const int MaxNesting = 16;
    private readonly Dictionary<string, Dictionary<string, object>> _tables = new(StringComparer.Ordinal) { [""] = new(StringComparer.Ordinal) };
    private readonly HashSet<string> _tablePaths = new(StringComparer.Ordinal);
    private readonly HashSet<string> _valuePaths = new(StringComparer.Ordinal);
    private string _table = "";
    private int _position;
    private char Current => _position < text.Length ? text[_position] : '\0';

    [GeneratedRegex(@"\A[+-]?(?:0|[1-9](?:_?[0-9])*)(?:\.[0-9](?:_?[0-9])*)?(?:[eE][+-]?[0-9](?:_?[0-9])*)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex DecimalLiteral();

    public static Dictionary<string, Dictionary<string, object>>? Read(string text)
    {
        var parser = new LiteralProjectToml(text);
        try
        {
            parser.ReadDocument();
            return parser._tables;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private void ReadDocument()
    {
        SkipLayout();
        while (Current != '\0')
        {
            if (Take('[')) ReadTable();
            else
            {
                var (key, value) = ReadAssignment(0);
                var path = Join(_table, key);
                if (_tablePaths.Contains(path) || !_valuePaths.Add(path)) throw new FormatException();
                _tables[_table].Add(key, value);
            }
            SkipHorizontal();
            if (Current == '#') SkipComment();
            if (!AtLineEnd()) throw new FormatException();
            SkipLayout();
        }
    }

    private void ReadTable()
    {
        var path = "";
        var parts = 0;
        do
        {
            if (++parts > MaxNesting) throw new FormatException();
            SkipHorizontal();
            path = Join(path, ReadKey());
            if (_valuePaths.Contains(path)) throw new FormatException();
            _tablePaths.Add(path);
            SkipHorizontal();
        } while (Take('.'));
        Expect(']');
        if (!_tables.TryAdd(path, new(StringComparer.Ordinal))) throw new FormatException();
        _table = path;
    }

    private (string Key, object Value) ReadAssignment(int depth)
    {
        var key = ReadKey();
        SkipHorizontal();
        Expect('=');
        SkipHorizontal();
        return (key, ReadValue(depth));
    }

    private string ReadKey()
    {
        if (Current is '\'' or '"')
        {
            var quoted = ReadString();
            if (quoted.Length == 0) throw new FormatException();
            return quoted;
        }
        var start = _position;
        while (char.IsAsciiLetterOrDigit(Current) || Current is '_' or '-') _position++;
        if (_position == start) throw new FormatException();
        return text[start.._position];
    }

    private object ReadValue(int depth)
    {
        if (depth >= MaxNesting) throw new FormatException();
        if (Current is '\'' or '"') return ReadString();
        if (Take('[')) return ReadArray(depth + 1);
        if (Take('{')) return ReadInlineTable(depth + 1);
        var start = _position;
        while (char.IsAsciiLetterOrDigit(Current) || Current is '+' or '-' or '_' or '.') _position++;
        var literal = text[start.._position];
        if (literal is "true" or "false" || DecimalLiteral().IsMatch(literal)) return NonString.Value;
        throw new FormatException();
    }

    private List<object> ReadArray(int depth)
    {
        var values = new List<object>();
        SkipLayout();
        while (!Take(']'))
        {
            values.Add(ReadValue(depth));
            SkipLayout();
            if (Take(']')) break;
            Expect(',');
            SkipLayout();
        }
        return values;
    }

    private object ReadInlineTable(int depth)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        SkipHorizontal();
        if (Take('}')) return NonString.Value;
        do
        {
            SkipHorizontal();
            var (key, _) = ReadAssignment(depth);
            if (!keys.Add(key)) throw new FormatException();
            SkipHorizontal();
        } while (Take(','));
        Expect('}');
        return NonString.Value;
    }

    private string ReadString()
    {
        var delimiter = text[_position++];
        var value = new StringBuilder();
        while (!Take(delimiter))
        {
            var character = Current;
            if ((char.IsControl(character) && character != '\t') || AtLineEnd()) throw new FormatException();
            _position++;
            if (character != '\\' || delimiter == '\'') value.Append(character);
            else value.Append(ReadEscape());
        }
        return value.ToString();
    }

    private string ReadEscape()
    {
        if (AtLineEnd()) throw new FormatException();
        return text[_position++] switch
        {
            '"' => "\"", '\\' => "\\", 'b' => "\b", 't' => "\t", 'n' => "\n", 'f' => "\f", 'r' => "\r",
            'u' => ReadUnicode(4), 'U' => ReadUnicode(8),
            _ => throw new FormatException(),
        };
    }

    private string ReadUnicode(int length)
    {
        if (length > text.Length - _position
            || !int.TryParse(text.AsSpan(_position, length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var scalar)
            || !Rune.IsValid(scalar)) throw new FormatException();
        _position += length;
        return new Rune(scalar).ToString();
    }

    private void SkipHorizontal()
    {
        while (Current is ' ' or '\t') _position++;
    }

    private void SkipLayout()
    {
        while (true)
        {
            SkipHorizontal();
            if (Current == '#') SkipComment();
            if (Take('\r')) Expect('\n');
            else if (!Take('\n')) return;
        }
    }

    private void SkipComment()
    {
        while (!AtLineEnd()) _position++;
    }

    private bool AtLineEnd() => Current is '\r' or '\n' or '\0';

    private bool Take(char character)
    {
        if (Current != character) return false;
        _position++;
        return true;
    }

    private void Expect(char character)
    {
        if (!Take(character)) throw new FormatException();
    }

    private static string Join(string path, string key)
    {
        var escaped = key.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(".", "\\.", StringComparison.Ordinal);
        return path.Length == 0 ? escaped : path + "." + escaped;
    }

    private enum NonString { Value }
}
