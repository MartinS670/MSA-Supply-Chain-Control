using System;
using System.Collections.Generic;

namespace Cargo3.Briar;

internal interface IEarlyStorageRows<T>
{
    T Read(int index);
    void Write(int index, T row);
}

internal static class EarlyStoragePartition
{
    // Called after the game sorts its setup list and before any target job
    // receives that list. Copy before writing so eligibility is never affected
    // by the compaction itself. Keep action ids and side flags with each row.
    internal static int MoveClosedToEnd<TList, T>(ref TList rows, int first, int end,
        Func<T, bool> isClosed, List<T> original, List<T> closed)
        where TList : struct, IEarlyStorageRows<T>
    {
        original.Clear();
        closed.Clear();
        int open = first;
        for (int i = first; i < end; i++)
        {
            T row = rows.Read(i);
            original.Add(row);
            if (isClosed(row))
                closed.Add(row);
        }
        if (closed.Count == 0)
            return end;

        try
        {
            foreach (T row in original)
                if (!isClosed(row))
                    rows.Write(open++, row);
            int next = open;
            foreach (T row in closed)
                rows.Write(next++, row);
        }
        catch
        {
            for (int i = 0; i < original.Count; i++)
                rows.Write(first + i, original[i]);
            throw;
        }
        return open;
    }
}
