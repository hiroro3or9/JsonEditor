using System.Text;
using System.Text.Json;

namespace JsonEditor.Helpers;

public class JsonPathHelper
{
    public class JsonTokenInfo
    {
        public string Path { get; set; } = "";
        public int StartOffset { get; set; }
        public int Length { get; set; }
        public bool IsPropertyName { get; set; }
    }

    /// <summary>
    /// Returns the JSON path at the specified character offset.
    /// </summary>
    public static string GetPathAtOffset(string json, int offset)
    {
        if (string.IsNullOrEmpty(json) || offset < 0) return "$";
        if (offset > json.Length) offset = json.Length;

        // Truncate json to the offset to parse up to that point
        // Note: For valid JSON, truncating it might make it invalid (unexpected end of input).
        // Using the state-based parser on the full string but stopping at offset is better.
        // However, Utf8JsonReader doesn't support "stop at offset" easily while keeping valid state if we just feed partial bytes?
        // Actually, feeding partial bytes of a valid JSON usually results in "read until end" which is fine for our state machine.
        
        var jsonBytes = Encoding.UTF8.GetBytes(json); // Get full bytes to ensure no encoding mapping issues
        // We will read until we pass the offset.
        
        return ParsePathUntilOffset(jsonBytes, json, offset);
    }

    private static string ParsePathUntilOffset(byte[] jsonBytes, string originalJson, int targetCharOffset)
    {
        var reader = new Utf8JsonReader(jsonBytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        
        // Stack stores: (Current Path Segment, Is Array context, Current Array Index)
        var stack = new Stack<PathContext>();
        stack.Push(new PathContext { Path = "$", IsArray = false, Index = 0 });

        string? currentPropertyName = null;
        string lastPath = "$";

        try
        {
            while (reader.Read())
            {
                // Check if we passed the target offset.
                // reader.TokenStartIndex is long.
                int tokenCharStart = GetCharIndexFromByteIndex(originalJson, jsonBytes, (int)reader.TokenStartIndex);
                
                if (tokenCharStart > targetCharOffset)
                {
                    // We went past the cursor. The last known path is likely what we want.
                    // But if we are IN a token (like a long string), we might want the path of that token.
                    break;
                }

                lastPath = stack.Count > 0 ? stack.Peek().Path : "$";

                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName:
                        currentPropertyName = reader.GetString();
                        break;

                    case JsonTokenType.StartObject:
                        if (currentPropertyName != null)
                        {
                            var parent = stack.Peek();
                            string newPath = parent.Path == "$" 
                                ? $"$.{currentPropertyName}" 
                                : $"{parent.Path}.{currentPropertyName}";

                            stack.Push(new PathContext { Path = newPath, IsArray = false });
                            currentPropertyName = null;
                        }
                        else if (stack.Count > 0 && stack.Peek().IsArray)
                        {
                            var parent = stack.Peek();
                            string newPath = $"{parent.Path}[{parent.Index}]";
                            stack.Push(new PathContext { Path = newPath, IsArray = false });
                        }
                        break;

                    case JsonTokenType.EndObject:
                        if (stack.Count > 1) stack.Pop();
                        if (stack.Count > 0 && stack.Peek().IsArray) stack.Peek().Index++;
                        break;

                    case JsonTokenType.StartArray:
                        if (currentPropertyName != null)
                        {
                            var parent = stack.Peek();
                            string newPath = parent.Path == "$" 
                                ? $"$.{currentPropertyName}" 
                                : $"{parent.Path}.{currentPropertyName}";
                            
                            stack.Push(new PathContext { Path = newPath, IsArray = true, Index = 0 });
                            currentPropertyName = null;
                        }
                        else if (stack.Count > 0 && stack.Peek().IsArray)
                        {
                             var parent = stack.Peek();
                             string newPath = $"{parent.Path}[{parent.Index}]";
                             stack.Push(new PathContext { Path = newPath, IsArray = true, Index = 0 });
                        }
                        break;

                    case JsonTokenType.EndArray:
                        if (stack.Count > 1) stack.Pop();
                        if (stack.Count > 0 && stack.Peek().IsArray) stack.Peek().Index++;
                        break;

                    case JsonTokenType.String:
                    case JsonTokenType.Number:
                    case JsonTokenType.True:
                    case JsonTokenType.False:
                    case JsonTokenType.Null:
                         if (currentPropertyName != null)
                         {
                             // We are at a value of a property. 
                             // If the cursor is here, we are effectively at "$.propName".
                             // We can construct the path for this value.
                             
                             var parent = stack.Peek();
                             string propPath = parent.Path == "$" 
                                ? $"$.{currentPropertyName}" 
                                : $"{parent.Path}.{currentPropertyName}";
                             
                             // If cursor is on this token, we return this path.
                             // Since we check tokenCharStart > targetCharOffset at loop start, 
                             // if we are here, we are AT or BEFORE cursor. 
                             // Update lastPath to this specific value's path.
                             lastPath = propPath;

                             currentPropertyName = null;
                         }
                         else if (stack.Count > 0 && stack.Peek().IsArray)
                         {
                             var parent = stack.Peek();
                             string itemPath = $"{parent.Path}[{parent.Index}]";
                             lastPath = itemPath;

                             stack.Peek().Index++;
                         }
                        break;
                }
            }
        }
        catch
        {
            // Ignored, return last known good path
        }
        
        return lastPath;
    }

