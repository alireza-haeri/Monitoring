namespace Web.Monitoring.Metrics;

/// <summary>
/// Turns the label part of a series into JSON: <c>status="2xx",method="GET"</c> becomes
/// <c>{"status":"2xx","method":"GET"}</c>. JSON is what lets a Grafana panel read a single
/// label with <c>JSON_VALUE(Labels, '$.method')</c> instead of matching text.
/// </summary>
internal static class PrometheusLabels
{
    /// <summary>Returns null when the series has no labels, or when the text is not understood.</summary>
    public static string? ToJson(string labelText)
    {
        if (string.IsNullOrWhiteSpace(labelText))
        {
            return null;
        }

        var json = new StringBuilder();
        var index = 0;

        while (index < labelText.Length)
        {
            while (index < labelText.Length && (labelText[index] == ',' || char.IsWhiteSpace(labelText[index])))
            {
                index++;
            }

            if (index >= labelText.Length)
            {
                break;
            }

            var equals = labelText.IndexOf('=', index);
            if (equals < 0)
            {
                return null;
            }

            var key = labelText[index..equals].Trim();

            var valueStart = equals + 1;
            while (valueStart < labelText.Length && char.IsWhiteSpace(labelText[valueStart]))
            {
                valueStart++;
            }

            if (valueStart >= labelText.Length || labelText[valueStart] != '"')
            {
                return null;
            }

            if (!TryReadQuotedValue(labelText, valueStart + 1, out var value, out index))
            {
                return null;
            }

            if (json.Length > 0)
            {
                json.Append(',');
            }

            json.Append(JsonSerializer.Serialize(key)).Append(':').Append(JsonSerializer.Serialize(value));
        }

        return json.Length == 0 ? null : json.Insert(0, '{').Append('}').ToString();
    }

    /// <summary>Reads a value that follows an opening quote, and reports where it ended.</summary>
    private static bool TryReadQuotedValue(string labelText, int start, out string value, out int nextIndex)
    {
        var builder = new StringBuilder();
        var escaped = false;
        nextIndex = start;

        while (nextIndex < labelText.Length)
        {
            var character = labelText[nextIndex++];

            if (escaped)
            {
                builder.Append(Unescape(character));
                escaped = false;
                continue;
            }

            if (character == '\\')
            {
                escaped = true;
                continue;
            }

            if (character == '"')
            {
                value = builder.ToString();
                return true;
            }

            builder.Append(character);
        }

        value = string.Empty;
        return false;
    }

    private static char Unescape(char character) => character switch
    {
        'n' => '\n',
        't' => '\t',
        'r' => '\r',
        // Every other escape - "\\" and "\"" included - stands for the character itself.
        _ => character
    };
}
