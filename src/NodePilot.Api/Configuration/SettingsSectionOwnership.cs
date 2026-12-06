using System.Text.Json.Nodes;

namespace NodePilot.Api.Configuration;

/// <summary>
/// Keeps the options a settings form does not manage. A form builds its section from its own
/// fields, so every other option stored in the same section would otherwise be lost on save.
/// </summary>
internal static class SettingsSectionOwnership
{
    /// <summary>
    /// Copies every option from <paramref name="previous"/> into <paramref name="section"/> that
    /// the form neither wrote nor manages. <paramref name="managedKeys"/> are full configuration
    /// keys; a managed key owns everything beneath it, so a form can still remove its own entries.
    /// </summary>
    public static void PreserveUnmanaged(
        JsonObject section, JsonObject? previous, string sectionPath, IReadOnlyList<string> managedKeys)
    {
        if (previous is null) return;

        foreach (var (key, previousValue) in previous)
        {
            var path = $"{sectionPath}:{key}";
            if (TryGetIgnoreCase(section, key, out var writtenValue))
            {
                if (previousValue is JsonObject previousChild && writtenValue is JsonObject writtenChild
                    && !IsManaged(path, managedKeys))
                {
                    PreserveUnmanaged(writtenChild, previousChild, path, managedKeys);
                }
                continue;
            }

            // The form left out a key it manages, or a container it manages part of: a removal.
            if (IsFormKey(path, managedKeys)) continue;

            section[key] = previousValue?.DeepClone();
        }
    }

    /// <summary>True when the form manages <paramref name="path"/> or an option beneath it.</summary>
    public static bool IsFormKey(string path, IReadOnlyList<string> managedKeys)
        => IsManaged(path, managedKeys) || HasManagedDescendant(path, managedKeys);

    private static bool TryGetIgnoreCase(JsonObject section, string key, out JsonNode? value)
    {
        foreach (var (candidate, node) in section)
        {
            if (!string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase)) continue;
            value = node;
            return true;
        }
        value = null;
        return false;
    }

    private static bool IsManaged(string path, IReadOnlyList<string> managedKeys)
        => managedKeys.Any(key => path.Equals(key, StringComparison.OrdinalIgnoreCase)
                                  || path.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase));

    private static bool HasManagedDescendant(string path, IReadOnlyList<string> managedKeys)
        => managedKeys.Any(key => key.StartsWith(path + ":", StringComparison.OrdinalIgnoreCase));
}
