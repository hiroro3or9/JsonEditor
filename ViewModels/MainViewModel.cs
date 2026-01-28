using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Text.Json;
using JsonEditor.Models;
using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using System.Threading.Tasks;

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

    [ObservableProperty]
    private string copyButtonText = "Copy";

    [ObservableProperty]
    private string currentJsonPath = "$";

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    public ObservableCollection<ReplacementRule> ReplacementRules { get; } = new();

    public MainViewModel()
    {
        ReplacementRules.CollectionChanged += ReplacementRules_CollectionChanged;
        AddRule();
    }

    private void ReplacementRules_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
        {
            foreach (System.ComponentModel.INotifyPropertyChanged item in e.OldItems)
            {
                item.PropertyChanged -= ReplacementRule_PropertyChanged;
            }
        }

        if (e.NewItems != null)
        {
            foreach (System.ComponentModel.INotifyPropertyChanged item in e.NewItems)
            {
                item.PropertyChanged += ReplacementRule_PropertyChanged;
            }
        }

        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            // Ideally we would track all subscribed items to unsubscribe them, 
            // but for now we'll just subscribe to current items as Reset usually clears everything.
            // If stricter memory management is needed, we'd need a list of subscribed items.
            foreach (var item in ReplacementRules)
            {
                item.PropertyChanged += ReplacementRule_PropertyChanged;
            }
        }
        
        // Trigger update when list changes (Add/Remove)
        UpdateMinifiedJson(FormattedJson);
    }

    private void ReplacementRule_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        UpdateMinifiedJson(FormattedJson);
    }

    [RelayCommand]
    private void AddRule()
    {
        ReplacementRules.Add(new ReplacementRule { Query = "", ReplacementValue = "" });
        // Update is now handled by CollectionChanged
    }

    [RelayCommand]
    private void RemoveRule(ReplacementRule rule)
    {
        if (ReplacementRules.Contains(rule))
        {
            ReplacementRules.Remove(rule);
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
    private async Task CopyMinified()
    {
        if (!string.IsNullOrEmpty(MinifiedJson))
        {
            System.Windows.Clipboard.SetText(MinifiedJson);
            
            CopyButtonText = "Copied!";
            await Task.Delay(500);
            CopyButtonText = "Copy";
        }
    }

    [RelayCommand]
    private async Task CopyPath()
    {
        if (CurrentJsonPath != "$" && !CurrentJsonPath.StartsWith("Copied!"))
        {
            var path = CurrentJsonPath;
            System.Windows.Clipboard.SetText(path);

            CurrentJsonPath = "Copied to clipboard!";
            await Task.Delay(500);

            // Restore only if it hasn't changed (user didn't move cursor)
            if (CurrentJsonPath == "Copied to clipboard!")
            {
                CurrentJsonPath = path;
            }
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
            var formatOptions = new JsonSerializerOptions 
            { 
                WriteIndented = true,
                Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
            };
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
                Helpers.JsonReplacer.ApplyReplacements(node, ReplacementRules);
            }

            var minifyOptions = new JsonSerializerOptions 
            { 
                WriteIndented = false,
                Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
            };
            MinifiedJson = node?.ToJsonString(minifyOptions) ?? string.Empty;
            ErrorMessage = string.Empty;
        }
        catch (JsonException ex)
        {
            // Do not clear MinifiedJson to avoid flickering
             ErrorMessage = $"Error: {ex.Message}";
        }
    }
}
