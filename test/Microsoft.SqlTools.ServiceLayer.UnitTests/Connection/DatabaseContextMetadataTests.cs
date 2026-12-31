//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable

using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlTools.Hosting.Protocol;
using Microsoft.SqlTools.Hosting.Protocol.Contracts;
using Microsoft.SqlTools.ServiceLayer.Connection;
using Microsoft.SqlTools.ServiceLayer.Connection.Contracts;
using Microsoft.SqlTools.ServiceLayer.Connection.ReliableConnection;
using Microsoft.SqlTools.ServiceLayer.UnitTests.Utility;
using Moq;
using Moq.Protected;
using NUnit.Framework;

namespace Microsoft.SqlTools.ServiceLayer.UnitTests.Connection
{
    /// <summary>
    /// Verifies database metadata refreshes without modifying or querying the user's session.
    /// </summary>
    [TestFixture]
    public class DatabaseContextMetadataTests
    {
        private const string NewDatabase = "newDatabase";
        private Mock<DbConnection> defaultConnection;
        private Mock<ISqlConnectionFactory> factory;
        private Mock<IProtocolEndpoint> serviceHost;
        private Mock<ConnectionService> serviceMock;
        private ConnectionService service;
        private ConnectionInfo info;
        private ConnectionChangedParams notification;

        /// <summary>
        /// Creates a connected owner without opening a network connection.
        /// </summary>
        [SetUp]
        public void SetUp()
        {
            defaultConnection = new Mock<DbConnection>(MockBehavior.Strict);
            defaultConnection.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
            defaultConnection.SetupGet(connection => connection.State).Returns(ConnectionState.Open);
            defaultConnection.SetupGet(connection => connection.Database).Returns(NewDatabase);
            factory = new Mock<ISqlConnectionFactory>(MockBehavior.Strict);
            serviceHost = new Mock<IProtocolEndpoint>();
            notification = null;
            serviceHost.Setup(host => host.SendEvent(ConnectionChangedNotification.Type, It.IsAny<ConnectionChangedParams>()))
                .Callback<EventType<ConnectionChangedParams>, ConnectionChangedParams>((_, parameters) => notification = parameters)
                .Returns(Task.CompletedTask);
            serviceMock = new Mock<ConnectionService>(factory.Object) { CallBase = true };
            serviceMock.Setup(value => value.ReadServerInfo(It.IsAny<DbConnection>()))
                .Callback<DbConnection>(connection => Assert.That(connection.State, Is.EqualTo(ConnectionState.Open)))
                .Returns(new ServerInfo { DatabaseServiceTier = "Premium", DatabaseServiceObjective = "P2", ServerMajorVersion = 16 });
            service = serviceMock.Object;
            service.ServiceHost = serviceHost.Object;
            info = new ConnectionInfo(factory.Object, TestObjects.ScriptUri, TestObjects.GetTestConnectionDetails());
            info.AddConnection(ConnectionType.Default, defaultConnection.Object);
            service.OwnerToConnectionMap[TestObjects.ScriptUri] = info;
        }

        /// <summary>
        /// Metadata uses a disposable, non-enlisted connection to the updated database, not the query session.
        /// </summary>
        [Test]
        public void RefreshUsesSeparateConnection()
        {
            var metadataConnection = CreateMetadataConnection();
            string metadataConnectionString = null;
            factory.Setup(connectionFactory => connectionFactory.CreateSqlConnection(It.IsAny<string>(), It.IsAny<string>(), null))
                .Callback<string, string, SqlRetryLogicBaseProvider>((connectionString, _, __) => metadataConnectionString = connectionString)
                .Returns(metadataConnection.Object);

            Assert.That(service.ChangeConnectionDatabaseContext(info.OwnerUri, NewDatabase), Is.True);

            var builder = new SqlConnectionStringBuilder(metadataConnectionString);
            Assert.That(builder.InitialCatalog, Is.EqualTo(NewDatabase));
            Assert.That(builder.Enlist, Is.False);
            Assert.That(info.CountConnections, Is.EqualTo(1));
            Assert.That(info.ConnectionDetails.DatabaseName, Is.EqualTo(NewDatabase));
            Assert.That(notification.Connection.DatabaseName, Is.EqualTo(NewDatabase));
            Assert.That(notification.ServerInfo.DatabaseServiceTier, Is.EqualTo("Premium"));
            Assert.That(notification.ServerInfo.DatabaseServiceObjective, Is.EqualTo("P2"));
            Assert.That(notification.ServerInfo.ServerMajorVersion, Is.EqualTo(16));
            metadataConnection.Verify(connection => connection.Open(), Times.Once());
            serviceMock.Verify(value => value.ReadServerInfo(metadataConnection.Object), Times.Once());
            serviceMock.Verify(value => value.ReadServerInfo(defaultConnection.Object), Times.Never());
            metadataConnection.Protected().Verify("Dispose", Times.Once(), true);
            defaultConnection.Protected().Verify<DbCommand>("CreateDbCommand", Times.Never());
        }

