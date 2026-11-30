namespace SwarmCore.Abstractions.IO;

/// <summary>Quoted CSV cells that stay text when opened in a spreadsheet.</summary>
public static class PortableCsv
{
    public static string Cell(string? value)
    {
        value ??= "";
        if (value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@') value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
    public static string Row(params string?[] values) => string.Join(',', values.Select(Cell)) + "\r\n";
}
