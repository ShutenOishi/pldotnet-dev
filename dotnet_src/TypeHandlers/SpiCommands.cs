using System;
using System.Collections;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Data;
using System.Linq;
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
    public override string ServerVersion => "19.0";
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
        var results = new List<Spi.Result>(BatchCommands.Count);
        foreach (var cmd in BatchCommands)
            Spi.Execute(cmd.CommandText, cmd.Parameters, results);
        return new SpiDataReader(results);
    }
}

public sealed class SpiCommand(string sql, SpiConnection? connection = null) : DbCommand
{
    private readonly NpgsqlCommand command = new (sql);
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
    protected override DbParameterCollection DbParameterCollection => command.Parameters;
    public new NpgsqlParameterCollection Parameters => command.Parameters;
    public override void Prepare() => throw new NotSupportedException();
    public override void Cancel() => throw new NotSupportedException("Cancel the PostgreSQL statement.");

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => ExecuteReader(behavior);
    public new SpiDataReader ExecuteReader(CommandBehavior behavior = CommandBehavior.Default)
    {
        owner?.CheckOpen();
        if (CommandType != CommandType.Text || (behavior & ~CommandBehavior.SequentialAccess) != 0)
            throw new NotSupportedException($"SPI does not implement {CommandType} / {behavior}.");

        return Spi.ExecuteReader(command);
    }

    public override object? ExecuteScalar()
    {
        owner?.CheckOpen();
        if (CommandType != CommandType.Text)
            throw new NotSupportedException($"SPI does not implement {CommandType}.");
        return Spi.ExecuteScalar(command);
    }

    public override int ExecuteNonQuery()
    {
        using var reader = ExecuteReader();
        return reader.RecordsAffected;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) command.Dispose();
        base.Dispose(disposing);
    }
}

public sealed class SpiDataReader : DbDataReader
{
    private readonly List<Spi.Result> results;
    private int index;
    private int row = -1;

    internal SpiDataReader(List<Spi.Result> results) => this.results = results;

    public override int FieldCount => this.index < this.results.Count ? this.Current.Names.Length : 0;

    public override int RecordsAffected => checked((int)this.results.Sum(r => r.Affected));

    private Spi.Result Current => this.results[this.index];

    public override object this[int ordinal] => this.GetValue(ordinal);

    public override object this[string name] => this.GetValue(this.GetOrdinal(name));

    public override bool Read() => this.index < this.results.Count && ++this.row < this.Current.Rows.Length;

    public override bool NextResult()
    {
        this.row = -1;
        return ++this.index < this.results.Count;
    }

    public override int GetOrdinal(string name)
    {
        int ordinal = Array.IndexOf(this.Current.Names, name);
        if (ordinal < 0)
        {
            ordinal = Array.FindIndex(this.Current.Names, n => name.Equals(n, StringComparison.OrdinalIgnoreCase));
        }

        return ordinal < 0 ? throw new IndexOutOfRangeException(name) : ordinal;
    }

    public override string GetName(int ordinal) => this.Current.Names[ordinal];

    public override Type GetFieldType(int ordinal) => DatumConversion.GetFieldType(this.Current.Types[ordinal]);

    public override object GetValue(int ordinal) => this.Current.Rows[this.row][ordinal];

    public override bool IsDBNull(int ordinal) => this.GetValue(ordinal) is DBNull;

    public override T GetFieldValue<T>(int ordinal)
    {
        object value = this.GetValue(ordinal);
        return value is DBNull && default(T) == null ? default! : (T)value;
    }

    public override bool GetBoolean(int ordinal) => this.GetFieldValue<bool>(ordinal);

    public override short GetInt16(int ordinal) => this.GetFieldValue<short>(ordinal);

    public override int GetInt32(int ordinal) => this.GetFieldValue<int>(ordinal);

    public override long GetInt64(int ordinal) => this.GetFieldValue<long>(ordinal);

    public override float GetFloat(int ordinal) => this.GetFieldValue<float>(ordinal);

    public override double GetDouble(int ordinal) => this.GetFieldValue<double>(ordinal);

    public override string GetString(int ordinal) => this.GetFieldValue<string>(ordinal);

    public override int Depth => 0;
    public override bool HasRows => index < results.Count && Current.Rows.Length != 0;
    private bool closed;
    public override bool IsClosed => closed;

    public override void Close()
    {
        closed = true;
        results.Clear();
    }

    public override int GetValues(object[] values)
    {
        int count = Math.Min(FieldCount, values.Length);
        Array.Copy(Current.Rows[row], values, count);
        return count;
    }

    public override string GetDataTypeName(int ordinal) => Current.Types[ordinal].ToString();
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