        /// <summary>
        /// Closed default connections retain the requested context without opening a metadata connection.
        /// </summary>
        [TestCase(ConnectionState.Closed)]
        [TestCase(ConnectionState.Broken)]
        public void InactiveDefaultConnectionSkipsRefresh(ConnectionState state)
        {
            defaultConnection.SetupGet(connection => connection.State).Returns(state);
            defaultConnection.SetupGet(connection => connection.Database).Returns("oldDatabase");

            Assert.That(service.ChangeConnectionDatabaseContext(info.OwnerUri, NewDatabase), Is.True);

            Assert.That(info.ConnectionDetails.DatabaseName, Is.EqualTo(NewDatabase));
            Assert.That(notification.Connection.DatabaseName, Is.EqualTo(NewDatabase));
            Assert.That(notification.ServerInfo, Is.Null);
            factory.Verify(connectionFactory => connectionFactory.CreateSqlConnection(It.IsAny<string>(), It.IsAny<string>(), null), Times.Never());
        }

        /// <summary>
        /// Optional metadata failures do not undo a successful context change and always dispose the connection.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void RefreshFailurePreservesContext(bool failOnOpen)
        {
            var metadataConnection = CreateMetadataConnection();
            if (failOnOpen)
            {
                metadataConnection.Setup(connection => connection.Open()).Throws(new InvalidOperationException("Cannot connect"));
            }
            else
            {
                serviceMock.Setup(value => value.ReadServerInfo(metadataConnection.Object))
                    .Throws(new InvalidOperationException("Cannot read metadata"));
            }
            factory.Setup(connectionFactory => connectionFactory.CreateSqlConnection(It.IsAny<string>(), It.IsAny<string>(), null))
                .Returns(metadataConnection.Object);

            Assert.That(service.ChangeConnectionDatabaseContext(info.OwnerUri, NewDatabase), Is.True);

            Assert.That(info.ConnectionDetails.DatabaseName, Is.EqualTo(NewDatabase));
            Assert.That(notification.Connection.DatabaseName, Is.EqualTo(NewDatabase));
            Assert.That(notification.ServerInfo, Is.Null);
            metadataConnection.Protected().Verify("Dispose", Times.Once(), true);
        }

        /// <summary>
        /// Callback-based authentication supplies a fresh token for the metadata connection's resource.
        /// </summary>
        [Test]
        public void RefreshUsesFreshAzureToken()
        {
            var metadataConnection = CreateMetadataConnection();
            info.ConnectionDetails.AuthenticationType = "AzureMFA";
            info.ConnectionDetails.AzureAccountToken = "old-token";
            info.AzureResourceUri = "https://database.windows.net/";
            string requestedResource = null;
            info.AzureTokenFetcher = resource =>
            {
                requestedResource = resource;
                return Task.FromResult(("fresh-token", DateTimeOffset.UtcNow.AddHours(1)));
            };
            factory.Setup(connectionFactory => connectionFactory.CreateSqlConnection(It.IsAny<string>(), "fresh-token", null))
                .Returns(metadataConnection.Object);

            Assert.That(service.ChangeConnectionDatabaseContext(info.OwnerUri, NewDatabase), Is.True);

            Assert.That(requestedResource, Is.EqualTo(info.AzureResourceUri));
            Assert.That(info.ConnectionDetails.AzureAccountToken, Is.EqualTo("old-token"));
            Assert.That(notification.ServerInfo.DatabaseServiceTier, Is.EqualTo("Premium"));
        }

