using System;
using System.Collections.Generic;
using System.Data;
using System.Runtime.InteropServices;
using Npgsql;
using PlDotNET.Common;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("PlDotNET")]

namespace PlDotNET.Handler;

/// <summary>Execute a disconnected Npgsql command on PostgreSQL's current backend.</summary>
public static class Spi
{
    [ThreadStatic]
    private static int depth;

    // ThreadStatic deliberately does not flow into Task.Run or async continuations.
    internal readonly ref struct Session : IDisposable
    {
        public Session() => depth++;
        public void Dispose() => depth--;
    }

    internal static void CheckSession()
    {
        if (depth == 0)
            throw new InvalidOperationException("SPI requires the active PL/C# backend thread.");
    }

    /// <summary>Poll PostgreSQL cancellation from a managed loop on the backend thread.</summary>
    public static void ThrowIfCancellationRequested()
    {
        CheckSession();
        if (pldotnet_CancelPending())
            throw new OperationCanceledException("PostgreSQL cancellation requested.");
    }

    [DllImport("pldotnet")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool pldotnet_CancelPending();

    [DllImport("pldotnet")]
    internal static extern int pldotnet_ManagedError(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string state,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string message);

    internal static int Report(Exception exception) => exception.GetBaseException() switch
    {
        PostgresException pg => pldotnet_ManagedError(pg.SqlState, pg.MessageText),
        OperationCanceledException => pldotnet_ManagedError("57014", "PL/C# operation cancelled."),
        var error => pldotnet_ManagedError("38000", $"{error.GetType().Name}: {error.Message}"),
    };

    public static SpiDataReader ExecuteReader(NpgsqlCommand command)
    {
        if (command.Connection != null || command.CommandType != CommandType.Text)
        {
            throw new NotSupportedException("SPI requires a disconnected text command.");
        }

        return new SpiDataReader(Execute(command.CommandText, command.Parameters));
    }

    public static object? ExecuteScalar(NpgsqlCommand command)
    {
        using var reader = ExecuteReader(command);
        return reader.Read() ? reader.GetValue(0) : null;
    }

    internal static IEnumerable<Result> Execute(string sql, NpgsqlParameterCollection parameters)
    {
        ThrowIfCancellationRequested();
        var types = new OID[parameters.Count];
        var values = new IntPtr[parameters.Count];
        var nulls = new byte[parameters.Count];
        for (int i = 0; i < parameters.Count; i++)
        {
            var parameter = parameters[i];
            if (parameter.Direction != ParameterDirection.Input)
            {
                throw new NotSupportedException("SPI supports input parameters only.");
            }

            types[i] = DatumConversion.ParameterOid(parameter);
            object? value = parameter.Value;
            bool isNull = value is null or DBNull;
            nulls[i] = (byte)(isNull ? 'n' : ' ');
            if (!isNull)
            {
                values[i] = DatumConversion.OutputNullableValue(types[i], value!);
            }
        }

        foreach (string statement in SpiSql.Statements(sql, parameters))
        {
            IntPtr table = pldotnet_SPIExecute(statement, types.Length, types, values, nulls, out ulong processed, out IntPtr error);
            ThrowIfError(error);
            if (table == IntPtr.Zero)
            {
                yield return new Result(Array.Empty<string>(), Array.Empty<OID>(), Array.Empty<object[]>(), checked((long)processed));
                continue;
            }

            Result result;
            try
            {
                result = ReadTable(table, checked((int)processed));
            }
            finally
            {
                pldotnet_FreeTable(table);
            }

            yield return result;
        }
    }

    [DllImport("pldotnet")]
    private static extern IntPtr pldotnet_SPIBeginSave(out IntPtr error);

    [DllImport("pldotnet")]
    private static extern void pldotnet_SPIEndSave(IntPtr token, [MarshalAs(UnmanagedType.I1)] bool success, out IntPtr error);

    internal static IntPtr BeginSave()
    {
        CheckSession();
        IntPtr token = pldotnet_SPIBeginSave(out IntPtr error);
        ThrowIfError(error);
        return token;
    }

    internal static void EndSave(IntPtr token, bool success)
    {
        pldotnet_SPIEndSave(token, success, out IntPtr error);
        ThrowIfError(error);
    }

    internal static void EndTransaction(bool commit)
    {
        CheckSession();
        pldotnet_SPIEndTransaction(commit, out IntPtr error);
        ThrowIfError(error);
    }

    // Copy everything before returning to user code. No PostgreSQL pointers
    // survive a nested command, SPI_finish, a transaction boundary or GC.
    private static Result ReadTable(IntPtr table, int count)
    {
        int columns = pldotnet_GetTableColumnNumber(table);
        var names = new IntPtr[columns];
        var types = new OID[columns];
        var values = new IntPtr[columns];
        var nulls = new byte[columns];
        var rows = new object[count][];
        pldotnet_GetColProps(table, types, names);

        for (int row = 0; row < count; row++)
        {
            if ((row & 255) == 0) ThrowIfCancellationRequested();
            pldotnet_GetRow(table, row, values, nulls);
            rows[row] = new object[columns];
            for (int col = 0; col < columns; col++)
            {
                rows[row][col] = nulls[col] != 0
                    ? DBNull.Value
                    : DatumConversion.InputValue(values[col], types[col]);
            }
        }

        return new Result(Array.ConvertAll(names, n => Marshal.PtrToStringUTF8(n)!), types, rows, 0);
    }

    private static void ThrowIfError(IntPtr error)
    {
        if (error == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var fields = new IntPtr[12];
            IntPtr message = pldotnet_SPIError(error, fields, out int position, out int internalPosition, out int line);
            string? Field(int i) => Marshal.PtrToStringUTF8(fields[i]);
            throw new PostgresException(Marshal.PtrToStringUTF8(message)!, "ERROR", "ERROR", Field(0)!,
                Field(1), Field(2), position, internalPosition, Field(3), Field(4), Field(5),
                Field(6), Field(7), Field(8), Field(9), Field(10), line.ToString(), Field(11));
        }
        finally
        {
            pldotnet_FreeErrorData(error);
        }
    }

    [DllImport("pldotnet")]
    private static extern IntPtr pldotnet_SPIExecute(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        int count,
        OID[] types,
        IntPtr[] values,
        byte[] nulls,
        out ulong processed,
        out IntPtr error);

    [DllImport("pldotnet")]
    private static extern void pldotnet_SPIEndTransaction([MarshalAs(UnmanagedType.I1)] bool commit, out IntPtr error);

    [DllImport("pldotnet")]
    private static extern IntPtr pldotnet_SPIError(IntPtr error, [Out] IntPtr[] fields,
        out int position, out int internalPosition, out int line);

    [DllImport("pldotnet")]
    private static extern void pldotnet_FreeErrorData(IntPtr error);

    [DllImport("pldotnet")]
    private static extern int pldotnet_GetTableColumnNumber(IntPtr table);

    [DllImport("pldotnet")]
    private static extern void pldotnet_GetColProps(IntPtr table, [Out] OID[] types, [Out] IntPtr[] names);

    [DllImport("pldotnet")]
    private static extern void pldotnet_GetRow(IntPtr table, int row, [Out] IntPtr[] values, [Out] byte[] nulls);

    [DllImport("pldotnet")]
    private static extern void pldotnet_FreeTable(IntPtr table);

    internal sealed class Result(string[] names, OID[] types, object[][] rows, long affected)
    {
        public string[] Names { get; } = names;

        public OID[] Types { get; } = types;

        public object[][] Rows { get; } = rows;

        public long Affected { get; } = affected;
    }
}
