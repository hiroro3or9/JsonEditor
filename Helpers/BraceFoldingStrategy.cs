using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Folding;
using System;
using System.Collections.Generic;

namespace JsonEditor.Helpers;

/// <summary>
/// ブレース（括弧）に基づいてドキュメントの折り畳み（フォールディング）を生成するクラスです。
/// </summary>
public class BraceFoldingStrategy
{
    /// <summary>
    /// 開始ブレースを取得または設定します。デフォルトは '{' です。
    /// </summary>
    public char OpeningBrace { get; set; } = '{';

    /// <summary>
    /// 終了ブレースを取得または設定します。デフォルトは '}' です。
    /// </summary>
    public char ClosingBrace { get; set; } = '}';

    /// <summary>
    /// 折り畳み情報を更新します。
    /// </summary>
    public void UpdateFoldings(FoldingManager manager, TextDocument document)
    {
        IEnumerable<NewFolding> newFoldings = CreateNewFoldings(document, out int firstErrorOffset);
        manager.UpdateFoldings(newFoldings, firstErrorOffset);
    }

    /// <summary>
    /// 新しい折り畳み情報を作成します。
    /// </summary>
    public IEnumerable<NewFolding> CreateNewFoldings(TextDocument document, out int firstErrorOffset)
    {
        firstErrorOffset = -1;
        return CreateNewFoldings(document);
    }

    /// <summary>
    /// 新しい折り畳み情報を作成します。
    /// </summary>
    public IEnumerable<NewFolding> CreateNewFoldings(TextDocument document)
    {
        List<NewFolding> newFoldings = [];

        Stack<int> startOffsets = [];
        
        // シンプルなブレース検索
        // NOTE: これは非常に基本的な実装であり、文字列内のブレースなどで誤判定する可能性があります。
        // 堅牢なJSON実装にするには適切なトークナイザが必要ですが、
        // ここでは文字列をスキップする簡易的なスキャンを実装します。
        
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
                    // マッチタイプチェックについて:
                    // 本来は '{' に対して '}'、'[' に対して ']' であるかを確認すべきだが、
                    // ここでは単一スタックを使用しており、JSON構造が概ね正しいと仮定する。
                    
                    // 複数行にまたがる場合のみ折り畳むなどの制御も可能だが、
                    // 現状はすべて折り畳み対象とする。
                    
                    if (start < document.TextLength && i < document.TextLength)
                    {
                        // 厳密なチェック用に入力文字を取得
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
