// Copyright (c) Pomelo Foundation. All rights reserved.
// Licensed under the MIT. See LICENSE in the project root for license information.

#pragma warning disable EF1001

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;
using Microsoft.EntityFrameworkCore.Update.Internal;
using MySqlConnector;
using Pomelo.EntityFrameworkCore.MySql.Extensions;
using Pomelo.EntityFrameworkCore.MySql.Metadata;
using Pomelo.EntityFrameworkCore.MySql.Storage.Internal;

namespace Pomelo.EntityFrameworkCore.MySql.Update.Internal
{
    public class MySqlBulkImporter : RelationalBulkImporter
    {
        private readonly IMySqlRelationalConnection _mySqlConnection;

        public MySqlBulkImporter(
            IMySqlRelationalConnection connection,
            IRelationalCommandBuilderFactory commandBuilderFactory,
            ISqlGenerationHelper sqlGenerationHelper,
            IRelationalCommandDiagnosticsLogger logger,
            ICurrentDbContext currentDbContext)
            : base(connection, commandBuilderFactory, sqlGenerationHelper, logger, currentDbContext)
        {
            _mySqlConnection = connection;
        }

        protected override bool CanExecuteNativeImport(IEntityType entityType, BulkImportOptions options)
        {
            if (_mySqlConnection.DbConnection is not MySqlConnection connection ||
                options?.BatchSize.HasValue == true ||
                options?.TableLock == true ||
                !new MySqlConnectionStringBuilder(connection.ConnectionString).AllowLoadLocalInfile)
            {
                return false;
            }

            var (_, storeObject) = GetTableAndStoreObject(entityType, options);
            return entityType.GetFlattenedProperties().Any(
                property => property.GetColumnName(storeObject) is not null
                            && property.GetComputedColumnSql() is null
                            && property.GetBeforeSaveBehavior() != PropertySaveBehavior.Ignore
                            && property.ValueGenerated != ValueGenerated.OnAddOrUpdate
                            && (options?.KeepIdentity == true
                                || property.GetValueGenerationStrategy(storeObject) != MySqlValueGenerationStrategy.IdentityColumn));
        }

        protected override void ExecuteNativeImport<TEntity>(
            IEntityType entityType,
            IEnumerable<TEntity> entities,
            BulkImportOptions options)
        {
            var (destinationTable, storeObject) = GetTableAndStoreObject(entityType, options);
            var reader = new EntityDataReader<TEntity>(
                entityType,
                entities,
                storeObject,
                options?.KeepIdentity ?? false,
                property => property.GetValueGenerationStrategy(storeObject) == MySqlValueGenerationStrategy.IdentityColumn);

            using (reader)
            {
                ExecuteBulkCopy(reader, destinationTable, options);
            }
        }

        protected override async Task ExecuteNativeImportAsync<TEntity>(
            IEntityType entityType,
            IEnumerable<TEntity> entities,
            BulkImportOptions options,
            CancellationToken cancellationToken)
        {
            var (destinationTable, storeObject) = GetTableAndStoreObject(entityType, options);
            var reader = new EntityDataReader<TEntity>(
                entityType,
                entities,
                storeObject,
                options?.KeepIdentity ?? false,
                property => property.GetValueGenerationStrategy(storeObject) == MySqlValueGenerationStrategy.IdentityColumn);

            await using (reader.ConfigureAwait(false))
            {
                await ExecuteBulkCopyAsync(reader, destinationTable, options, cancellationToken).ConfigureAwait(false);
            }
        }

        protected override async Task ExecuteNativeImportAsync<TEntity>(
            IEntityType entityType,
            IAsyncEnumerable<TEntity> entities,
            BulkImportOptions options,
            CancellationToken cancellationToken)
        {
            var (destinationTable, storeObject) = GetTableAndStoreObject(entityType, options);
            var reader = new EntityDataReader<TEntity>(
                entityType,
                entities,
                storeObject,
                options?.KeepIdentity ?? false,
                property => property.GetValueGenerationStrategy(storeObject) == MySqlValueGenerationStrategy.IdentityColumn,
                cancellationToken);

            await using (reader.ConfigureAwait(false))
            {
                await ExecuteBulkCopyAsync(reader, destinationTable, options, cancellationToken).ConfigureAwait(false);
            }
        }

        private MySqlBulkCopy CreateBulkCopy(string destinationTable, BulkImportOptions options)
        {
            var connection = (MySqlConnection)_mySqlConnection.DbConnection;
            var currentTransaction = _mySqlConnection.CurrentTransaction?.GetDbTransaction();
            var transaction = currentTransaction as MySqlTransaction;

            if (currentTransaction is not null && transaction is null)
            {
                throw new InvalidOperationException("The current transaction is not a MySqlTransaction.");
            }

            var bulkCopy = new MySqlBulkCopy(connection, transaction)
            {
                DestinationTableName = destinationTable
            };

            var timeout = GetEffectiveTimeout(options);
            if (timeout.HasValue)
            {
                bulkCopy.BulkCopyTimeout = timeout.Value;
            }

            return bulkCopy;
        }

        private void ExecuteBulkCopy(
            DbDataReader reader,
            string destinationTable,
            BulkImportOptions options)
        {
            var bulkCopy = CreateBulkCopy(destinationTable, options);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                bulkCopy.ColumnMappings.Add(new MySqlBulkCopyColumnMapping(i, reader.GetName(i)));
            }

            _mySqlConnection.Open();
            try
            {
                ThrowIfWarnings(bulkCopy.WriteToServer(reader));
            }
            finally
            {
                _mySqlConnection.Close();
            }
        }

        private async Task ExecuteBulkCopyAsync(
            DbDataReader reader,
            string destinationTable,
            BulkImportOptions options,
            CancellationToken cancellationToken)
        {
            var bulkCopy = CreateBulkCopy(destinationTable, options);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                bulkCopy.ColumnMappings.Add(new MySqlBulkCopyColumnMapping(i, reader.GetName(i)));
            }

            await _mySqlConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfWarnings(await bulkCopy.WriteToServerAsync(reader, cancellationToken).ConfigureAwait(false));
            }
            finally
            {
                await _mySqlConnection.CloseAsync().ConfigureAwait(false);
            }
        }

        private static void ThrowIfWarnings(MySqlBulkCopyResult result)
        {
            if (result.Warnings.Count > 0)
            {
                var warnings = string.Join(
                    "; ",
                    result.Warnings.Select(warning => $"{warning.Level} ({warning.ErrorCode}): {warning.Message}"));

                throw new InvalidOperationException(
                    $"MySQL bulk import reported warnings that may have caused data loss: {warnings}");
            }
        }
    }
}
