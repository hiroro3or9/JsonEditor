using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Folding;
using System;
using System.Collections.Generic;

namespace JsonEditor.Helpers;

/// <summary>
/// ブレース（括弧）に基づいてドキュメントの折り畳み（フォールディング）を生成するクラスです。
///
/// 旧実装は <c>document.GetCharAt(i)</c> を全文字数ぶん呼び出していました。
/// AvalonEditのドキュメントはrope（木構造）のため1文字取得ごとにノード走査が入り、
/// 5MBのJSONでは数百msかかります。しかもこれをUIスレッド上で同期実行しており、
/// エディタ3枚ぶんが連続で走るため入力停止から500ms後に確実にフリーズしていました。
///
/// 現在はスキャン対象をプレーンな文字列（スナップショット）に変え、
/// バックグラウンドスレッドで計算できるようにしています（<see cref="CreateFoldings(string)"/>）。
/// UIスレッドが行うのは結果リストの適用だけです。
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
    /// 折り畳み情報を更新します（同期版）。
    /// ドキュメントが小さい初期化時のみ使用してください。
    /// 大きなテキストでは <see cref="CreateFoldings(string)"/> をバックグラウンドで呼び、
    /// <see cref="ApplyFoldings"/> でUIスレッドへ適用してください。
    /// </summary>
    public void UpdateFoldings(FoldingManager manager, TextDocument document)
    {
        ApplyFoldings(manager, CreateFoldings(document.Text));
    }

    /// <summary>
    /// 計算済みの折り畳み情報をFoldingManagerへ適用します。UIスレッドで呼び出してください。
    /// </summary>
    public static void ApplyFoldings(FoldingManager manager, List<NewFolding> foldings)
    {
        manager.UpdateFoldings(foldings, -1);
    }

    /// <summary>
    /// テキストから折り畳み情報を生成します。
    /// ドキュメントに触れない純粋な処理のため、バックグラウンドスレッドから安全に呼べます。
    ///
    /// 複数行にまたがるブロックのみを対象とします。
    /// 1行に収まるブロックを折り畳んでも意味がなく、
    /// 最小化JSON（全体が1行）では要素数ぶんの折り畳みが生成されて
    /// FoldingManagerが破綻するためです。
    /// </summary>
    public static List<NewFolding> CreateFoldings(string text)
    {
        var newFoldings = new List<NewFolding>();
        if (string.IsNullOrEmpty(text)) return newFoldings;

        ReadOnlySpan<char> span = text;

        // 開き括弧の (オフセット, その時点での改行数)
        var startOffsets = new Stack<(int Offset, int NewlineCount)>();

        int newlineCount = 0;
        bool inString = false;
        bool inEscape = false;

        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];

            // JSONの文字列リテラル内に生の改行は現れない（\n エスケープになる）が、
            // 不正な入力でも行数がずれないよう、文字列内外を問わず数える。
            if (c == '\n') newlineCount++;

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
                startOffsets.Push((i, newlineCount));
            }
            else if (c == '}' || c == ']')
            {
                if (startOffsets.Count > 0)
                {
                    var (start, startNewlineCount) = startOffsets.Pop();

                    // 開き括弧と閉じ括弧の種類が対応しているかを確認する
                    char startChar = span[start];
                    bool match = (startChar == '{' && c == '}') || (startChar == '[' && c == ']');

                    // 複数行にまたがる場合のみ折り畳み対象とする
                    if (match && newlineCount > startNewlineCount)
                    {
                        newFoldings.Add(new NewFolding(start, i + 1));
                    }
                }
            }
        }

        // 閉じ括弧の出現順（内側が先）で積まれるため、開始オフセット順に並べ直す
        newFoldings.Sort(static (a, b) => a.StartOffset.CompareTo(b.StartOffset));
        return newFoldings;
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
        return CreateFoldings(document.Text);
    }
}
