using System;
using System.Collections.Generic;
using System.Data;
using System.Runtime.InteropServices;
using Npgsql;
using NpgsqlTypes;
using PlDotNET.Common;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("PlDotNET")]

namespace PlDotNET.Handler;

/// <summary>Execute a disconnected Npgsql command on PostgreSQL's current backend.</summary>
public static partial class Spi
{
    // Bound stack use even for SQL with many parameters or result columns.
    private const int StackSlots = 16;

    // The default also applies to offline model generation.
    internal static int ServerMajor { get; private set; } = 19;

    [DllImport("pldotnet")]
    private static extern nint pldotnet_GetPostgreSqlVersion();

    internal static void SetServerVersion()
    {
        string? version = Marshal.PtrToStringUTF8(pldotnet_GetPostgreSqlVersion());
        if (Version.TryParse(version, out var parsed)) ServerMajor = parsed.Major;
    }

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

    private static void Validate(NpgsqlCommand command)
    {
        if (command.Connection != null || command.CommandType != CommandType.Text)
        {
            throw new NotSupportedException("SPI requires a disconnected text command.");
        }
    }

    /// <summary>Run one positional statement with typed $1, $2, ... values.</summary>
    public static SpiDataReader ExecuteReader(string sql,
        params ReadOnlySpan<(NpgsqlDbType Type, object? Value)> parameters)
    {
        int count = parameters.Length;
        Span<OID> types = count <= StackSlots ? stackalloc OID[count] : new OID[count];
        Span<nint> values = count <= StackSlots ? stackalloc nint[count] : new nint[count];
        Span<byte> nulls = count <= StackSlots ? stackalloc byte[count] : new byte[count];
        BindPositional(sql, parameters, types, values, nulls);
        var reader = new SpiDataReader();
        reader.Add(ExecuteStatement(sql, types, values, nulls));
        return reader;
    }

    /// <summary>Run one positional statement and return its first value, or null for no rows.</summary>
    public static object? ExecuteScalar(string sql,
        params ReadOnlySpan<(NpgsqlDbType Type, object? Value)> parameters)
    {
        int count = parameters.Length;
        Span<OID> types = count <= StackSlots ? stackalloc OID[count] : new OID[count];
        Span<nint> values = count <= StackSlots ? stackalloc nint[count] : new nint[count];
        Span<byte> nulls = count <= StackSlots ? stackalloc byte[count] : new byte[count];
        BindPositional(sql, parameters, types, values, nulls);
        return ExecuteScalarCore(sql, types, values, nulls);
    }

    private static void BindPositional(string sql, ReadOnlySpan<(NpgsqlDbType Type, object? Value)> parameters,
        Span<OID> types, Span<nint> values, Span<byte> nulls)
    {
        ThrowIfCancellationRequested();
        if (!SpiSql.CanExecuteDirectly(sql))
            throw new ArgumentException("Expected one statement with positional values ($1, $2, ...). Use an NpgsqlCommand for @ or embedded semicolons.", nameof(sql));

        for (int i = 0; i < parameters.Length; ++i)
        {
            var (type, value) = parameters[i];
            types[i] = (OID)NpgsqlHelper.FindOid(type);
            bool isNull = value is null or DBNull;
            nulls[i] = (byte)(isNull ? 'n' : ' ');
            values[i] = isNull ? 0 : DatumConversion.OutputNullableValue(types[i], value!);
        }
    }

    public static SpiDataReader ExecuteReader(NpgsqlCommand command)
    {
        Validate(command);
        var reader = new SpiDataReader();
        Execute(command.CommandText, command.Parameters, reader);
        return reader;
    }

    public static object? ExecuteScalar(NpgsqlCommand command)
    {
        Validate(command);
        return ExecuteScalar(command.CommandText, command.Parameters);
    }

    internal static object? ExecuteScalar(string sql, NpgsqlParameterCollection parameters)
    {
        if (!SpiSql.CanExecuteDirectly(sql))
        {
            using var reader = new SpiDataReader();
            Execute(sql, parameters, reader);
            return reader.FieldCount > 0 && reader.Read() ? reader.GetValue(0) : null;
        }

        // A positional scalar still executes the whole statement (including
        // RETURNING and the row cap), but needs no reader or column names.
        int count = parameters.Count;
        Span<OID> types = count <= StackSlots ? stackalloc OID[count] : new OID[count];
        Span<nint> values = count <= StackSlots ? stackalloc nint[count] : new nint[count];
        Span<byte> nulls = count <= StackSlots ? stackalloc byte[count] : new byte[count];
        Bind(parameters, types, values, nulls);
        return ExecuteScalarCore(sql, types, values, nulls);
    }