        /// <summary>
        /// DAC sessions cannot open a second connection, so optional metadata is skipped.
        /// </summary>
        [Test]
        public void DedicatedAdminConnectionSkipsRefresh()
        {
            info.ConnectionDetails.ServerName = "admin:server";

            Assert.That(service.ChangeConnectionDatabaseContext(info.OwnerUri, NewDatabase), Is.True);

            Assert.That(notification.ServerInfo, Is.Null);
            factory.Verify(connectionFactory => connectionFactory.CreateSqlConnection(It.IsAny<string>(), It.IsAny<string>(), null), Times.Never());
        }

        /// <summary>
        /// Server metadata preserves distinct non-null service properties and handles unsupported or absent columns.
        /// </summary>
        [TestCase("Premium", "P2", 9)]
        [TestCase(null, "P2", 9)]
        [TestCase("Premium", null, 9)]
        [TestCase(null, null, 9)]
        [TestCase(null, null, 7)]
        public void ServerVersionReadsDatabaseServiceProperties(string tier, string objective, int fieldCount)
        {
            using (var result = new DataTable())
            {
                for (int i = 0; i < fieldCount; i++)
                {
                    result.Columns.Add("Column" + i, typeof(object));
                }
                object[] row = { 5, "16.0.1000.0", "RTM", "SQL Azure", "machine", "server", 1,
                    (object)tier ?? DBNull.Value, (object)objective ?? DBNull.Value };
                Array.Resize(ref row, fieldCount);
                result.Rows.Add(row);
                using (var reader = result.CreateDataReader())
                {
                    var serverInfo = ReliableConnectionHelper.ReadServerInfo(reader);

                    Assert.That(serverInfo.DatabaseServiceTier, Is.EqualTo(tier));
                    Assert.That(serverInfo.DatabaseServiceObjective, Is.EqualTo(objective));
                    Assert.That(serverInfo.EngineEditionId, Is.EqualTo(5));
                    Assert.That(serverInfo.ServerMajorVersion, Is.EqualTo(16));
                }
            }
        }

