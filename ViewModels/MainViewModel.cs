using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Text.Json;
using JsonEditor.Models;
using System.Collections.ObjectModel;
using System.Text.Json.Nodes;

namespace JsonEditor.ViewModels;

public partial class MainViewModel : ObservableObject
{
    [ObservableProperty]
    private string inputJson = string.Empty;

    [ObservableProperty]
    private string formattedJson = string.Empty;

    [ObservableProperty]
    private string minifiedJson = string.Empty;

    [ObservableProperty]
    private bool isTopmost;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string errorMessage = string.Empty;

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    public ObservableCollection<ReplacementRule> ReplacementRules { get; } = new();

    [RelayCommand]
    private void AddRule()
    {
        ReplacementRules.Add(new ReplacementRule { Query = "NewKey", ReplacementValue = "\"Value\"" });
        // Trigger update to apply new rule immediately
        UpdateMinifiedJson(FormattedJson);
    }

    [RelayCommand]
    private void RemoveRule(ReplacementRule rule)
    {
        if (ReplacementRules.Contains(rule))
        {
            ReplacementRules.Remove(rule);
            UpdateMinifiedJson(FormattedJson);
        }
    }


    [RelayCommand]
    private void PasteToInput()
    {
        if (System.Windows.Clipboard.ContainsText())
        {
            InputJson = System.Windows.Clipboard.GetText();
        }
    }

    [RelayCommand]
    private void CopyMinified()
    {
        if (!string.IsNullOrEmpty(MinifiedJson))
        {
            System.Windows.Clipboard.SetText(MinifiedJson);
        }
    }

    partial void OnInputJsonChanged(string value)
    {
        ErrorMessage = string.Empty;
        UpdateFormattedJson(value);
    }

    partial void OnFormattedJsonChanged(string value)
    {
        ErrorMessage = string.Empty;
        UpdateMinifiedJson(value);
    }

    private void UpdateFormattedJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            FormattedJson = string.Empty;
            ErrorMessage = string.Empty;
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var formatOptions = new JsonSerializerOptions { WriteIndented = true };
            FormattedJson = JsonSerializer.Serialize(doc.RootElement, formatOptions);
            ErrorMessage = string.Empty;
        }
        catch (JsonException ex)
        {
            // Do not clear FormattedJson to avoid flickering if user is typing
            ErrorMessage = $"Error: {ex.Message}";
        }
    }

    private void UpdateMinifiedJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            MinifiedJson = string.Empty;
            ErrorMessage = string.Empty;
            return;
        }

        try
        {
            // Parse as JsonNode to allow modification
            var node = JsonNode.Parse(json);
            
            if (node != null && ReplacementRules.Count > 0)
            {
                ApplyReplacements(node);
            }

            var minifyOptions = new JsonSerializerOptions { WriteIndented = false };
            MinifiedJson = node?.ToJsonString(minifyOptions) ?? string.Empty;
            ErrorMessage = string.Empty;
        }
        catch (JsonException ex)
        {
            // Do not clear MinifiedJson to avoid flickering
             ErrorMessage = $"Error: {ex.Message}";
        }
    }

    private void ApplyReplacements(JsonNode node, string currentPath = "$")
    {
        if (node is JsonObject obj)
        {
            // Convert keys to list to allow modification of collection during iteration
            var keys = obj.Select(x => x.Key).ToList();
            
            foreach (var key in keys)
            {
                var fullPath = currentPath == "$" ? $"$.{key}" : $"{currentPath}.{key}";

                // Check if this key matches any rule
                var rule = ReplacementRules.FirstOrDefault(r => 
                {
                    if (r.Query.StartsWith("$"))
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
                        ApplyReplacements(child, fullPath);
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
                    ApplyReplacements(item, itemPath);
                }
            }
        }
    }
}
