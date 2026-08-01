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

/// <summary>
/// 行単位の差分を計算します。
///
/// 旧実装は O(行数^2) の int 行列（new int[old+1, new+1]）を確保していたため、
/// 5,000行同士で約100MB、20,000行同士で約1.6GBとなりOutOfMemoryで落ちていました。
/// 現在は次の3段構えでメモリを O(min(old, new)) に抑えています。
///   1. 先頭・末尾の共通行を除去（JSONの部分編集では大半がここで消える）
///   2. 行を int ID に写像し、以降の比較を文字列比較から int 比較へ
///   3. Hirschberg法（分割統治LCS）で線形メモリのまま最長共通部分列を復元
/// さらに、比較セル数が上限を超える極端なケースでは
/// 「中間部分をすべて削除＋挿入」とみなす安全なフォールバックへ切り替えます。
/// </summary>
public static class DiffHelper
{
    /// <summary>
    /// LCSを厳密計算する上限セル数（old行数 × new行数）。
    /// Hirschberg法のメモリは線形ですが時間は O(n*m) のため、時間側の保険として設けています。
    /// </summary>
    private const long MaxLcsCells = 25_000_000;

    /// <summary>
    /// 2つのテキストの行差分を計算します。
    /// </summary>
    /// <param name="oldText">変更前テキスト</param>
    /// <param name="newText">変更後テキスト</param>
    /// <param name="includeUnchanged">
    /// 変更のない行も結果に含めるかどうか。
    /// 既定は false です（呼び出し側は Deleted/Inserted のみ使用するため、
    /// 巨大ファイルで無駄な DiffObject を数万個生成しないようにしています）。
    /// </param>
    /// <returns>
    /// 変更内容のリスト。Deleted の LineIndex は oldText 側、
    /// Inserted の LineIndex は newText 側の 0 始まり行番号です。
    /// </returns>
    public static List<DiffObject> ComputeDiff(string oldText, string newText, bool includeUnchanged = false)
    {
        var oldLines = SplitLines(oldText);
        var newLines = SplitLines(newText);

        var result = new List<DiffObject>();

        // --- 1. 共通の先頭行を除去 ---
        int prefix = 0;
        int maxPrefix = Math.Min(oldLines.Length, newLines.Length);
        while (prefix < maxPrefix && oldLines[prefix] == newLines[prefix])
        {
            if (includeUnchanged)
            {
                result.Add(new DiffObject { LineIndex = prefix, Type = DiffType.Unchanged, Text = oldLines[prefix] });
            }
            prefix++;
        }

        // --- 2. 共通の末尾行を除去 ---
        int suffix = 0;
        int maxSuffix = Math.Min(oldLines.Length, newLines.Length) - prefix;
        while (suffix < maxSuffix &&
               oldLines[oldLines.Length - 1 - suffix] == newLines[newLines.Length - 1 - suffix])
        {
            suffix++;
        }

        int oldStart = prefix;
        int oldCount = oldLines.Length - suffix - prefix;
        int newStart = prefix;
        int newCount = newLines.Length - suffix - prefix;

        // --- 3. 中間部分のみを比較 ---
        if (oldCount > 0 || newCount > 0)
        {
            if (oldCount == 0)
            {
                // 純粋な挿入
                for (int j = 0; j < newCount; j++)
                {
                    result.Add(NewObj(newStart + j, DiffType.Inserted, newLines[newStart + j]));
                }
            }
            else if (newCount == 0)
            {
                // 純粋な削除
                for (int i = 0; i < oldCount; i++)
                {
                    result.Add(NewObj(oldStart + i, DiffType.Deleted, oldLines[oldStart + i]));
                }
            }
            else if ((long)oldCount * newCount > MaxLcsCells)
            {
                // 極端に大きい差分。厳密なLCSは諦め、中間を全置換とみなす。
                for (int i = 0; i < oldCount; i++)
                {
                    result.Add(NewObj(oldStart + i, DiffType.Deleted, oldLines[oldStart + i]));
                }
                for (int j = 0; j < newCount; j++)
                {
                    result.Add(NewObj(newStart + j, DiffType.Inserted, newLines[newStart + j]));
                }
            }
            else
            {
                DiffMiddle(oldLines, oldStart, oldCount, newLines, newStart, newCount, result, includeUnchanged);
            }
        }

        // --- 4. 共通の末尾行 ---
        if (includeUnchanged)
        {
            for (int k = 0; k < suffix; k++)
            {
                int idx = oldLines.Length - suffix + k;
                result.Add(new DiffObject { LineIndex = idx, Type = DiffType.Unchanged, Text = oldLines[idx] });
            }
        }

        return result;
    }

    private static DiffObject NewObj(int lineIndex, DiffType type, string text)
        => new() { LineIndex = lineIndex, Type = type, Text = text };

