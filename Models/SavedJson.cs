using System;

namespace JsonEditor.Models;

/// <summary>
/// 保存済みJSONレコードです。
///
/// <see cref="Content"/> は遅延読み込みされます。
/// 一覧表示に必要なのは <see cref="Name"/> だけなので、
/// 起動時に全レコードの中身をメモリへ載せないための仕組みです。
/// 中身が要るときは <c>JsonStorageService.LoadContentAsync</c> を使ってください。
/// </summary>
public class SavedJson
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>
    /// 読み込み済みの中身です。未読み込みの場合は空文字列を返します。
    /// </summary>
    public string Content { get; private set; } = string.Empty;

    /// <summary>
    /// 中身が読み込み済みかどうかを示します。
    /// </summary>
    public bool IsContentLoaded { get; private set; }

    /// <summary>
    /// 読み込み／保存した中身を設定します。
    /// </summary>
    public void SetContent(string content)
    {
        Content = content;
        IsContentLoaded = true;
    }

    /// <summary>
    /// 保持している中身を解放します（メモリを長く抱えないため）。
    /// </summary>
    public void UnloadContent()
    {
        Content = string.Empty;
        IsContentLoaded = false;
    }
}
