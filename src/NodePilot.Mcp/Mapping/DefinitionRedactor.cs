using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NodePilot.Core.WorkflowDefinitions;

namespace NodePilot.Mcp.Mapping;

/// <summary>
/// Masks secret-bearing config values inside a workflow definition before it is handed to the
/// agent. The NodePilot API only redacts the definition for non-privileged (Viewer) roles —
/// an Admin/Operator service account (which the MCP server typically runs as) receives the RAW
/// DefinitionJson with inline webhook secrets / API keys / passwords. This re-applies the same
/// masking the API uses for Viewers, using the shared Core key set
/// (<see cref="WorkflowSecretKeys.SecretConfigKeys"/>), so secrets never reach the model.
/// </summary>
public static class DefinitionRedactor
{
    /// <summary>Return a redacted copy of the definition with secret config values masked to "***".
    /// Thin wrapper over the shared Core walk so the MCP redaction can never drift from the API/AI
    /// paths.</summary>
    public static JsonNode Redact(JsonElement root) => WorkflowSecretRedactor.Redact(root);

    /// <summary>
    /// Applies <see cref="Redact"/> to every workflow definition inside a SQL result cell. Detection
    /// is by content, so an alias, an aggregate or JSON nesting does not bypass it; a cut-off
    /// definition that no longer parses is masked whole. Any other cell is returned unchanged.
    /// </summary>
    public static object? RedactSqlCell(object? cell)
    {
        if (cell is not JsonElement element) return cell;
        var redacted = RedactEmbedded(element, out var changed);
        return changed ? redacted : cell;
    }

    // Rebuilds the value with each embedded definition redacted; changed reports whether one was found.
    private static JsonNode? RedactEmbedded(JsonElement value, out bool changed)
    {
        changed = false;
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
            {
                var text = value.GetString() ?? string.Empty;
                var redactedText = RedactText(text);
                changed = !ReferenceEquals(redactedText, text);
                return JsonValue.Create(redactedText);
            }
            case JsonValueKind.Object when IsDefinition(value):
                changed = true;
                return Redact(value);
            case JsonValueKind.Object:
            {
                var result = new JsonObject();
                foreach (var property in value.EnumerateObject())
                {
                    result[property.Name] = RedactEmbedded(property.Value, out var propertyChanged);
                    changed |= propertyChanged;
                }
                return result;
            }
            case JsonValueKind.Array:
            {
                var result = new JsonArray();
                foreach (var item in value.EnumerateArray())
                {
                    result.Add(RedactEmbedded(item, out var itemChanged));
                    changed |= itemChanged;
                }
                return result;
            }
            default:
                return JsonSerializer.SerializeToNode(value);
        }
    }

    // Definitions are stored as JSON text, so a string cell is parsed before it is inspected.
    // Returns the same instance when the text holds no definition.
    private static string RedactText(string text)
    {
        var trimmed = text.AsSpan().TrimStart();
        if (trimmed.IsEmpty || (trimmed[0] != '{' && trimmed[0] != '[')) return text;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return StartsAsDefinition(text) ? WorkflowSecretMask.Value : text;
        }

        using (document)
        {
            var redacted = RedactEmbedded(document.RootElement, out var changed);
            return changed && redacted is not null ? redacted.ToJsonString() : text;
        }
    }

    private static bool IsDefinition(JsonElement value)
        => (value.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
           || (value.TryGetProperty("edges", out var edges) && edges.ValueKind == JsonValueKind.Array);

    // True for invalid JSON (a substring or concatenation of stored definitions) that reaches a
    // nodes or edges property before it stops parsing.
    private static bool StartsAsDefinition(string text)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text), isFinalBlock: false, state: default);
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName
                    && (reader.ValueTextEquals("nodes") || reader.ValueTextEquals("edges")))
                    return true;
            }
        }
        catch (JsonException)
        {
            // The text stopped being JSON before a nodes or edges property appeared.
        }
        return false;
    }
}
