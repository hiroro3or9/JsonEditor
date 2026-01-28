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

    private CancellationTokenSource? _formatCts;
    private CancellationTokenSource? _minifyCts;

    // Reuse options
    private static readonly JsonSerializerOptions _formatOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    private static readonly JsonSerializerOptions _minifyOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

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
            foreach (var item in ReplacementRules)
            {
                item.PropertyChanged += ReplacementRule_PropertyChanged;
            }
        }
        
        TriggerMinifyUpdate();
    }

    private void ReplacementRule_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        TriggerMinifyUpdate();
    }

    [RelayCommand]
    private void AddRule()
    {
        ReplacementRules.Add(new ReplacementRule { Query = "", ReplacementValue = "" });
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

            if (CurrentJsonPath == "Copied to clipboard!")
            {
                CurrentJsonPath = path;
            }
        }
    }

    [RelayCommand]
    private void DismissError()
    {
        ErrorMessage = string.Empty;
    }

    partial void OnInputJsonChanged(string value)
    {
        ErrorMessage = string.Empty;
        TriggerFormatUpdate(value);
    }

    partial void OnFormattedJsonChanged(string value)
    {
        ErrorMessage = string.Empty;
        TriggerMinifyUpdate();
    }

    private async void TriggerFormatUpdate(string json)
    {
        _formatCts?.Cancel();
        _formatCts = new CancellationTokenSource();
        var token = _formatCts.Token;

        try
        {
            // Debounce
            await Task.Delay(300, token);

            if (token.IsCancellationRequested) return;

            if (string.IsNullOrWhiteSpace(json))
            {
                FormattedJson = string.Empty;
                ErrorMessage = string.Empty;
                return;
            }

            // Run heavy parsing in background
            var result = await Task.Run(() => 
            {
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    var formatted = JsonSerializer.Serialize(doc.RootElement, _formatOptions);
                    return (Formatted: formatted, Error: string.Empty);
                }
                catch (JsonException ex)
                {
                    return (Formatted: (string?)null, Error: $"Error: {ex.Message}");
                }
            }, token);

            if (token.IsCancellationRequested) return;

            if (result.Error != string.Empty)
            {
                ErrorMessage = result.Error;
                // Keep old formatted JSON content on error to avoid flickering? 
                // Or maybe don't update it. 
                // Original logic: "Do not clear FormattedJson"
            }
            else if (result.Formatted != null)
            {
                FormattedJson = result.Formatted;
                ErrorMessage = string.Empty; // Clear error on success
            }
        }
        catch (TaskCanceledException)
        {
            // Ignore
        }
    }

    private async void TriggerMinifyUpdate()
    {
        _minifyCts?.Cancel();
        _minifyCts = new CancellationTokenSource();
        var token = _minifyCts.Token;
        var json = FormattedJson;
        // Snapshot rules to avoid thread safety issues if Collection changes during run
        // Though UI changes happen on UI thread, Task.Run runs elsewhere.
        // We should serialize rules or copy them.
        var rulesSnapshot = ReplacementRules.ToList();

        try
        {
            // Debounce slightly shorter for chained updates
            await Task.Delay(200, token);

            if (token.IsCancellationRequested) return;

            if (string.IsNullOrWhiteSpace(json))
            {
                MinifiedJson = string.Empty;
                return;
            }

            var result = await Task.Run(() =>
            {
                try
                {
                    var node = JsonNode.Parse(json);
                    if (node != null && rulesSnapshot.Count > 0)
                    {
                        // Pass snapshot ObservableCollection? No, apply API takes collection.
                        // We need to change ApplyReplacements to take IEnumerable or List.
                        // But for now let's just create a new ObservableCollection or modify the helper.
                        // Or just pass the list, but helper expects ObservableCollection.
                        // Let's assume helper needs update or we wrap it.
                        // Actually Helper signature is ObservableCollection<replacementRule>.
                        // We can't pass List. Let's make a new OC.
                        var rulesOC = new ObservableCollection<ReplacementRule>(rulesSnapshot);
                        Helpers.JsonReplacer.ApplyReplacements(node, rulesOC);
                    }
                    
                    var minified = node?.ToJsonString(_minifyOptions) ?? string.Empty;
                    return (Minified: minified, Error: string.Empty);
                }
                catch (JsonException ex)
                {
                    return (Minified: (string?)null, Error: $"Error: {ex.Message}");
                }
            }, token);

            if (token.IsCancellationRequested) return;

            if (result.Error != string.Empty)
            {
                ErrorMessage = result.Error;
            }
            else if (result.Minified != null)
            {
                MinifiedJson = result.Minified;
            }
        }
        catch (TaskCanceledException)
        {
            // Ignore
        }
    }
}

