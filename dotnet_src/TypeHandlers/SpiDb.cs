using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;

namespace PlDotNET.Handler;

/// <summary>Configure Npgsql's PostgreSQL dialect for in-backend execution.</summary>
public static class SpiDb
{
    // Keep configuration on the closed generic type, without a global
    // dictionary rooting collectible user context types. A connection and
    // change tracker still belong to each new DbContext instance.
    private static class Defaults<T> where T : DbContext
    {
        internal static readonly DbContextOptions<T> Options =
            Configure(new DbContextOptionsBuilder<T>()).Options;
    }

    /// <summary>Shared default options for this backend and context type.</summary>
    public static DbContextOptions<T> Options<T>() where T : DbContext => Defaults<T>.Options;

    public static DbContextOptionsBuilder<T> Configure<T>(DbContextOptionsBuilder<T> builder)
        where T : DbContext
    {
        // Do not pass a DbConnection to the provider. Its connection service
        // expects an NpgsqlConnection and its update batch reads wire metadata.
        builder.UseNpgsql(pg => pg.SetPostgresVersion(19, 0))
            .ReplaceService<IRelationalConnection, SpiRelationalConnection>()
            .ReplaceService<IModificationCommandBatchFactory, SpiBatchFactory>()
            .ReplaceService<IBatchExecutor, SpiBatchExecutor>();
        return builder;
    }
}

internal sealed class SpiRelationalConnection(RelationalConnectionDependencies dependencies)
    : RelationalConnection(dependencies)
{
    protected override DbConnection CreateDbConnection() => new SpiConnection();
}

internal sealed class SpiBatchFactory(ModificationCommandBatchFactoryDependencies dependencies)
    : IModificationCommandBatchFactory
{
    public ModificationCommandBatch Create() => new SpiModificationBatch(dependencies);
}

// One DML statement per SPI call. RETURNING carries generated values.
// Without RETURNING use SPI_processed for optimistic concurrency.
internal sealed class SpiModificationBatch(ModificationCommandBatchFactoryDependencies dependencies)
    : ReaderModificationCommandBatch(dependencies)
{
    protected override int MaxBatchSize => 1;

    protected override void Consume(RelationalDataReader reader)
    {
        var command = ModificationCommands[0];
        if (ResultSetMappings[0].HasFlag(ResultSetMapping.HasResultRow))
        {
            if (reader.Read())
            {
                command.PropagateResults(reader);
                if (!reader.Read()) return;
            }
        }
        else if (reader.DbDataReader.RecordsAffected == 1)
        {
            return;
        }

        throw new DbUpdateConcurrencyException("SPI expected exactly one modified row.", command.Entries);
    }

    protected override Task ConsumeAsync(RelationalDataReader reader, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Consume(reader);
        return Task.CompletedTask;
    }
}

// The outer transaction belongs to PostgreSQL. A failed SaveChanges must
// undo earlier commands even when the caller catches DbUpdateException.
internal sealed class SpiBatchExecutor : IBatchExecutor
{
    public int Execute(IEnumerable<ModificationCommandBatch> batches, IRelationalConnection connection) =>
        ExecuteCore(batches, connection, default);

    public Task<int> ExecuteAsync(IEnumerable<ModificationCommandBatch> batches,
        IRelationalConnection connection, CancellationToken cancellationToken = default) =>
        Task.FromResult(ExecuteCore(batches, connection, cancellationToken));

    private static int ExecuteCore(IEnumerable<ModificationCommandBatch> batches,
        IRelationalConnection connection, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (connection.DbConnection is not SpiConnection)
            throw new InvalidOperationException("SaveChanges requires an SPI connection.");

        connection.Open();
        try
        {
            var scope = Spi.BeginSave();
            bool success = false;
            try
            {
                int count = 0;
                foreach (var batch in batches)
                {
                    token.ThrowIfCancellationRequested();
                    batch.Execute(connection);
                    count += batch.ModificationCommands.Count;
                }
                success = true;
                return count;
            }
            finally
            {
                Spi.EndSave(scope, success);
            }
        }
        finally
        {
            connection.Close();
        }
    }
}