    /// <summary>
    /// Parses the JSON string and returns a list of tokens with their JSON paths and character offsets.
    /// This method is robust against invalid JSON to some extent, but designed for valid or mostly-valid JSON.
    /// </summary>
    public static List<JsonTokenInfo> ParseJsonPaths(string json)
    {
        var tokens = new List<JsonTokenInfo>();
        if (string.IsNullOrEmpty(json)) return tokens;

        // Use a byte array for Utf8JsonReader
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var options = new JsonReaderOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        };

        var reader = new Utf8JsonReader(jsonBytes, options);
        var pathStack = new Stack<(string Name, bool IsArray, int ArrayIndex)>();
        
        // Initial root
        pathStack.Push(("$", false, 0));

        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        // If we are in an array, the current object is an item of that array.
                        // We don't push a new path segment for the object itself if it's just an array item,
                        // but conceptual structure might need it.
                        // For path generation logic:
                        // If parent is array: path is parentPath[index]
                        // If parent is object: path is parentPath.propName (which was pushed on PropertyName)
                        
                        // However, Utf8JsonReader logic usually means we just entered a value.
                        if (pathStack.Count > 0)
                        {
                            var parent = pathStack.Peek();
                            if (parent.IsArray)
                            {
                                // We are starting an object inside an array
                                // We need to be careful not to double-push if we handle this logic at EndObject/Value
                            }
                        }
                        break;

                    case JsonTokenType.EndObject:
                        if (pathStack.Count > 1) // Don't pop root
                        {
                             var current = pathStack.Peek();
                             // If we were processing a property's value (which was an object), pop it.
                             // Logic detail: When we see StartObject, did we push? 
                             // Let's refine the stack logic below to be more standard.
                        }
                        break;

                    case JsonTokenType.StartArray:
                        break;

                    case JsonTokenType.EndArray:
                         break;
                         
