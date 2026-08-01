using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Threading.Tasks;
using JsonEditor.Models;

namespace JsonEditor.Services;

/// <summary>
/// 置換ルールのプリセットを永続化するサービスです。
///
/// プリセットは1件あたり数百バイト程度と小さく件数も限られるため、
/// レコード（<see cref="JsonStorageService"/>）のような1件1ファイル方式ではなく
/// 単一ファイルへのまとめ書きとしています。読み書きが1回で済み、
/// 一覧の並び替えや改名も単純になります。
/// </summary>
public class RulePresetService
{
    private readonly string _filePath;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    public RulePresetService()
    {
        var folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Presets");
        if (!Directory.Exists(folder))
        {
            Directory.CreateDirectory(folder);
        }

        _filePath = Path.Combine(folder, "rule-presets.json");
    }

    /// <summary>
    /// 保存済みプリセットを更新日時の新しい順に読み込みます。
    /// ファイルが無い・壊れている場合は空リストを返し、アプリの起動は妨げません。
    /// </summary>
    public async Task<List<RulePreset>> LoadAsync()
    {
        try
        {
            if (!File.Exists(_filePath)) return new List<RulePreset>();

            var json = await File.ReadAllTextAsync(_filePath);
            if (string.IsNullOrWhiteSpace(json)) return new List<RulePreset>();

            var presets = JsonSerializer.Deserialize<List<RulePreset>>(json, SerializerOptions);
            if (presets == null) return new List<RulePreset>();

            return presets
                .Where(p => !string.IsNullOrWhiteSpace(p.Name))
                .OrderByDescending(p => p.UpdatedAt)
                .ToList();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to load presets: {ex.Message}");
            return new List<RulePreset>();
        }
    }

    /// <summary>
    /// プリセット一覧をまとめて保存します。
    /// </summary>
    public async Task SaveAllAsync(IEnumerable<RulePreset> presets)
    {
        var list = presets.ToList();
        var json = JsonSerializer.Serialize(list, SerializerOptions);
        await File.WriteAllTextAsync(_filePath, json);
    }
}
