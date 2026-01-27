using CommunityToolkit.Mvvm.ComponentModel;

namespace JsonEditor.Models;

public partial class ReplacementRule : ObservableObject
{
    [ObservableProperty]
    private string query = string.Empty;

    [ObservableProperty]
    private string replacementValue = string.Empty;
}
