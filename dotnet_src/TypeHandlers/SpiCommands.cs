using System;
using System.Collections.Generic;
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

public sealed class SpiConnection : IDisposable
{
    public ConnectionState State { get; private set; }

    public void Open() => this.State = ConnectionState.Open;

    public void Close() => this.State = ConnectionState.Closed;

    public void Dispose() => this.Close();

    public SpiCommand CreateCommand() => new (string.Empty, this);

    public SpiBatch CreateBatch() => new (this);

    public SpiTransaction BeginTransaction()
    {
        this.CheckOpen();
        return new SpiTransaction();
    }

    internal void CheckOpen()
    {
        if (this.State != ConnectionState.Open)
        {
            throw new InvalidOperationException("The SPI connection is closed.");
        }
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

    public List<NpgsqlBatchCommand> BatchCommands { get; } = new ();

    public SpiDataReader ExecuteReader()
    {
        this.connection.CheckOpen();
        return new SpiDataReader(this.BatchCommands.SelectMany(cmd => Spi.Execute(cmd.CommandText, cmd.Parameters)));
    }
}

public sealed class SpiCommand : IDisposable
{
    private readonly NpgsqlCommand command;
    private readonly SpiConnection connection;

    public SpiCommand(string sql, SpiConnection connection = null)
    {
        this.command = new NpgsqlCommand(sql);
        this.connection = connection;
    }

    public string CommandText
    {
        get => this.command.CommandText;
        set => this.command.CommandText = value;
    }

    public NpgsqlParameterCollection Parameters => this.command.Parameters;

    public SpiDataReader ExecuteReader(CommandBehavior behavior = CommandBehavior.Default)
    {
        this.connection?.CheckOpen();
        if (behavior != CommandBehavior.Default)
        {
            throw new NotSupportedException($"SPI does not implement {behavior}.");
        }

        return Spi.ExecuteReader(this.command);
    }

    public object ExecuteScalar()
    {
        this.connection?.CheckOpen();
        return Spi.ExecuteScalar(this.command);
    }

    public int ExecuteNonQuery()
    {
        using var reader = this.ExecuteReader();
        return reader.RecordsAffected;
    }

    public void Dispose() => this.command.Dispose();
}

public sealed class SpiDataReader : IDisposable
{
    private readonly List<Spi.Result> results;
    private int index;
    private int row = -1;

    internal SpiDataReader(IEnumerable<Spi.Result> results)
    {
        this.results = results.ToList();
    }

    public int FieldCount => this.index < this.results.Count ? this.Current.Names.Length : 0;

    public int RecordsAffected => checked((int)this.results.Sum(r => r.Affected));

    private Spi.Result Current => this.results[this.index];

    public object this[int ordinal] => this.GetValue(ordinal);

    public object this[string name] => this.GetValue(this.GetOrdinal(name));

    public bool Read() => this.index < this.results.Count && ++this.row < this.Current.Rows.Length;

    public bool NextResult()
    {
        this.row = -1;
        return ++this.index < this.results.Count;
    }

    public int GetOrdinal(string name)
    {
        int ordinal = Array.IndexOf(this.Current.Names, name);
        if (ordinal < 0)
        {
            ordinal = Array.FindIndex(this.Current.Names, n => name.Equals(n, StringComparison.OrdinalIgnoreCase));
        }

        return ordinal < 0 ? throw new IndexOutOfRangeException(name) : ordinal;
    }

    public string GetName(int ordinal) => this.Current.Names[ordinal];

    public Type GetFieldType(int ordinal) => DatumConversion.GetFieldType(this.Current.Types[ordinal]);

    public object GetValue(int ordinal) => this.Current.Rows[this.row][ordinal];

    public bool IsDBNull(int ordinal) => this.GetValue(ordinal) is DBNull;

    public T GetFieldValue<T>(int ordinal)
    {
        object value = this.GetValue(ordinal);
        return value is DBNull && default(T) == null ? default : (T)value;
    }

    public bool GetBoolean(int ordinal) => this.GetFieldValue<bool>(ordinal);

    public short GetInt16(int ordinal) => this.GetFieldValue<short>(ordinal);

    public int GetInt32(int ordinal) => this.GetFieldValue<int>(ordinal);

    public long GetInt64(int ordinal) => this.GetFieldValue<long>(ordinal);

    public float GetFloat(int ordinal) => this.GetFieldValue<float>(ordinal);

    public double GetDouble(int ordinal) => this.GetFieldValue<double>(ordinal);

    public string GetString(int ordinal) => this.GetFieldValue<string>(ordinal);

    public void Dispose() => this.results.Clear();
}
