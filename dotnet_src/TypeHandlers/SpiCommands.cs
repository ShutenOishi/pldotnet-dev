using System;
using System.Collections;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Data;
using System.Linq;
using System.Threading;
using Npgsql;
using PlDotNET.Common;

namespace PlDotNET.Handler;

// The generated C# template aliases the old server-side entry points to
// these adapters. Public Npgsql owns the commands, parameters and types.
public sealed class SpiDataSource : IDisposable
{
    public static SpiDataSource Create() => new ();

    public SpiCommand CreateCommand(string sql) => new (sql);

    public void Dispose()
    {
    }
}

/// <summary>A logical connection to the current backend, with no transport.</summary>
public sealed class SpiConnection : DbConnection
{
    private ConnectionState state;

    // Keep alternating reads and saves from evicting one another. A null
    // token marks execution outside SaveChanges. A synchronous save uses
    // CancellationToken.None and still has its own rewrite slot.
    internal CancellationToken? SaveToken { get; set; }
    private SpiSql.Rewrite? queryRewrite, saveRewrite;
    internal SpiSql.Rewrite? LastRewrite
    {
        get => SaveToken.HasValue ? saveRewrite : queryRewrite;
        set
        {
            if (SaveToken.HasValue) saveRewrite = value;
            else queryRewrite = value;
        }
    }

    [AllowNull]
    public override string ConnectionString
    {
        get => string.Empty;
        set
        {
            if (!string.IsNullOrEmpty(value))
                throw new NotSupportedException("SPI uses the calling backend.");
        }
    }

    public override string Database => "current_database";
    public override string DataSource => "PostgreSQL SPI";
    public override string ServerVersion => $"{Spi.ServerMajor}.0";
    public override ConnectionState State => state;

    public override void Open()
    {
        Spi.CheckSession();
        state = ConnectionState.Open;
    }

    public override void Close() => state = ConnectionState.Closed;
    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
        throw new NotSupportedException("The calling SQL statement owns the transaction.");

    protected override DbCommand CreateDbCommand() => CreateCommand();
    public new SpiCommand CreateCommand() => new (string.Empty, this);

    // Legacy non-atomic CALL helpers. EF uses the DbConnection contract.
    public new SpiBatch CreateBatch() => new (this);
    public new SpiTransaction BeginTransaction()
    {
        CheckOpen();
        return new SpiTransaction();
    }

    internal void CheckOpen()
    {
        Spi.CheckSession();
        if (State != ConnectionState.Open)
            throw new InvalidOperationException("The SPI connection is closed.");
    }
}

public sealed class SpiTransaction
{
    public void Commit() => Spi.EndTransaction(true);

    public void Rollback() => Spi.EndTransaction(false);
}

public sealed class SpiBatch
{
    private readonly SpiConnection connection;

    internal SpiBatch(SpiConnection connection) => this.connection = connection;

    public List<NpgsqlBatchCommand> BatchCommands { get; } = [];

    public SpiDataReader ExecuteReader()
    {
        this.connection.CheckOpen();
        var reader = new SpiDataReader();
        foreach (var cmd in BatchCommands)
            Spi.Execute(cmd.CommandText, cmd.Parameters, reader);
        return reader;
    }
}

public sealed class SpiCommand(string sql, SpiConnection? connection = null) : DbCommand
{
    // A batch command supplies the public Npgsql parameter collection
    // without allocating a transport-capable NpgsqlCommand.
    private readonly NpgsqlBatchCommand command = new (sql);
    private SpiConnection? owner = connection;

    [AllowNull]
    public override string CommandText
    {
        get => command.CommandText;
        set => command.CommandText = value ?? string.Empty;
    }

    public override CommandType CommandType { get; set; } = CommandType.Text;
    public override UpdateRowSource UpdatedRowSource { get; set; }
    public override bool DesignTimeVisible { get; set; }
    public override int CommandTimeout
    {
        get => 0;
        set
        {
            if (value != 0)
                throw new NotSupportedException("Set PostgreSQL statement_timeout on the calling statement.");
        }
    }

    protected override DbConnection? DbConnection
    {
        get => owner;
        set => owner = (SpiConnection?)value;
    }

    protected override DbTransaction? DbTransaction
    {
        get => null;
        set
        {
            if (value != null)
                throw new NotSupportedException("SPI uses the current transaction.");
        }
    }

    protected override DbParameter CreateDbParameter() => new NpgsqlParameter();
    protected override DbParameterCollection DbParameterCollection => Parameters;
    public new NpgsqlParameterCollection Parameters => command.Parameters;
    public override void Prepare() => throw new NotSupportedException();
    public override void Cancel() => throw new NotSupportedException("Cancel the PostgreSQL statement.");

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => ExecuteReader(behavior);
    public new SpiDataReader ExecuteReader(CommandBehavior behavior = CommandBehavior.Default)
    {
        owner?.CheckOpen();
        if (CommandType != CommandType.Text || (behavior & ~CommandBehavior.SequentialAccess) != 0)
            throw new NotSupportedException($"SPI does not implement {CommandType} / {behavior}.");

        var reader = new SpiDataReader();
        Spi.Execute(CommandText, Parameters, reader, owner);
        return reader;
    }