        [Test]
        public async Task DatabaseSwitchDetachesLeasedEditWithoutAffectingItsReplacement()
        {
            var edit = new Mock<DbConnection>();
            edit.SetupGet(c => c.State).Returns(ConnectionState.Open);
            edit.SetupGet(c => c.Database).Returns(info.ConnectionDetails.DatabaseName);
            info.AddConnection(ConnectionType.Edit, edit.Object);
            using var result = CreateDatabaseContextResult();
            var metadata = CreateMetadataConnection();
            SetupAsyncReader(metadata, result);
            factory.Setup(f => f.CreateSqlConnection(It.IsAny<string>(), It.IsAny<string>(), null)).Returns(metadata.Object);
            var replacement = new Mock<DbConnection>();
            replacement.SetupGet(c => c.State).Returns(ConnectionState.Open);
            replacement.SetupGet(c => c.Database).Returns(NewDatabase);

            await service.WithEditConnectionAsync(info.OwnerUri, CancellationToken.None, async original =>
            {
                Assert.That(original, Is.SameAs(edit.Object));
                Assert.That(await service.ChangeConnectionDatabaseContextAsync(info.OwnerUri, NewDatabase)
                    .WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
                Assert.That(info.HasConnectionType(ConnectionType.Edit), Is.False);
                edit.Verify(c => c.ChangeDatabaseAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
                edit.Protected().Verify("Dispose", Times.Never(), ItExpr.IsAny<bool>());
                info.AddConnection(ConnectionType.Edit, replacement.Object);
            });

            edit.Protected().Verify("Dispose", Times.Once(), true);
            Assert.That(await service.GetOrOpenConnection(info.OwnerUri, ConnectionType.Edit), Is.SameAs(replacement.Object));
            replacement.Protected().Verify("Dispose", Times.Never(), ItExpr.IsAny<bool>());
        }

        [Test]
        public async Task QueryCleanupDoesNotWaitForOpeningEditConnection([Values] bool cancelled, [Values] bool stale)
        {
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var edit = new Mock<DbConnection>();
            edit.SetupGet(c => c.State).Returns(() => opened.Task.IsCompleted ? ConnectionState.Open : ConnectionState.Closed);
            edit.SetupGet(c => c.Database).Returns(stale ? info.ConnectionDetails.DatabaseName : NewDatabase);
            edit.Setup(c => c.OpenAsync(It.IsAny<CancellationToken>())).Returns(opened.Task);
            info.AddConnection(ConnectionType.Edit, edit.Object);
            var opening = service.GetOrOpenConnection(info.OwnerUri, ConnectionType.Edit);
            try
            {
                edit.Verify(c => c.OpenAsync(It.IsAny<CancellationToken>()), Times.Once);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var primary = await service.GetOrOpenConnection(info.OwnerUri, ConnectionType.Default, false, timeout.Token);
                Assert.That(primary, Is.SameAs(defaultConnection.Object));
                await service.UpdateDatabaseContextAfterQueryAsync(info, NewDatabase, new CancellationToken(cancelled))
                    .WaitAsync(TimeSpan.FromSeconds(5));
                edit.Protected().Verify("Dispose", Times.Never(), ItExpr.IsAny<bool>());
                Assert.That(info.ConnectionDetails.DatabaseName, Is.EqualTo(NewDatabase));
                Assert.That(notification.Connection.DatabaseName, Is.EqualTo(NewDatabase));
                Assert.That(await service.GetOrOpenConnection(info.OwnerUri, ConnectionType.Default, false, timeout.Token),
                    Is.SameAs(defaultConnection.Object));
            }
            finally
            {
                opened.SetResult();
            }

            if (stale)
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => opening.WaitAsync(TimeSpan.FromSeconds(5)));
                edit.Protected().Verify("Dispose", Times.Once(), true);
            }
            else
            {
                Assert.That(await opening.WaitAsync(TimeSpan.FromSeconds(5)), Is.SameAs(edit.Object));
            }
            Assert.That(await info.SecondaryConnectionGate.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
            info.SecondaryConnectionGate.Release();
            Assert.That(info.HasConnectionType(ConnectionType.Edit), Is.EqualTo(!stale));
            serviceHost.Verify(host => host.SendEvent(ConnectionChangedNotification.Type, It.IsAny<ConnectionChangedParams>()), Times.Once);
        }

        [Test]
        public async Task DeferredCleanupIgnoresReplacedOwner()
        {
            var replacement = new ConnectionInfo(factory.Object, info.OwnerUri, TestObjects.GetTestConnectionDetails());
            await info.EnterDatabaseContextAsync(CancellationToken.None);
            try
            {
                await service.UpdateDatabaseContextAfterQueryAsync(info, NewDatabase, new CancellationToken(true))
                    .WaitAsync(TimeSpan.FromSeconds(5));
                service.OwnerToConnectionMap[info.OwnerUri] = replacement;
            }
            finally
            {
                info.ExitDatabaseContext();
            }

            Assert.That(await info.SecondaryConnectionGate.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
            info.SecondaryConnectionGate.Release();
            Assert.That(notification, Is.Null);
            Assert.That(replacement.ConnectionDetails.DatabaseName, Is.Not.EqualTo(NewDatabase));
        }

        [Test]
        public async Task CancelledQueryReconcilesUseWithoutMetadataIo([Values] bool cancelBeforeCleanup)
        {
            using var cts = new CancellationTokenSource();
            var edit = new Mock<DbConnection>();
            edit.SetupGet(c => c.State).Returns(ConnectionState.Open);
            edit.SetupGet(c => c.Database).Returns(info.ConnectionDetails.DatabaseName);
            edit.Setup(c => c.ChangeDatabaseAsync(NewDatabase, cts.Token)).Returns(() =>
            {
                cts.Cancel();
                return Task.FromCanceled(cts.Token);
            });
            info.AddConnection(ConnectionType.Edit, edit.Object);
            if (cancelBeforeCleanup)
            {
                cts.Cancel();
            }

            await service.UpdateDatabaseContextAfterQueryAsync(info, NewDatabase, cts.Token);

            edit.Verify(c => c.ChangeDatabaseAsync(NewDatabase, cts.Token), cancelBeforeCleanup ? Times.Never() : Times.Once());
            Assert.That(info.HasConnectionType(ConnectionType.Edit), Is.False);
            Assert.That(info.ConnectionDetails.DatabaseName, Is.EqualTo(NewDatabase));
            Assert.That(notification.Connection.DatabaseName, Is.EqualTo(NewDatabase));
            serviceHost.Verify(host => host.SendEvent(ConnectionChangedNotification.Type, It.IsAny<ConnectionChangedParams>()), Times.Once);
            factory.VerifyNoOtherCalls();
        }

        [Test]
        public async Task FailedSecondarySwitchKeepsDefaultDatabaseAndEvictsStaleConnection()
        {
            var edit = new Mock<DbConnection>();
            edit.SetupGet(c => c.State).Returns(ConnectionState.Open);
            edit.SetupGet(c => c.Database).Returns(info.ConnectionDetails.DatabaseName);
            edit.Setup(c => c.ChangeDatabaseAsync(NewDatabase, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("Switch failed"));
            info.AddConnection(ConnectionType.Edit, edit.Object);

            Assert.That(await service.ChangeConnectionDatabaseContextAsync(info.OwnerUri, NewDatabase), Is.False);
            Assert.That(info.ConnectionDetails.DatabaseName, Is.EqualTo(NewDatabase));
            Assert.That(notification.Connection.DatabaseName, Is.EqualTo(NewDatabase));
            Assert.That(notification.OwnerUri, Is.EqualTo(info.OwnerUri));
            serviceHost.Verify(host => host.SendEvent(ConnectionChangedNotification.Type, It.IsAny<ConnectionChangedParams>()), Times.Once);
            Assert.That(info.HasConnectionType(ConnectionType.Edit), Is.False);
            edit.Protected().Verify("Dispose", Times.Once(), true);
            Assert.That(info.TryGetConnection(ConnectionType.Default, out var primary), Is.True);
            Assert.That(primary, Is.SameAs(defaultConnection.Object));
        }

        [Test]
        public async Task EditConnectionWaitsForDatabaseSwitchBeforeOpening()
        {
            var switching = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            defaultConnection.SetupGet(c => c.Database).Returns(info.ConnectionDetails.DatabaseName);
            defaultConnection.Setup(c => c.ChangeDatabaseAsync(NewDatabase, It.IsAny<CancellationToken>()))
                .Returns(switching.Task);
            using var result = CreateDatabaseContextResult();
            var metadata = CreateMetadataConnection();
            SetupAsyncReader(metadata, result);
            factory.Setup(f => f.CreateSqlConnection(It.IsAny<string>(), It.IsAny<string>(), null)).Returns(metadata.Object);
            var edit = CreateMetadataConnection();
            string database = null;
            edit.SetupGet(c => c.Database).Returns(() => database);
            factory.Setup(f => f.CreateSqlConnection(It.IsAny<string>(), It.IsAny<string>(), It.IsNotNull<SqlRetryLogicBaseProvider>()))
                .Callback<string, string, SqlRetryLogicBaseProvider>((cs, _, _) => database = new SqlConnectionStringBuilder(cs).InitialCatalog)
                .Returns(edit.Object);

            Task<bool> change = service.ChangeConnectionDatabaseContextAsync(info.OwnerUri, NewDatabase);
            Task<DbConnection> opening = service.GetOrOpenConnection(info.OwnerUri, ConnectionType.Edit);
            try
            {
                Assert.That(opening.IsCompleted, Is.False);
                Assert.That(info.HasConnectionType(ConnectionType.Edit), Is.False);
                using var cts = new CancellationTokenSource();
                Task<DbConnection> cancelled = service.GetOrOpenConnection(info.OwnerUri, ConnectionType.Edit, true, cts.Token);
                Task<DbConnection> primary = service.GetOrOpenConnection(info.OwnerUri, ConnectionType.Default, false, cts.Token);
                Assert.That(primary.IsCompleted, Is.False);
                cts.Cancel();
                Assert.CatchAsync<OperationCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.CatchAsync<OperationCanceledException>(() => primary.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            finally
            {
                switching.SetResult(true);
            }

            Assert.That(await change.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That((await opening.WaitAsync(TimeSpan.FromSeconds(5))).Database, Is.EqualTo(NewDatabase));
            edit.Verify(c => c.OpenAsync(It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task ChangeConnectionDatabaseContextAsyncAwaitsTokenFetcherAndOpensAsync()
        {
            var metadataConnection = CreateMetadataConnection();
            using var result = CreateDatabaseContextResult();
            SetupAsyncReader(metadataConnection, result);
            info.InitialServerInfo = new ServerInfo { MachineName = "machine", CpuCount = 4 };
            info.ConnectionDetails.AuthenticationType = "AzureMFA";
            info.ConnectionDetails.AzureAccountToken = "old-token";
            info.AzureResourceUri = "https://database.windows.net/";

            var tokenTcs = new TaskCompletionSource<(string, DateTimeOffset)>(TaskCreationOptions.RunContinuationsAsynchronously);
            info.AzureTokenFetcher = _ => tokenTcs.Task;
            factory.Setup(connectionFactory => connectionFactory.CreateSqlConnection(It.IsAny<string>(), "async-fresh-token", null))
                .Returns(metadataConnection.Object);

            Task<bool> changeTask = service.ChangeConnectionDatabaseContextAsync(info.OwnerUri, NewDatabase);

            // Must yield while awaiting the token fetcher rather than blocking synchronously
            Assert.That(changeTask.IsCompleted, Is.False);

            tokenTcs.SetResult(("async-fresh-token", DateTimeOffset.UtcNow.AddHours(1)));
            bool changed = await changeTask;

            Assert.That(changed, Is.True);
            Assert.That(notification.ServerInfo.DatabaseServiceTier, Is.EqualTo("Premium"));
            Assert.That(notification.ServerInfo.CpuCount, Is.EqualTo(4));
            serviceMock.Verify(value => value.ReadServerInfo(It.IsAny<DbConnection>()), Times.Never());
            metadataConnection.Verify(connection => connection.OpenAsync(It.IsAny<System.Threading.CancellationToken>()), Times.Once());
            metadataConnection.Verify(connection => connection.Open(), Times.Never());
        }

        [TestCase(null)]
        [TestCase("stale")]
        public async Task ListDatabasesAsyncUsesFreshTokenOnClonedDetails(string originalToken)
        {
            info.ConnectionDetails.AzureAccountToken = originalToken;
            info.ConnectionDetails.AuthenticationType = "AzureMFA";
            info.AzureResourceUri = "https://database.windows.net/";
            var fetch = new TaskCompletionSource<(string, DateTimeOffset)>(TaskCreationOptions.RunContinuationsAsynchronously);
            info.AzureTokenFetcher = resource =>
            {
                Assert.That(resource, Is.EqualTo(info.AzureResourceUri));
                return fetch.Task;
            };
            using var result = new DataTable();
            result.Columns.Add("name");
            result.Rows.Add("master");
            var listingConnection = CreateMetadataConnection();
            SetupAsyncReader(listingConnection, result);
            factory.Setup(f => f.CreateSqlConnection(It.IsAny<string>(), "fresh", null)).Returns(listingConnection.Object);

            var listing = service.ListDatabasesAsync(new ListDatabasesParams { OwnerUri = info.OwnerUri });
            Assert.That(listing.IsCompleted, Is.False);
            fetch.SetResult(("fresh", DateTimeOffset.UtcNow.AddHours(1)));

            Assert.That((await listing).DatabaseNames, Is.EqualTo(new[] { "master" }));
            Assert.That(info.ConnectionDetails.AzureAccountToken, Is.EqualTo(originalToken));
        }

        private static DataTable CreateDatabaseContextResult()
        {
            var result = new DataTable();
            for (int i = 0; i < 9; i++)
            {
                result.Columns.Add("Column" + i, typeof(object));
            }
            result.Rows.Add(5, "16.0.1000.0", "RTM", "SQL Azure", "machine", "server", 1, "Premium", "P2");
            return result;
        }

        private static void SetupAsyncReader(Mock<DbConnection> connection, DataTable result)
        {
            var command = new Mock<DbCommand>();
            command.Protected().Setup<Task<DbDataReader>>("ExecuteDbDataReaderAsync",
                ItExpr.IsAny<CommandBehavior>(), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(result.CreateDataReader());
            connection.Protected().Setup<DbCommand>("CreateDbCommand").Returns(command.Object);
        }

        private static Mock<DbConnection> CreateMetadataConnection()
        {
            var connection = new Mock<DbConnection>();
            ConnectionState state = ConnectionState.Closed;
            connection.SetupGet(value => value.State).Returns(() => state);
            connection.Setup(value => value.Open()).Callback(() => state = ConnectionState.Open);
            connection.Setup(value => value.OpenAsync(It.IsAny<System.Threading.CancellationToken>()))
                .Callback(() => state = ConnectionState.Open)
                .Returns(Task.CompletedTask);
            return connection;
        }
    }
}
