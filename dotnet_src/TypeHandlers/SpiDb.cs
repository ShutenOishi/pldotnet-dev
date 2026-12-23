using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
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

    private static class NoTracking<T> where T : DbContext
    {
        internal static readonly DbContextOptions<T> Options = Configure(new DbContextOptionsBuilder<T>())
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options;
    }

    /// <summary>Shared options for queries that do not need change tracking.</summary>
    public static DbContextOptions<T> NoTrackingOptions<T>() where T : DbContext => NoTracking<T>.Options;

    private static class Pool<T> where T : DbContext
    {
        // EF freezes the options used for pooling. Leave the ordinary
        // defaults independent. Retain at most one idle context per type.
        internal static readonly PooledDbContextFactory<T> Factory =
            new(Configure(new DbContextOptionsBuilder<T>()).Options, poolSize: 1);
    }

    /// <summary>
    /// Rent a stateless context for this invocation. Dispose it before returning.
    /// EF resets its own state, but custom fields can survive across SQL callers.
    /// </summary>
    public static T Rent<T>() where T : DbContext
    {
        Spi.CheckSession();
        return Pool<T>.Factory.CreateDbContext();
    }

    /// <summary>Rent from the same one-slot pool with tracking disabled for this lease.</summary>
    public static T RentNoTracking<T>() where T : DbContext
    {
        var db = Rent<T>();
        try
        {
            db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public static DbContextOptionsBuilder<T> Configure<T>(DbContextOptionsBuilder<T> builder)
        where T : DbContext
    {
        // Do not pass a DbConnection to the provider. Its connection service
        // expects an NpgsqlConnection and its update batch reads wire metadata.
        builder.UseNpgsql(pg => pg.SetPostgresVersion(Spi.ServerMajor, 0))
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

internal sealed class SpiBatchFactory(ModificationCommandBatchFactoryDependencies dependencies,
    IDbContextOptions options)
    : IModificationCommandBatchFactory
{
    // Bound the cost of binding the batch's parameters to each statement.
    private readonly int size = Math.Min(16, RelationalOptionsExtension.Extract(options).MaxBatchSize ?? 16);

    public ModificationCommandBatch Create() => new SpiModificationBatch(dependencies, size);
}

// Share the EF command and binding across a small group. Each DML
// statement still executes separately in SPI with its own row count.
internal sealed class SpiModificationBatch(ModificationCommandBatchFactoryDependencies dependencies, int size)
    : ReaderModificationCommandBatch(dependencies, size)
{
    protected override bool IsValid() => ParameterValues.Count <= 64 && base.IsValid();

    protected override void Consume(RelationalDataReader reader)
    {
        var results = reader.DbDataReader;
        var commands = ModificationCommands;
        var mappings = ResultSetMappings;
        for (int i = 0; i < commands.Count; ++i)
        {
            if (i > 0 && !results.NextResult())
                throw new InvalidOperationException("Missing SPI modification result.");

            var command = commands[i];
            if (mappings[i].HasFlag(ResultSetMapping.HasResultRow))
            {
                if (reader.Read())
                {
                    command.PropagateResults(reader);
                    if (!reader.Read()) continue;
                }
            }
            else if ((results is SpiDataReader spi ? spi.CurrentAffected : results.RecordsAffected) == 1)
            {
                continue;
            }

            throw new DbUpdateConcurrencyException("SPI expected exactly one modified row.", command.Entries);
        }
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
        if (connection.DbConnection is not SpiConnection spi)
            throw new InvalidOperationException("SaveChanges requires an SPI connection.");

        var previous = spi.SaveToken;
        connection.Open();
        spi.SaveToken = token;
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
                token.ThrowIfCancellationRequested();
                Spi.ThrowIfCancellationRequested();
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
            spi.SaveToken = previous;
            connection.Close();
        }
    }
}
