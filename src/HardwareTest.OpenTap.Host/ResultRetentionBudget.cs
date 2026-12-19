using OpenTap;

namespace HardwareTest.OpenTap.Host;

/// Bounds listener-owned evidence before it is materialized into retained run objects.
internal sealed class ResultRetentionBudget(
    long maximumRows = ExecutionResourceLimits.DefaultMaximumRetainedRows,
    long maximumBytes = ExecutionResourceLimits.DefaultMaximumRetainedBytes)
{
    private readonly object _sync = new();
    private long _rows;
    private long _bytes;

    public long MaximumRows => maximumRows;
    public long MaximumBytes => maximumBytes;

    public bool TryReserve(ResultTable result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var rowCount = 0;
        var estimatedBytes = 256L;
        foreach (var column in result.Columns)
        {
            rowCount = Math.Max(rowCount, column.Data.Length);
            estimatedBytes = SaturatingAdd(estimatedBytes, 128L + (2L * column.Name.Length));
            estimatedBytes = SaturatingAdd(estimatedBytes, SaturatingMultiply(column.Data.Length, 64));
        }

        if (rowCount > maximumRows || estimatedBytes > maximumBytes)
        {
            return false;
        }

        foreach (var column in result.Columns)
        {
            foreach (var cell in column.Data)
            {
                if (cell is string text)
                {
                    estimatedBytes = SaturatingAdd(estimatedBytes, SaturatingMultiply(text.Length, 2));
                    if (estimatedBytes > maximumBytes)
                    {
                        return false;
                    }
                }
            }
        }

        return TryReserve(rowCount, estimatedBytes);
    }

    internal bool TryReserve(long rows, long estimatedBytes)
    {
        if (rows < 0 || estimatedBytes < 0)
        {
            return false;
        }

        lock (_sync)
        {
            if (rows > maximumRows - _rows || estimatedBytes > maximumBytes - _bytes)
            {
                return false;
            }

            _rows += rows;
            _bytes += estimatedBytes;
            return true;
        }
    }

    private static long SaturatingAdd(long left, long right)
        => left > long.MaxValue - right ? long.MaxValue : left + right;

    private static long SaturatingMultiply(long value, long factor)
        => value == 0 || factor == 0
            ? 0
            : value > long.MaxValue / factor ? long.MaxValue : value * factor;
}
