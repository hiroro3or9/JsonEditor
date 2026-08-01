using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JsonEditor.Models;

namespace JsonEditor.Services;

/// <summary>
/// 保存済みJSONレコードの読み書きを行うサービスです。
///
/// 旧実装の <c>LoadAsync</c> は、起動時に保存済みファイルの<b>中身をすべて</b>読み込み、
/// <c>SavedItems</c> に保持し続けていました。メニューに表示するのは名前だけなので、
/// 5MBのレコードが20件あれば100MBを常時占有していたことになります。
/// さらに保存のたびに全ファイルを再読み込みしていました。
///
/// 現在は一覧取得をメタデータ（ファイル名・パス・作成日時）のみとし、
/// 中身は実際に必要になった時点で <see cref="LoadContentAsync"/> で読み込みます。
/// </summary>
public class JsonStorageService
{
    private readonly string _storageFolder;

    public JsonStorageService()
    {
        var baseDir = AppDomain.CurrentDomain.BaseDirectory;
        _storageFolder = Path.Combine(baseDir, "JSON");
        if (!Directory.Exists(_storageFolder))
        {
            Directory.CreateDirectory(_storageFolder);
        }
    }

    /// <summary>
    /// 保存済みレコードの一覧をメタデータのみで取得します（中身は読み込みません）。
    /// </summary>
    public Task<List<SavedJson>> LoadAsync()
    {
        return Task.Run(() =>
        {
            var items = new List<SavedJson>();

            if (!Directory.Exists(_storageFolder))
            {
                return items;
            }

            foreach (var file in Directory.EnumerateFiles(_storageFolder, "*.json"))
            {
                try
                {
                    var info = new FileInfo(file);
                    items.Add(new SavedJson
                    {
                        Id = file, // Use file path as ID
                        Name = Path.GetFileNameWithoutExtension(file),
                        CreatedAt = info.CreationTime
                    });
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to read metadata of {file}: {ex.Message}");
                }
            }

            return items.OrderByDescending(x => x.CreatedAt).ToList();
        });
    }

    /// <summary>
    /// レコードの中身を読み込みます。読み込み済みの場合はそのまま返します。
    /// </summary>
    public async Task<string> LoadContentAsync(SavedJson item)
    {
        if (item.IsContentLoaded) return item.Content;

        var path = ResolvePath(item);
        if (path == null || !File.Exists(path)) return string.Empty;

        var content = await File.ReadAllTextAsync(path);
        item.SetContent(content);
        return content;
    }

    /// <summary>
    /// レコードを保存します。中身は呼び出し側から受け取ります
    /// （SavedJsonが中身を抱えたままにならないようにするため）。
    /// </summary>
    public async Task SaveAsync(SavedJson item, string content)
    {
        try
        {
            var filePath = Path.Combine(_storageFolder, $"{Sanitize(item.Name)}.json");

            await File.WriteAllTextAsync(filePath, content);

            // Update item properties to match saved state
            item.Id = filePath;
            item.CreatedAt = DateTime.Now;
            item.SetContent(content);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to save: {ex.Message}");
            throw; // Re-throw to let VM handle or at least know
        }
    }

    public Task DeleteAsync(SavedJson item)
    {
        try
        {
            var path = ResolvePath(item);
            if (path != null && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to delete: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Id（保存時のフルパス）を優先し、無ければ名前からパスを組み立てます。
    /// </summary>
    private string? ResolvePath(SavedJson item)
    {
        if (!string.IsNullOrEmpty(item.Id) && File.Exists(item.Id)) return item.Id;
        if (string.IsNullOrEmpty(item.Name)) return null;
        return Path.Combine(_storageFolder, $"{Sanitize(item.Name)}.json");
    }

    private static string Sanitize(string name)
        => string.Join("_", name.Split(Path.GetInvalidFileNameChars()));
}
