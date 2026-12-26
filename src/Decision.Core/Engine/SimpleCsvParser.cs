using System.Text;

namespace Decision.Core.Engine;

public static class SimpleCsvParser
{
    public static List<Dictionary<string, object?>> ParseToRecords(string csvText, string? sourceName = null, char delimiter = ',')
    {
        var rows = ParseRows(csvText, delimiter);
        if (rows.Count == 0)
        {
            return [];
        }

        var rawHeaders = rows[0];
        var headers = new List<string>(rawHeaders.Count);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < rawHeaders.Count; i++)
        {
            var h = rawHeaders[i].Trim();
            if (string.IsNullOrEmpty(h))
            {
                h = $"col{i + 1}";
            }

            var candidate = h;
            var suffix = 2;
            while (!used.Add(candidate))
            {
                candidate = $"{h}_{suffix++}";
            }

            headers.Add(candidate);
        }

        var records = new List<Dictionary<string, object?>>();
        for (var r = 1; r < rows.Count; r++)
        {
            var row = rows[r];
            if (row.Count == 1 && string.IsNullOrWhiteSpace(row[0]))
            {
                continue;
            }

            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(sourceName) && !used.Contains("source"))
            {
                dict["source"] = sourceName;
            }

            for (var c = 0; c < headers.Count; c++)
            {
                dict[headers[c]] = c < row.Count ? row[c] : string.Empty;
            }

            records.Add(dict);
        }

        return records;
    }

    public static List<List<string>> ParseRows(string csvText, char delimiter = ',')
    {
        var rows = new List<List<string>>();
        if (string.IsNullOrEmpty(csvText))
        {
            return rows;
        }

        var span = csvText.AsSpan();
        if (span.Length > 0 && span[0] == '\uFEFF')
        {
            span = span[1..];
        }

        var currentRow = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < span.Length; i++)
        {
            var ch = span[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < span.Length && span[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(ch);
                }
            }
            else
            {
                if (ch == '"')
                {
                    inQuotes = true;
                }
                else if (ch == delimiter)
                {
                    currentRow.Add(field.ToString());
                    field.Clear();
                }
                else if (ch == '\r')
                {
                    if (i + 1 < span.Length && span[i + 1] == '\n')
                    {
                        i++;
                    }

                    currentRow.Add(field.ToString());
                    field.Clear();
                    rows.Add(currentRow);
                    currentRow = [];
                }
                else if (ch == '\n')
                {
                    currentRow.Add(field.ToString());
                    field.Clear();
                    rows.Add(currentRow);
                    currentRow = [];
                }
                else
                {
                    field.Append(ch);
                }
            }
        }

        if (field.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(field.ToString());
            rows.Add(currentRow);
        }

        return rows;
    }
}
