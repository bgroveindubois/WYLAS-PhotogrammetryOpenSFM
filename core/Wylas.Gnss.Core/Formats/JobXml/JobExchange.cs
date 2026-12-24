namespace Wylas.Gnss.Core.Formats.JobXml;

internal static class JobExchange
{
    internal static string Csv(string? value)
    {
        value ??= string.Empty;
        var trimmed = value.AsSpan().TrimStart();
        if (value.StartsWith('\t') || value.StartsWith('\r') || value.StartsWith('\n') ||
            !trimmed.IsEmpty && trimmed[0] is '=' or '+' or '-' or '@')
            value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
