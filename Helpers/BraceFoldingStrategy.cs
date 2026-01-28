using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Folding;
using System;
using System.Collections.Generic;

namespace JsonEditor.Helpers;

/// <summary>
/// Allows producing foldings from a document based on braces.
/// </summary>
public class BraceFoldingStrategy
{
    /// <summary>
    /// Gets/Sets the opening brace. The default value is '{'.
    /// </summary>
    public char OpeningBrace { get; set; } = '{';

    /// <summary>
    /// Gets/Sets the closing brace. The default value is '}'.
    /// </summary>
    public char ClosingBrace { get; set; } = '}';

    /// <summary>
    /// UpdateFoldings method
    /// </summary>
    public void UpdateFoldings(FoldingManager manager, TextDocument document)
    {
        IEnumerable<NewFolding> newFoldings = CreateNewFoldings(document, out int firstErrorOffset);
        manager.UpdateFoldings(newFoldings, firstErrorOffset);
    }

    /// <summary>
    /// CreateNewFoldings method
    /// </summary>
    public IEnumerable<NewFolding> CreateNewFoldings(TextDocument document, out int firstErrorOffset)
    {
        firstErrorOffset = -1;
        return CreateNewFoldings(document);
    }

    /// <summary>
    /// CreateNewFoldings method
    /// </summary>
    public IEnumerable<NewFolding> CreateNewFoldings(TextDocument document)
    {
        List<NewFolding> newFoldings = [];

        Stack<int> startOffsets = [];
        
        // Simple brace searching
        // Note: This is a basic implementation and might be fooled by braces inside strings.
        // For a robust JSON implementation, a proper tokenizer would be better, 
        // but for this task, we'll try to at least skip strings if possible or keep it simple first.
        
        // Let's try a slightly smarter scan that skips strings.
        bool inString = false;
        bool inEscape = false;

        for (int i = 0; i < document.TextLength; i++)
        {
            char c = document.GetCharAt(i);

            if (inString)
            {
                if (inEscape)
                {
                    inEscape = false;
                }
                else if (c == '\\')
                {
                    inEscape = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }
                continue;
            }

            if (c == '"') // Start of string
            {
                inString = true;
                continue;
            }

            if (c == '{' || c == '[')
            {
                startOffsets.Push(i);
            }
            else if (c == '}' || c == ']')
            {
                if (startOffsets.Count > 0)
                {
                    int start = startOffsets.Pop();
                    // Match type check?
                    // Ideally we should check if popped was '{' for '}' and '[' for ']'.
                    // But since we use a single stack, we assume valid JSON structure or close enough.
                    // To be safer, we could peek, but let's assume well-formed-ish.
                    
                    // Only fold if it spans multiple lines? Or just always?
                    // Usually folding is nice if it hides something.
                    
                    if (start < document.TextLength && i < document.TextLength)
                    {
                        // Get text to check match type if we want to be strict
                        char startChar = document.GetCharAt(start);
                        bool match = (startChar == '{' && c == '}') || (startChar == '[' && c == ']');
                        
                        if (match)
                        {
                            newFoldings.Add(new NewFolding(start, i + 1));
                        }
                    }
                }
            }
        }

        newFoldings.Sort((a, b) => a.StartOffset.CompareTo(b.StartOffset));
        return newFoldings;
    }
}
