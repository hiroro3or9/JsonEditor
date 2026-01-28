using System.Text.Json.Nodes;
using JsonEditor.Models;
using System.Collections.ObjectModel;
using System.Linq;

namespace JsonEditor.Helpers;

public static class JsonReplacer
{
    public static void ApplyReplacements(JsonNode? node, IEnumerable<ReplacementRule> rules, string currentPath = "$")
    {
        if (node == null || !rules.Any()) return;

        if (node is JsonObject obj)
        {
            // Convert keys to list to allow modification of collection during iteration
            var keys = obj.Select(x => x.Key).ToList();
            
            foreach (var key in keys)
            {
                var fullPath = currentPath == "$" ? $"$.{key}" : $"{currentPath}.{key}";

                // Check if this key matches any rule
                var rule = rules.FirstOrDefault(r => 
                {
                    if (r.Query.StartsWith('$'))
                    {
                        return r.Query == fullPath;
                    }
                    else
                    {
                        return r.Query == key;
                    }
                });

                if (rule != null)
                {
                    try
                    {
                        var replacementNode = JsonNode.Parse(rule.ReplacementValue);
                        obj[key] = replacementNode;
                    }
                    catch
                    {
                        // Ignore invalid replacement JSON
                    }
                }
                else
                {
                    // Recursively apply to children
                    if (obj[key] is JsonNode child)
                    {
                        ApplyReplacements(child, rules, fullPath);
                    }
                }
            }
        }
        else if (node is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                var item = arr[i];
                if (item != null)
                {
                     // Track array index in path, e.g. $.users[0]
                    var itemPath = $"{currentPath}[{i}]";

                    // Check if this path matches any rule
                    var rule = rules.FirstOrDefault(r => r.Query == itemPath);

                    if (rule != null)
                    {
                        try
                        {
                            var replacementNode = JsonNode.Parse(rule.ReplacementValue);
                            arr[i] = replacementNode;
                        }
                        catch
                        {
                            // Ignore invalid replacement JSON
                        }
                    }
                    else
                    {
                        ApplyReplacements(item, rules, itemPath);
                    }
                }
            }
        }
    }
}