    /// <summary>
    /// 中間部分の差分を計算します。行を int ID に写像してから Hirschberg 法でLCSを求めます。
    /// </summary>
    private static void DiffMiddle(
        string[] oldLines, int oldStart, int oldCount,
        string[] newLines, int newStart, int newCount,
        List<DiffObject> result, bool includeUnchanged)
    {
        // 行 → int ID。以降の比較は int 同士になり、文字列比較のコストが消える。
        var ids = new Dictionary<string, int>(oldCount + newCount, StringComparer.Ordinal);
        var a = new int[oldCount];
        var b = new int[newCount];

        for (int i = 0; i < oldCount; i++)
        {
            a[i] = GetId(ids, oldLines[oldStart + i]);
        }
        for (int j = 0; j < newCount; j++)
        {
            b[j] = GetId(ids, newLines[newStart + j]);
        }

        // 一致した (oldIndex, newIndex) のペアを昇順で受け取る
        var matches = new List<(int A, int B)>();
        Hirschberg(a, 0, oldCount, b, 0, newCount, matches);

        int ai = 0, bi = 0;
        foreach (var (ma, mb) in matches)
        {
            while (ai < ma)
            {
                result.Add(NewObj(oldStart + ai, DiffType.Deleted, oldLines[oldStart + ai]));
                ai++;
            }
            while (bi < mb)
            {
                result.Add(NewObj(newStart + bi, DiffType.Inserted, newLines[newStart + bi]));
                bi++;
            }
            if (includeUnchanged)
            {
                result.Add(NewObj(oldStart + ai, DiffType.Unchanged, oldLines[oldStart + ai]));
            }
            ai++;
            bi++;
        }
        while (ai < oldCount)
        {
            result.Add(NewObj(oldStart + ai, DiffType.Deleted, oldLines[oldStart + ai]));
            ai++;
        }
        while (bi < newCount)
        {
            result.Add(NewObj(newStart + bi, DiffType.Inserted, newLines[newStart + bi]));
            bi++;
        }
    }

    private static int GetId(Dictionary<string, int> ids, string line)
    {
        if (ids.TryGetValue(line, out var id)) return id;
        id = ids.Count;
        ids[line] = id;
        return id;
    }

    /// <summary>
    /// Hirschberg法によるLCS復元。作業メモリは O(min(区間長)) で済みます。
    /// 一致ペアを matches へ昇順で追加します。
    /// </summary>
    private static void Hirschberg(
        int[] a, int aStart, int aLen,
        int[] b, int bStart, int bLen,
        List<(int A, int B)> matches)
    {
        if (aLen == 0 || bLen == 0) return;

        if (aLen == 1)
        {
            // 1行だけなら b の中から最初の一致を探す
            for (int j = 0; j < bLen; j++)
            {
                if (b[bStart + j] == a[aStart])
                {
                    matches.Add((aStart, bStart + j));
                    return;
                }
            }
            return;
        }

        int aMid = aLen / 2;

        // 前半を b の各接頭辞と比較したLCS長
        var forward = LcsRow(a, aStart, aMid, b, bStart, bLen, reverse: false);
        // 後半を b の各接尾辞と比較したLCS長
        var backward = LcsRow(a, aStart + aMid, aLen - aMid, b, bStart, bLen, reverse: true);

        // forward[j] + backward[j] を最大化する分割点 j を選ぶ
        int best = -1;
        int bestJ = 0;
        for (int j = 0; j <= bLen; j++)
        {
            int total = forward[j] + backward[bLen - j];
            if (total > best)
            {
                best = total;
                bestJ = j;
            }
        }

        Hirschberg(a, aStart, aMid, b, bStart, bestJ, matches);
        Hirschberg(a, aStart + aMid, aLen - aMid, b, bStart + bestJ, bLen - bestJ, matches);
    }

    /// <summary>
    /// 1行分のDPだけを保持してLCS長の配列を返します（メモリ O(bLen)）。
    /// reverse が true の場合、両系列を後ろから走査します。
    /// </summary>
    private static int[] LcsRow(
        int[] a, int aStart, int aLen,
        int[] b, int bStart, int bLen,
        bool reverse)
    {
        var prev = new int[bLen + 1];
        var curr = new int[bLen + 1];

        for (int i = 1; i <= aLen; i++)
        {
            int av = reverse ? a[aStart + aLen - i] : a[aStart + i - 1];

            curr[0] = 0;
            for (int j = 1; j <= bLen; j++)
            {
                int bv = reverse ? b[bStart + bLen - j] : b[bStart + j - 1];

                curr[j] = av == bv
                    ? prev[j - 1] + 1
                    : Math.Max(prev[j], curr[j - 1]);
            }

            (prev, curr) = (curr, prev);
        }

        return prev;
    }

    /// <summary>
    /// テキストを行に分割します。
    /// Replace("\r\n", "\n") による全文コピーを避けるため、走査しながら '\r' を落とします。
    /// </summary>
    private static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return new[] { string.Empty };

        // 行数を先に数えて配列を一度で確保する
        int count = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') count++;
        }

        var lines = new string[count];
        int index = 0;
        int start = 0;

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                int end = i;
                if (end > start && text[end - 1] == '\r') end--;
                lines[index++] = text.Substring(start, end - start);
                start = i + 1;
            }
        }

        int lastEnd = text.Length;
        if (lastEnd > start && text[lastEnd - 1] == '\r') lastEnd--;
        lines[index] = text.Substring(start, lastEnd - start);

        return lines;
    }
}
