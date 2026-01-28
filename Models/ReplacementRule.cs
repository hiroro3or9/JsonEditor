using CommunityToolkit.Mvvm.ComponentModel;

namespace JsonEditor.Models;

/// <summary>
/// JSON置換ルールを表すクラスです。
/// </summary>
public partial class ReplacementRule : ObservableObject
{
    /// <summary>
    /// 置換対象のプロパティ名、またはJSONパス（$で始まる場合）を指定します。
    /// </summary>
    [ObservableProperty]
    private string query = string.Empty;

    /// <summary>
    /// 置換後の値を指定します。有効なJSON値である必要があります。
    /// </summary>
    [ObservableProperty]
    private string replacementValue = string.Empty;
}