    private static unsafe object? ExecuteScalarCore(string sql, ReadOnlySpan<OID> types,
        ReadOnlySpan<nint> values, ReadOnlySpan<byte> nulls)
    {
        Scalar scalar;
        nint table = pldotnet_SPIExecuteScalar(sql, types.Length, types, values, nulls,
            out ulong processed, out nint error, &scalar);
        ThrowIfError(error);
        if (scalar.Type != 0)
            return processed == 0 ? null : scalar.IsNull != 0 ? DBNull.Value : DatumConversion.InputValue(scalar.Value, scalar.Type);
        if (table == 0) return null;
        try
        {
            if (processed == 0) return null;
            // SPI has already executed the statement and checked the row cap.
            // Only copy the first row, even for multi-row RETURNING.
            OID type = pldotnet_GetScalar(table, out nint value, out byte isNull);
            if (type != 0)
                return isNull != 0 ? DBNull.Value : DatumConversion.InputValue(value, type);

            var first = ReadTable(table, 1);
            return first.FieldCount == 0 ? null : first.GetValue(0, 0);
        }
        finally
        {
            pldotnet_FreeTable(table);
        }
    }

    private static void Bind(NpgsqlParameterCollection parameters, Span<OID> types,
        Span<nint> values, Span<byte> nulls)
    {
        ThrowIfCancellationRequested();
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
            values[i] = isNull ? 0 : DatumConversion.OutputNullableValue(types[i], value!);
        }
    }

    internal static void Execute(string sql, NpgsqlParameterCollection parameters, SpiDataReader reader,
        SpiConnection? owner = null)
    {
        int count = parameters.Count;
        Span<OID> types = count <= StackSlots ? stackalloc OID[count] : new OID[count];
        Span<nint> values = count <= StackSlots ? stackalloc nint[count] : new nint[count];
        Span<byte> nulls = count <= StackSlots ? stackalloc byte[count] : new byte[count];
        Bind(parameters, types, values, nulls);

        // A matching rewrite has already passed the SQL validation below.
        var token = owner?.SaveToken ?? default;
        if (owner?.LastRewrite is { } cached && cached.Matches(sql, parameters))
        {
            reader.ReserveResults(cached.Statements.Length);
            foreach (var statement in cached.Statements)
            {
                token.ThrowIfCancellationRequested();
                reader.Add(ExecuteStatement(statement, types, values, nulls));
            }
            return;
        }

        // A single positional command needs neither rewriting nor a SQL copy.
        if (SpiSql.CanExecuteDirectly(sql))
        {
            token.ThrowIfCancellationRequested();
            reader.Add(ExecuteStatement(sql, types, values, nulls));
            return;
        }

        // Never materialize an arbitrary script just to look for a cache hit.
        bool remember = owner != null && sql.Length <= 8192 && count is > 0 and <= 64;
        for (int i = 0; remember && i < count; ++i)
            remember = parameters[i].ParameterName.Length <= 256;
        List<SpiSql.Statement>? rewritten = remember ? new() : null;
        foreach (var statement in SpiSql.Statements(sql, parameters, remember))
        {
            token.ThrowIfCancellationRequested();
            if (rewritten?.Count == 16) rewritten = null;
            rewritten?.Add(statement);
            reader.Add(ExecuteStatement(statement, types, values, nulls));
        }
        if (rewritten is { Count: > 0 })
            owner!.LastRewrite = new SpiSql.Rewrite(sql, parameters, rewritten.ToArray());
    }

    private static Result ExecuteStatement(SpiSql.Statement statement, ReadOnlySpan<OID> types,
        ReadOnlySpan<nint> values, ReadOnlySpan<byte> nulls) =>
        ExecuteStatement(statement.Sql, types.Slice(statement.Offset, statement.Count),
            values.Slice(statement.Offset, statement.Count), nulls.Slice(statement.Offset, statement.Count));

    private static Result ExecuteStatement(string sql, ReadOnlySpan<OID> types,
        ReadOnlySpan<nint> values, ReadOnlySpan<byte> nulls)
    {
        nint table = pldotnet_SPIExecute(sql, types.Length, types, values, nulls,
            out ulong processed, out nint error);
        ThrowIfError(error);
        if (table == 0)
            return processed == 1 ? OneAffected : new Table([], [], 0, checked((long)processed));

        try
        {
            if (processed == 1)
            {
                OID type = pldotnet_GetSingleCell(table, out nint value, out byte isNull, out nint name);
                if (type != 0)
                {
                    ThrowIfCancellationRequested();
                    var column = new Column(Marshal.PtrToStringUTF8(name)!, type);
                    if (type == OID.INT4OID && isNull == 0)
                        return new IntegerCell(column, unchecked((int)value));
                    return new Cell(column, isNull != 0 ? DBNull.Value : DatumConversion.InputValue(value, type));
                }
            }
            return ReadTable(table, checked((int)processed));
        }
        finally
        {
            pldotnet_FreeTable(table);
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
        // Bound native scratch space by cells, even for very wide readers.
        // A zero-column SELECT FROM still has a row count.
        const int batchSlots = 64;
        int batchSize = Math.Clamp(count, 1, Math.Max(1, batchSlots / Math.Max(1, columns)));
        int slots = columns * batchSize;
        Span<nint> pointers = slots <= batchSlots ? stackalloc nint[slots] : new nint[slots];
        Span<byte> nulls = slots <= batchSlots ? stackalloc byte[slots] : new byte[slots];
        Span<OID> types = columns <= batchSlots ? stackalloc OID[columns] : new OID[columns];
        pldotnet_GetColProps(table, types, pointers);

        // Keep the small one-column INT4 reader compact. All other shapes,
        // including zero/one row and wider projections, keep their old path.
        if (columns == 1 && count is > 1 and <= batchSlots && types[0] == OID.INT4OID)
        {
            var column = new Column(Marshal.PtrToStringUTF8(pointers[0])!, types[0]);
            var packedValues = new int[count];
            ulong missing = 0;
            ThrowIfCancellationRequested();
            pldotnet_GetRows(table, 0, count, pointers, nulls);
            for (int i = 0; i < count; ++i)
            {
                if (nulls[i] != 0)
                    missing |= 1UL << i;
                else
                    packedValues[i] = unchecked((int)pointers[i]);
            }
            return new SmallIntegerTable(column, packedValues, missing);
        }

        var metadata = new Column[columns];
        for (int col = 0; col < columns; col++)
            metadata[col] = new Column(Marshal.PtrToStringUTF8(pointers[col])!, types[col]);

        // Materialize integer projections without boxing every non-NULL
        // field. The descriptor belongs to this execution, even on a plan hit.
        int length = checked(count * columns);
        int?[]? integers = columns != 0 && types.IndexOfAnyExcept(OID.INT4OID) < 0
            ? new int?[length] : null;
        object[]? cells = integers == null ? new object[length] : null;

        // Reuse the name slots for borrowed Datums. Copy into a single
        // row-major buffer so a short row needs no separate object array.
        int dest = 0;
        for (int row = 0; row < count && columns != 0; row += batchSize)
        {
            if ((row & 255) < batchSize) ThrowIfCancellationRequested();
            int rows = Math.Min(batchSize, count - row);
            pldotnet_GetRows(table, row, rows, pointers, nulls);
            if (integers != null)
            {
                for (int i = 0; i < rows * columns; ++i)
                    integers[dest++] = nulls[i] == 0 ? unchecked((int)pointers[i]) : null;
                continue;
            }
            int src = 0;
            for (int i = 0; i < rows; i++)
            {
                for (int col = 0; col < columns; col++, src++)
                    cells![dest++] = nulls[src] != 0
                        ? DBNull.Value
                        : DatumConversion.InputValue(pointers[src], types[col]);
            }
        }

        return integers != null ? new IntegerTable(metadata, integers, count)
                                : new Table(metadata, cells!, count, 0);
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

    [LibraryImport("pldotnet", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint pldotnet_SPIExecute(
        string sql,
        int count,
        ReadOnlySpan<OID> types,
        ReadOnlySpan<nint> values,
        ReadOnlySpan<byte> nulls,
        out ulong processed,
        out IntPtr error);

    [StructLayout(LayoutKind.Sequential)]
    private struct Scalar
    {
        public nint Value;
        public OID Type;
        public byte IsNull;
    }

    [LibraryImport("pldotnet", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial nint pldotnet_SPIExecuteScalar(
        string sql, int count, ReadOnlySpan<OID> types, ReadOnlySpan<nint> values,
        ReadOnlySpan<byte> nulls, out ulong processed, out nint error, Scalar* scalar);

    [DllImport("pldotnet")]
    private static extern void pldotnet_SPIEndTransaction([MarshalAs(UnmanagedType.I1)] bool commit, out IntPtr error);

    [DllImport("pldotnet")]
    private static extern IntPtr pldotnet_SPIError(IntPtr error, [Out] IntPtr[] fields,
        out int position, out int internalPosition, out int line);

    [DllImport("pldotnet")]
    private static extern void pldotnet_FreeErrorData(IntPtr error);

    [DllImport("pldotnet")]
    private static extern int pldotnet_GetTableColumnNumber(IntPtr table);

    [LibraryImport("pldotnet")]
    private static partial void pldotnet_GetColProps(nint table, Span<OID> types, Span<nint> names);

    [LibraryImport("pldotnet")]
    private static partial OID pldotnet_GetScalar(nint table, out nint value, out byte isNull);

    [LibraryImport("pldotnet")]
    private static partial OID pldotnet_GetSingleCell(nint table, out nint value, out byte isNull, out nint name);

    [LibraryImport("pldotnet")]
    private static partial void pldotnet_GetRows(nint table, int first, int count, Span<nint> values, Span<byte> nulls);

    [DllImport("pldotnet")]
    private static extern void pldotnet_FreeTable(IntPtr table);

    internal readonly record struct Column(string Name, OID Type);

    private static readonly Result OneAffected = new Table([], [], 0, 1);

    internal abstract class Result(int rowCount, long affected)
    {
        public int RowCount { get; } = rowCount;
        public long Affected { get; } = affected;
        public abstract int FieldCount { get; }
        public abstract Column ColumnAt(int ordinal);
        public abstract object GetValue(int row, int ordinal);
        public virtual bool IsDBNull(int row, int ordinal) => GetValue(row, ordinal) is DBNull;
        public virtual int GetInt32(int row, int ordinal) => (int)GetValue(row, ordinal);

        public virtual void CopyValues(int row, Span<object> values)
        {
            if ((uint)row >= (uint)RowCount) throw new IndexOutOfRangeException();
            for (int i = 0; i < values.Length; ++i) values[i] = GetValue(row, i);
        }
    }

    private abstract class SingleCell(Column column) : Result(1, 0)
    {
        public override int FieldCount => 1;
        public override Column ColumnAt(int ordinal) => ordinal == 0 ? column : throw new IndexOutOfRangeException();
        protected static void Check(int row, int ordinal)
        {
            if ((row | ordinal) != 0) throw new IndexOutOfRangeException();
        }
    }

    private sealed class Cell(Column column, object value) : SingleCell(column)
    {
        public override object GetValue(int row, int ordinal)
        {
            Check(row, ordinal);
            return value;
        }
    }

    // EF reads counts and generated keys through the typed reader API.
    private sealed class IntegerCell(Column column, int value) : SingleCell(column)
    {
        public override object GetValue(int row, int ordinal) => GetInt32(row, ordinal);
        public override bool IsDBNull(int row, int ordinal)
        {
            Check(row, ordinal);
            return false;
        }
        public override int GetInt32(int row, int ordinal)
        {
            Check(row, ordinal);
            return value;
        }
    }

    private abstract class Rows(Column[] columns, int rowCount, long affected) : Result(rowCount, affected)
    {
        public override int FieldCount => columns.Length;
        public override Column ColumnAt(int ordinal) => columns[ordinal];
        protected int Index(int row, int ordinal)
        {
            if ((uint)row >= (uint)RowCount || (uint)ordinal >= (uint)columns.Length)
                throw new IndexOutOfRangeException();
            return row * columns.Length + ordinal;
        }
    }

    private sealed class Table(Column[] columns, object[] cells, int rowCount, long affected)
        : Rows(columns, rowCount, affected)
    {
        public override object GetValue(int row, int ordinal) => cells[Index(row, ordinal)];
        public override void CopyValues(int row, Span<object> values)
        {
            if ((uint)row >= (uint)RowCount) throw new IndexOutOfRangeException();
            cells.AsSpan(row * FieldCount, values.Length).CopyTo(values);
        }
    }

    private sealed class SmallIntegerTable(Column column, int[] cells, ulong missing)
        : Result(cells.Length, 0)
    {
        public override int FieldCount => 1;
        public override Column ColumnAt(int ordinal) => ordinal == 0
            ? column : throw new IndexOutOfRangeException();

        private bool IsMissing(int row, int ordinal)
        {
            if ((uint)row >= (uint)RowCount || ordinal != 0)
                throw new IndexOutOfRangeException();
            return (missing & (1UL << row)) != 0;
        }

        public override object GetValue(int row, int ordinal) =>
            IsMissing(row, ordinal) ? DBNull.Value : cells[row];

        public override bool IsDBNull(int row, int ordinal) => IsMissing(row, ordinal);

        public override int GetInt32(int row, int ordinal) =>
            IsMissing(row, ordinal) ? throw new InvalidCastException("Cannot read SQL NULL as Int32.") : cells[row];
    }

    private sealed class IntegerTable(Column[] columns, int?[] cells, int rowCount)
        : Rows(columns, rowCount, 0)
    {
        public override object GetValue(int row, int ordinal) =>
            cells[Index(row, ordinal)] is int value ? value : DBNull.Value;
        public override bool IsDBNull(int row, int ordinal) => !cells[Index(row, ordinal)].HasValue;
        public override int GetInt32(int row, int ordinal) =>
            cells[Index(row, ordinal)] ?? throw new InvalidCastException("Cannot read SQL NULL as Int32.");
    }
}