                    // Standard approach for Utf8JsonReader path tracking is tricky because it's forward-only 
                    // and doesn't explicitly tell "StartProperty" vs "StartObject".
                    // Let's use a simpler recursive approach simulator or just track logic carefully.
                }
            }
        }
        catch
        {
            // Ignore parse errors for highlighting purposes
        }
        
        // Re-implementing with a more robust recursive-descent style simulated loop or just careful state tracking.
        // Actually, let's use a simpler approach that maps exactly what we need: Property Names and their Paths.
        
        return ParseTokensWithState(jsonBytes, json);
    }

    private static List<JsonTokenInfo> ParseTokensWithState(byte[] jsonBytes, string originalJson)
    {
        var tokens = new List<JsonTokenInfo>();
        var reader = new Utf8JsonReader(jsonBytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        
        // Stack stores: (Current Path Segment, Is Array context, Current Array Index)
        var stack = new Stack<PathContext>();
        stack.Push(new PathContext { Path = "$", IsArray = false, Index = 0 });

        // We also need to track the property name we just encountered to append to path
        string? currentPropertyName = null;

        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName:
                        currentPropertyName = reader.GetString();
                        
                        // Calculate the full path for this property
                        var context = stack.Peek();
                        string fullPath;
                        if (context.Path == "$")
                        {
                            fullPath = $"$.{currentPropertyName}";
                        }
                        else
                        {
                            fullPath = $"{context.Path}.{currentPropertyName}";
                        }

                        // Map byte offset to char offset
                        long tokenByteStart = reader.TokenStartIndex;
                        // Calculate length. TokenStartIndex points to the start of the key (including quotes usually? No, checked docs: includes quotes)
                        // Actually wrapper quotes are included in textual representation but GetString() returns content.
                        // We need the range in the source text.
                        // Simple approximation: check source around TokenStartIndex.
                        
                        // Precise calculation:
                        int charStart = GetCharIndexFromByteIndex(originalJson, jsonBytes, (int)tokenByteStart);
                        
                        // We want to highlight the property name primarily.
                        // Length is roughly byte length but needs char adjustment.
                        // Let's use string length of the property name + 2 (for quotes) as a baseline, 
                        // but we must be careful about escapes.
                        // Safer: Use TextSpan from reader if possible? No, we have ValueSpan.
                        
                        // For highlighting, we primarily want to identify "This is property 'foo' at path '$.bar.foo'".
                        // We can just store the property content length approx or recalculate.
                        // Let's use the actual string length in JSON for now.
                        // Since we have the reader, we can know where we are.
                        // The 'reader.TokenStartIndex' is the start. The current position is after the token.
                        int charEnd = GetCharIndexFromByteIndex(originalJson, jsonBytes, (int)reader.BytesConsumed);
                        int length = charEnd - charStart;

                        tokens.Add(new JsonTokenInfo
                        {
                            Path = fullPath,
                            StartOffset = charStart,
                            Length = length,
                            IsPropertyName = true
                        });
                        break;

                    case JsonTokenType.StartObject:
                        if (currentPropertyName != null)
                        {
                            var parent = stack.Peek();
                             string newPath = parent.Path == "$" 
                                ? $"$.{currentPropertyName}" 
                                : $"{parent.Path}.{currentPropertyName}";

                            stack.Push(new PathContext { Path = newPath, IsArray = false });
                            currentPropertyName = null;
                        }
                        else if (stack.Count > 0 && stack.Peek().IsArray)
                        {
                            // Object inside an array
                            var parent = stack.Peek();
                            string newPath = $"{parent.Path}[{parent.Index}]";
                            stack.Push(new PathContext { Path = newPath, IsArray = false });
                        }
                        else
                        {
                            // Root object or unexpected
                        }
                        break;

                    case JsonTokenType.EndObject:
                        if (stack.Count > 1) stack.Pop();
                        
                        // If we are likely inside an array (parent is array), increment index
                        if (stack.Count > 0 && stack.Peek().IsArray)
                        {
                            stack.Peek().Index++;
                        }
                        break;

                    case JsonTokenType.StartArray:
                        if (currentPropertyName != null)
                        {
                            var parent = stack.Peek();
                            string newPath = parent.Path == "$" 
                                ? $"$.{currentPropertyName}" 
                                : $"{parent.Path}.{currentPropertyName}";
                            
                            stack.Push(new PathContext { Path = newPath, IsArray = true, Index = 0 });
                            currentPropertyName = null;
                        }
                        else if (stack.Count > 0 && stack.Peek().IsArray)
                        {
                            // Array inside array
                             var parent = stack.Peek();
                             string newPath = $"{parent.Path}[{parent.Index}]";
                             stack.Push(new PathContext { Path = newPath, IsArray = true, Index = 0 });
                        }
                        break;

                    case JsonTokenType.EndArray:
                        if (stack.Count > 1) stack.Pop();
                        
                        // If parent is array, increment index
                        if (stack.Count > 0 && stack.Peek().IsArray)
                        {
                            stack.Peek().Index++;
                        }
                        break;

                    case JsonTokenType.String:
                    case JsonTokenType.Number:
                    case JsonTokenType.True:
                    case JsonTokenType.False:
                    case JsonTokenType.Null:
                         // Simple value.
                         // If we had a property name waiting, this is its value.
                         if (currentPropertyName != null)
                         {
                             // We don't push stack for simple values, just consume the property name.
                             currentPropertyName = null;
                         }
                         else if (stack.Count > 0 && stack.Peek().IsArray)
                         {
                             // Item in array
                             stack.Peek().Index++;
                         }
                        break;
                }
            }
        }
        catch
        {
            // Ignored
        }

        return tokens;
    }

    private class PathContext
    {
        public string Path { get; set; } = "$";
        public bool IsArray { get; set; }
        public int Index { get; set; }
    }

    private static int GetCharIndexFromByteIndex(string json, byte[] jsonBytes, int byteIndex)
    {
        if (byteIndex >= jsonBytes.Length) return json.Length;
        return Encoding.UTF8.GetCharCount(jsonBytes, 0, byteIndex);
    }
}
