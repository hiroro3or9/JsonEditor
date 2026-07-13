using System;
using System.Collections.Generic;

namespace JsonEditor.Helpers;

public enum DiffType
{
    Unchanged,
    Inserted,
    Deleted,
    Modified // Simplified: Line exists in both but content differs? (Usually just Delete+Insert pair)
}

public class DiffObject
{
    public int LineIndex { get; set; }
    public DiffType Type { get; set; }
    public string Text { get; set; } = string.Empty;
}

public static class DiffHelper
{
    // A very simple line-based diff. 
    // For a robust implementation, we'd use Myers' diff algorithm.
    // For now, let's implement a basic LCS (Longest Common Subsequence) solver for lines.

    public static List<DiffObject> ComputeDiff(string oldText, string newText)
    {
        var oldLines = oldText.Replace("\r\n", "\n").Split('\n');
        var newLines = newText.Replace("\r\n", "\n").Split('\n');

        // Simple LCS implementation
        int[,] matrix = new int[oldLines.Length + 1, newLines.Length + 1];

        for (int i = 0; i < oldLines.Length; i++)
        {
            for (int j = 0; j < newLines.Length; j++)
            {
                if (oldLines[i] == newLines[j])
                {
                    matrix[i + 1, j + 1] = matrix[i, j] + 1;
                }
                else
                {
                    matrix[i + 1, j + 1] = Math.Max(matrix[i + 1, j], matrix[i, j + 1]);
                }
            }
        }

        var result = new List<DiffObject>();
        int x = oldLines.Length;
        int y = newLines.Length;

        // Traceback
        // This gives us the operations in reverse order
        var reverseOps = new List<DiffObject>();

        while (x > 0 || y > 0)
        {
            if (x > 0 && y > 0 && oldLines[x - 1] == newLines[y - 1])
            {
                // Match
                reverseOps.Add(new DiffObject { LineIndex = x - 1, Type = DiffType.Unchanged, Text = oldLines[x - 1] });
                x--;
                y--;
            }
            else if (y > 0 && (x == 0 || matrix[x, y - 1] >= matrix[x - 1, y]))
            {
                // Insertion (present in New, not in Old)
                reverseOps.Add(new DiffObject { LineIndex = y - 1, Type = DiffType.Inserted, Text = newLines[y - 1] });
                y--;
            }
            else if (x > 0 && (y == 0 || matrix[x, y - 1] < matrix[x - 1, y]))
            {
                // Deletion (present in Old, not in New)
                // Note: For visualization in "New" editor, we cannot show deletions easily unless we insert fake lines.
                // However, the request is "easy to see difference".
                // We will typically render:
                // Left Editor (Old): Show Deletions (Red)
                // Right Editor (New): Show Insertions (Green)
                reverseOps.Add(new DiffObject { LineIndex = x - 1, Type = DiffType.Deleted, Text = oldLines[x - 1] });
                x--;
            }
        }

        reverseOps.Reverse();
        return reverseOps;
    }
}