    public override object? ExecuteScalar()
    {
        owner?.CheckOpen();
        if (CommandType != CommandType.Text)
            throw new NotSupportedException($"SPI does not implement {CommandType}.");
        return Spi.ExecuteScalar(CommandText, Parameters);
    }

    public override int ExecuteNonQuery()
    {
        using var reader = ExecuteReader();
        return reader.RecordsAffected;
    }
}

public sealed class SpiDataReader : DbDataReader
{
    private Spi.Result? current;
    private List<Spi.Result>? remaining;
    private long affected;
    private int index;
    private int row = -1;

    internal SpiDataReader() { }

    // Populate before returning the reader. Only multi-statement commands
    // need a collection. Keep the total available after the last result.
    internal void ReserveResults(int count)
    {
        if (count > 1 && current == null) remaining = new(count - 1);
    }

    internal void Add(Spi.Result result)
    {
        if (current == null) current = result;
        else (remaining ??= []).Add(result);
        affected = checked(affected + result.Affected);
    }

    public override int FieldCount => current?.FieldCount ?? 0;

    // EF checks one count per modification. Keep the public ADO.NET
    // aggregate intact across NextResult calls.
    internal long CurrentAffected => Current.Affected;

    public override int RecordsAffected => checked((int)affected);

    private Spi.Result Current => current ?? throw new InvalidOperationException("No current SPI result.");

    public override object this[int ordinal] => this.GetValue(ordinal);

    public override object this[string name] => this.GetValue(this.GetOrdinal(name));

    public override bool Read() => current != null && ++row < current.RowCount;

    public override bool NextResult()
    {
        row = -1;
        current = remaining != null && index < remaining.Count ? remaining[index++] : null;
        return current != null;
    }

    public override int GetOrdinal(string name)
    {
        var result = Current;
        for (int i = 0; i < result.FieldCount; ++i)
            if (name == result.ColumnAt(i).Name) return i;
        for (int i = 0; i < result.FieldCount; ++i)
            if (name.Equals(result.ColumnAt(i).Name, StringComparison.OrdinalIgnoreCase)) return i;
        throw new IndexOutOfRangeException(name);
    }

    public override string GetName(int ordinal) => Current.ColumnAt(ordinal).Name;

    public override Type GetFieldType(int ordinal) => DatumConversion.GetFieldType(Current.ColumnAt(ordinal).Type);

    public override object GetValue(int ordinal) => Current.GetValue(row, ordinal);

    public override bool IsDBNull(int ordinal) => Current.IsDBNull(row, ordinal);

    public override T GetFieldValue<T>(int ordinal)
    {
        if (typeof(T) == typeof(int)) return (T)(object)GetInt32(ordinal);
        object value = this.GetValue(ordinal);
        return value is DBNull && default(T) == null ? default! : (T)value;
    }

    public override bool GetBoolean(int ordinal) => this.GetFieldValue<bool>(ordinal);

    public override short GetInt16(int ordinal) => this.GetFieldValue<short>(ordinal);

    public override int GetInt32(int ordinal) => Current.GetInt32(row, ordinal);

    public override long GetInt64(int ordinal) => this.GetFieldValue<long>(ordinal);

    public override float GetFloat(int ordinal) => this.GetFieldValue<float>(ordinal);

    public override double GetDouble(int ordinal) => this.GetFieldValue<double>(ordinal);

    public override string GetString(int ordinal) => this.GetFieldValue<string>(ordinal);

    public override int Depth => 0;
    public override bool HasRows => current is { RowCount: > 0 };
    private bool closed;
    public override bool IsClosed => closed;

    public override void Close()
    {
        closed = true;
        current = null;
        remaining = null;
        affected = 0;
    }

    public override int GetValues(object[] values)
    {
        int count = Math.Min(FieldCount, values.Length);
        Current.CopyValues(row, values.AsSpan(0, count));
        return count;
    }

    public override string GetDataTypeName(int ordinal) => Current.ColumnAt(ordinal).Type.ToString();
    public override IEnumerator GetEnumerator() => new DbEnumerator(this, false);
    public override Guid GetGuid(int ordinal) => GetFieldValue<Guid>(ordinal);
    public override DateTime GetDateTime(int ordinal) => GetFieldValue<DateTime>(ordinal);
    public override decimal GetDecimal(int ordinal) => GetFieldValue<decimal>(ordinal);
    public override byte GetByte(int ordinal) => GetFieldValue<byte>(ordinal);
    public override char GetChar(int ordinal) => GetString(ordinal).Single();

    public override long GetBytes(int ordinal, long offset, byte[]? buffer, int start, int count) =>
        Copy<byte>(GetFieldValue<byte[]>(ordinal), offset, buffer, start, count);

    public override long GetChars(int ordinal, long offset, char[]? buffer, int start, int count) =>
        Copy<char>(GetString(ordinal), offset, buffer, start, count);

    private static long Copy<T>(ReadOnlySpan<T> source, long offset, T[]? buffer, int start, int count)
    {
        if (buffer is null) return source.Length;
        var remaining = source[checked((int)offset)..];
        int length = Math.Min(remaining.Length, count);
        remaining[..length].CopyTo(buffer.AsSpan(start, length));
        return length;
    }
}
