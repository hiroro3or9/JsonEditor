using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JsonEditor.Models;

namespace JsonEditor.Services;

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

    public async Task<List<SavedJson>> LoadAsync()
    {
        var items = new List<SavedJson>();
        
        if (!Directory.Exists(_storageFolder))
        {
            return items;
        }

        var files = Directory.GetFiles(_storageFolder, "*.json");
        foreach (var file in files)
        {
            try
            {
                var name = Path.GetFileNameWithoutExtension(file);
                var content = await File.ReadAllTextAsync(file);
                var info = new FileInfo(file);

                items.Add(new SavedJson
                {
                    Id = file, // Use file path as ID
                    Name = name,
                    Content = content,
                    CreatedAt = info.CreationTime
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to load {file}: {ex.Message}");
            }
        }

        return items.OrderByDescending(x => x.CreatedAt).ToList();
    }

    public async Task SaveAsync(SavedJson item)
    {
        try
        {
            // Sanitize filename
            var safeName = string.Join("_", item.Name.Split(Path.GetInvalidFileNameChars()));
            var filePath = Path.Combine(_storageFolder, $"{safeName}.json");

            await File.WriteAllTextAsync(filePath, item.Content);
            
            // Update item properties to match saved state
            item.Id = filePath;
            item.CreatedAt = DateTime.Now;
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
            if (File.Exists(item.Id))
            {
                File.Delete(item.Id);
            }
            // Also try by name if ID isn't a path (backward compatibility or just consistency)
            else
            {
                var safeName = string.Join("_", item.Name.Split(Path.GetInvalidFileNameChars()));
                var filePath = Path.Combine(_storageFolder, $"{safeName}.json");
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
             System.Diagnostics.Debug.WriteLine($"Failed to delete: {ex.Message}");
             return Task.CompletedTask;
        }
    }
}
