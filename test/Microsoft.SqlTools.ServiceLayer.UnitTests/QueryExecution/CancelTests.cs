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
using Microsoft.SqlTools.ServiceLayer.Connection;
using Microsoft.SqlTools.ServiceLayer.Metadata;
using Microsoft.SqlTools.ServiceLayer.Metadata.Contracts;
using Microsoft.SqlTools.ServiceLayer.QueryExecution;
using Microsoft.SqlTools.ServiceLayer.QueryExecution.Contracts;
using Microsoft.SqlTools.ServiceLayer.QueryExecution.Contracts.ExecuteRequests;
using Microsoft.SqlTools.ServiceLayer.SqlContext;
using Microsoft.SqlTools.ServiceLayer.Test.Common;
using Microsoft.SqlTools.ServiceLayer.Test.Common.RequestContextMocking;
using Microsoft.SqlTools.ServiceLayer.UnitTests.Utility;
using Microsoft.SqlTools.LanguageService.Workspace;
using Moq;
using Moq.Protected;
using NUnit.Framework;

namespace Microsoft.SqlTools.ServiceLayer.UnitTests.QueryExecution
{
    public class CancelTests
    {
        [Test]
        public async Task CopyCancellationSendsOneTerminalResponse()
        {
            var workspace = Common.GetPrimedWorkspaceService(Constants.StandardQuery);
            using var service = Common.GetPrimedExecutionService(Common.StandardTestDataSet, true, false, false, workspace, out var storage);
            var execute = new ExecuteDocumentSelectionParams { QuerySelection = Common.WholeDocument, OwnerUri = Constants.OwnerUri };
            await service.HandleExecuteRequest(execute, RequestContextMocks.Create<ExecuteRequestResult>(null).Object);
            await service.WorkTask;
            var query = service.ActiveQueries[Constants.OwnerUri];
            await query.ExecutionTask;
            var selection = new[] { new TableSelectionRange { FromRow = 0, ToRow = 1, FromColumn = 0, ToColumn = 0 } };

            // CopyTextBuilder reads subsets through the singleton.
            QueryExecutionService.Instance.ActiveQueries[Constants.OwnerUri] = query;
            try
            {
                var files = MemoryFileSystem.GetFileStreamFactory(storage);
                Mock.Get(service.BufferFileStreamFactory).Setup(f => f.GetReader(It.IsAny<string>()))
                    .Callback(() => service.HandleCopy2CancelEvent(new Copy2CancelEventParams(), null))
                    .Returns<string>(files.GetReader);
                var copyResponse = new EventFlowValidator<CopyResults2RequestResult>()
                    .AddSimpleErrorValidation((_, code) => Assert.That(code, Is.EqualTo(-32800))).Complete();
                await service.HandleCopyResults2Request(new CopyResults2RequestParams
                {
                    OwnerUri = Constants.OwnerUri,
                    Selections = selection,
                    CopyType = CopyType.Text
                }, copyResponse.Object);
                copyResponse.Validate();
            }
            finally
            {
                QueryExecutionService.Instance.ActiveQueries.TryRemove(Constants.OwnerUri, out _);
            }
        }

        [Test]
        public async Task CancelInProgressQueryTest()
        {
            // If:
            // ... I request a query (doesn't matter what kind) and execute it
            var workspaceService = Common.GetPrimedWorkspaceService(Constants.StandardQuery);
            var queryService = Common.GetPrimedExecutionService(null, true, false, false, workspaceService);
            var executeParams = new ExecuteDocumentSelectionParams { QuerySelection = Common.WholeDocument, OwnerUri = Constants.OwnerUri };
            var executeRequest = RequestContextMocks.Create<ExecuteRequestResult>(null);

            await queryService.HandleExecuteRequest(executeParams, executeRequest.Object);
            await queryService.WorkTask;
            await queryService.ActiveQueries[Constants.OwnerUri].ExecutionTask;
            queryService.ActiveQueries[Constants.OwnerUri].HasExecuted = false;    // Fake that it hasn't completed execution

            // ... And then I request to cancel the query
            var cancelParams = new QueryCancelParams {OwnerUri = Constants.OwnerUri};
            var cancelRequest = new EventFlowValidator<QueryCancelResult>()
                .AddResultValidation(r =>
                {
                    Assert.Null(r.Messages);
                }).Complete();
            await queryService.HandleCancelRequest(cancelParams, cancelRequest.Object);

            // Then:
            // ... The query should not have been disposed but should have been cancelled
            Assert.AreEqual(1, queryService.ActiveQueries.Count);
            Assert.AreEqual(true, queryService.ActiveQueries[Constants.OwnerUri].HasCancelled);
            cancelRequest.Validate();
        }

        [Test]
        public async Task CancelExecutedQueryTest()
        {
            // If:
            // ... I request a query (doesn't matter what kind) and wait for execution
            var workspaceService = Common.GetPrimedWorkspaceService(Constants.StandardQuery);
            var queryService = Common.GetPrimedExecutionService(null, true, false, false, workspaceService);
            var executeParams = new ExecuteDocumentSelectionParams {QuerySelection = Common.WholeDocument, OwnerUri = Constants.OwnerUri};
            var executeRequest = RequestContextMocks.Create<ExecuteRequestResult>(null);

            await queryService.HandleExecuteRequest(executeParams, executeRequest.Object);
            await queryService.WorkTask;
            await queryService.ActiveQueries[Constants.OwnerUri].ExecutionTask;

            // ... And then I request to cancel the query
            var cancelParams = new QueryCancelParams {OwnerUri = Constants.OwnerUri};
            var cancelRequest = new EventFlowValidator<QueryCancelResult>()
                .AddResultValidation(r =>
                {
                    Assert.False(string.IsNullOrWhiteSpace(r.Messages));
                }).Complete();

            await queryService.HandleCancelRequest(cancelParams, cancelRequest.Object);

            // Then:
            // ... The query should not have been disposed and cancel should not have excecuted
            Assert.That(queryService.ActiveQueries, Is.Not.Empty);
            Assert.AreEqual(false, queryService.ActiveQueries[Constants.OwnerUri].HasCancelled);
            cancelRequest.Validate();
        }

        [Test]
        public async Task CancelNonExistantTest()
        {
            // If:
            // ... I request to cancel a query that doesn't exist
            var workspaceService = new Mock<WorkspaceService<SqlToolsSettings>>();
            var queryService = Common.GetPrimedExecutionService(null, false, false, false, workspaceService.Object);

            var cancelParams = new QueryCancelParams { OwnerUri = "Doesn't Exist" };
            var cancelRequest = new EventFlowValidator<QueryCancelResult>()
                .AddResultValidation(r =>
                {
                    Assert.False(string.IsNullOrWhiteSpace(r.Messages));
                }).Complete();
            await queryService.HandleCancelRequest(cancelParams, cancelRequest.Object);
            cancelRequest.Validate();
        }

        [Test]
        public async Task CancelQueryBeforeExecutionStartedTest()
        {
            // Setup query settings
            QueryExecutionSettings querySettings = new QueryExecutionSettings
            {
                ExecutionPlanOptions = new ExecutionPlanOptions
                {
                    IncludeActualExecutionPlanXml = false,
                    IncludeEstimatedExecutionPlanXml = true
                }
            };

            // Create query with a failure callback function
            ConnectionInfo ci = Common.CreateTestConnectionInfo(null, false, false);
            ConnectionService.Instance.OwnerToConnectionMap[ci.OwnerUri] = ci;
            Query query = new Query(Constants.StandardQuery, ci, querySettings, MemoryFileSystem.GetFileStreamFactory());

            string errorMessage = null;
            Query.QueryAsyncErrorEventHandler failureCallback = (q, e) => {
                errorMessage = "Error Occured";
                return Task.CompletedTask;
            };
            query.QueryFailed += failureCallback;

            query.Cancel();
            query.Execute();
            await query.ExecutionTask;

            // Validate that query has not been executed but cancelled and query failed called function was called
            Assert.AreEqual(true, query.HasCancelled);
            Assert.AreEqual(false, query.HasExecuted);
            Assert.AreEqual("Error Occured", errorMessage);
        }

        [Test]
        public async Task CancelQueryWhileOpeningDefaultConnection()
        {
            using var service = Common.GetPrimedExecutionService(null, true, false, false,
                Common.GetPrimedWorkspaceService(Constants.StandardQuery));
            var info = ConnectionService.Instance.OwnerToConnectionMap[Constants.OwnerUri];
            var opening = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callbackStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            var connection = new Mock<DbConnection>();
            connection.Setup(c => c.OpenAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken token) =>
            {
                var pending = Task.Delay(TimeSpan.FromSeconds(10), token);
                using var registration = token.Register(() =>
                {
                    callbackStarted.SetResult(true);
                    release.Wait(TimeSpan.FromSeconds(10));
                });
                opening.SetResult(token);
                await pending;
            });
            info.ConnectionTypeToConnectionMap[ConnectionType.Default] = connection.Object;
            var request = new ExecuteDocumentSelectionParams { OwnerUri = info.OwnerUri, QuerySelection = Common.WholeDocument };
            var context = RequestContextMocks.Create<ExecuteRequestResult>(null);
            service.QuerySessionSettingsApplied[info.OwnerUri] = true;
            await service.HandleExecuteRequest(request, context.Object);
            await service.WorkTask;
            var query = service.ActiveQueries[info.OwnerUri];
            var token = await opening.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                var cancel = Task.Run(query.Cancel);
                await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await cancel.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.That(query.ExecutionTask.IsCompleted, Is.False);

                string error = null;
                Task RecordError(string message)
                {
                    error = message;
                    return Task.CompletedTask;
                }
                await service.InterServiceExecuteQuery(request, info, context.Object, null, RecordError, null, null);
                Assert.That(error, Is.EqualTo(SR.QueryServiceQueryInProgress));
                error = null;
                await service.InterServiceDisposeQuery(info.OwnerUri, () => Task.CompletedTask, RecordError);
                Assert.That(error, Is.EqualTo(SR.QueryServiceQueryInProgress));
                Assert.That(service.ActiveQueries[info.OwnerUri], Is.SameAs(query));
            }
            finally
            {
                release.Set();
            }
            await query.ExecutionTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.That(token.IsCancellationRequested, Is.True);
            Assert.That(query.HasExecuted, Is.False);
            connection.Protected().Verify("CreateDbCommand", Times.Never());
        }

        [Test]
        public void CancellationDuringCommandCreationDoesNotStartExecution()
        {
            using var cts = new CancellationTokenSource();
            var connection = new Mock<DbConnection>();
            connection.SetupGet(c => c.State).Returns(ConnectionState.Open);
            var command = new Mock<DbCommand>();
            connection.Protected().Setup<DbCommand>("CreateDbCommand")
                .Callback(() => cts.Cancel()).Returns(command.Object);
            var batch = new Batch(Constants.StandardQuery, Common.SubsectionDocument, Common.Ordinal, MemoryFileSystem.GetFileStreamFactory());

            Assert.ThrowsAsync<OperationCanceledException>(() => batch.Execute(connection.Object, cts.Token));
            command.Protected().Verify("ExecuteDbDataReaderAsync", Times.Never(),
                ItExpr.IsAny<CommandBehavior>(), ItExpr.IsAny<CancellationToken>());
        }

        [Test]
        public void ProviderExceptionAfterBatchCancellationIsNotABatchError()
        {
            using var cts = new CancellationTokenSource();
            var connection = new Mock<DbConnection>();
            connection.SetupGet(c => c.State).Returns(ConnectionState.Open);
            var command = new Mock<DbCommand>();
            connection.Protected().Setup<DbCommand>("CreateDbCommand").Returns(command.Object);
            command.Protected().Setup<Task<DbDataReader>>("ExecuteDbDataReaderAsync",
                ItExpr.IsAny<CommandBehavior>(), ItExpr.IsAny<CancellationToken>())
                .Callback(() => cts.Cancel())
                .ThrowsAsync(new TestDbException());
            var batch = new Batch(Constants.StandardQuery, Common.SubsectionDocument, Common.Ordinal, MemoryFileSystem.GetFileStreamFactory());

            Assert.ThrowsAsync<OperationCanceledException>(() => batch.Execute(connection.Object, cts.Token));
            Assert.That(batch.HasError, Is.False);
        }

        [Test]
        public async Task BatchCancelDoesNotBlockCallerWhenDbCommandCancelHangs()
        {
            using var releaseCancel = new ManualResetEventSlim(false);
            var executionStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var connection = new BlockingCancelDbConnection(executionStarted, releaseCancel);
            var batch = new Batch(Constants.StandardQuery, Common.SubsectionDocument, Common.Ordinal, MemoryFileSystem.GetFileStreamFactory());
            using var cts = new CancellationTokenSource();

            try
            {
                Task executeTask = batch.Execute(connection, cts.Token);
                await executionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var sw = System.Diagnostics.Stopwatch.StartNew();
                cts.Cancel();
                sw.Stop();

                Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)), "Cancelling a batch must not block synchronously on DbCommand.Cancel().");
                Assert.That(executeTask.IsCompleted, Is.False);
                releaseCancel.Set();
                Assert.ThrowsAsync<TaskCanceledException>(async () => await executeTask);
                Assert.That(batch.HasError, Is.False);
            }
            finally
            {
                releaseCancel.Set();
            }
        }

        /// <summary>
        /// Closing a SqlDataReader reads all remaining rows, unless the command was cancelled first.
        /// </summary>
        /// <param name="noticedBeforeCancelStarts">
        /// True: the batch notices the cancellation before its own token registration has run.
        /// False: the registration has run, but the provider is slow to cancel.
        /// </param>
        [TestCase(true)]
        [TestCase(false)]
        public void BatchCancelsCommandBeforeClosingReader(bool noticedBeforeCancelStarts)
        {
            using var cts = new CancellationTokenSource();
            using var readerClosed = new ManualResetEventSlim(false);
            Task cancelTask = Task.CompletedTask;
            bool commandCancelled = false;
            bool? cancelledBeforeClose = null;

            var reader = new Mock<DbDataReader>();
            reader.SetupGet(r => r.HasRows).Returns(false);
            reader.SetupGet(r => r.FieldCount).Returns(() =>
            {
                cancelTask = Task.Run(cts.Cancel);
                if (noticedBeforeCancelStarts)
                {
                    SpinWait.SpinUntil(() => cts.IsCancellationRequested, TimeSpan.FromSeconds(5));
                }
                else
                {
                    cancelTask.Wait(TimeSpan.FromSeconds(5));
                }
                return 0;
            });
            reader.Setup(r => r.NextResultAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
            reader.Protected().Setup("Dispose", ItExpr.IsAny<bool>()).Callback(() =>
            {
                cancelledBeforeClose ??= Volatile.Read(ref commandCancelled);
                readerClosed.Set();
            });

            var command = new Mock<DbCommand>();
            command.Setup(c => c.Cancel()).Callback(() => Volatile.Write(ref commandCancelled, true));
            command.Protected().Setup<Task<DbDataReader>>("ExecuteDbDataReaderAsync",
                ItExpr.IsAny<CommandBehavior>(), ItExpr.IsAny<CancellationToken>())
                .Callback((CommandBehavior _, CancellationToken commandToken) =>
                {
                    if (noticedBeforeCancelStarts)
                    {
                        // The last registration runs first, so this holds up the one of the batch
                        cts.Token.Register(() => readerClosed.Wait(TimeSpan.FromSeconds(5)));
                    }
                    else
                    {
                        commandToken.Register(() => Thread.Sleep(200));
                    }
                })
                .ReturnsAsync(reader.Object);

            var connection = new Mock<DbConnection>();
            connection.SetupGet(c => c.State).Returns(ConnectionState.Open);
            connection.Protected().Setup<DbCommand>("CreateDbCommand").Returns(command.Object);
            var batch = new Batch(Constants.StandardQuery, Common.SubsectionDocument, Common.Ordinal, MemoryFileSystem.GetFileStreamFactory());

            Assert.CatchAsync<OperationCanceledException>(() => batch.Execute(connection.Object, cts.Token));
            Assert.That(cancelTask.Wait(TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(cancelledBeforeClose, Is.True, "The server must be told to stop before the reader is closed.");
            Assert.That(batch.HasError, Is.False);
        }

        [Test]
        public void ResultSetReadCancelledBeforeReadingDoesNotThrowNullReference()
        {
            var resultSet = new ResultSet(0, 0, MemoryFileSystem.GetFileStreamFactory());
            var readerMock = new Mock<DbDataReader>();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Assert.ThrowsAsync<OperationCanceledException>(() => resultSet.ReadResultToEnd(readerMock.Object, cts.Token));
        }

        [Test]
        public async Task HandleGetServerContextualizationRequestSendsErrorWhenDisconnected()
        {
            var errorSent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var requestContext = new Mock<Microsoft.SqlTools.Hosting.Protocol.RequestContext<GetServerContextualizationResult>>();
            requestContext
                .Setup(rc => rc.SendError(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>()))
                .Callback<string, int, string>((msg, _, __) => errorSent.TrySetResult(msg))
                .Returns(Task.CompletedTask);

            await MetadataService.HandleGetServerContextualizationRequest(
                new GetServerContextualizationParams { OwnerUri = "disconnected://uri", DatabaseName = "master" },
                requestContext.Object);

            string errorMessage = await errorSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(errorMessage, Is.Not.Empty);
        }

        private sealed class BlockingCancelDbConnection : DbConnection
        {
            private readonly TaskCompletionSource<bool> executionStarted;
            private readonly ManualResetEventSlim releaseCancel;

            public BlockingCancelDbConnection(TaskCompletionSource<bool> executionStarted, ManualResetEventSlim releaseCancel)
            {
                this.executionStarted = executionStarted;
                this.releaseCancel = releaseCancel;
            }

            public override string ConnectionString { get; set; }
            public override string Database => "master";
            public override string DataSource => "localhost";
            public override string ServerVersion => "16.0";
            public override ConnectionState State => ConnectionState.Open;
            public override void ChangeDatabase(string databaseName) { }
            public override void Close() { }
            public override void Open() { }
            protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
            protected override DbCommand CreateDbCommand() => new BlockingCancelDbCommand(this, executionStarted, releaseCancel);
        }

        private sealed class BlockingCancelDbCommand : DbCommand
        {
            private readonly TaskCompletionSource<bool> executionStarted;
            private readonly ManualResetEventSlim releaseCancel;

            public BlockingCancelDbCommand(DbConnection connection, TaskCompletionSource<bool> executionStarted, ManualResetEventSlim releaseCancel)
            {
                DbConnection = connection;
                this.executionStarted = executionStarted;
                this.releaseCancel = releaseCancel;
            }

            public override string CommandText { get; set; }
            public override int CommandTimeout { get; set; }
            public override CommandType CommandType { get; set; }
            public override bool DesignTimeVisible { get; set; }
            public override UpdateRowSource UpdatedRowSource { get; set; }
            protected override DbConnection DbConnection { get; set; }
            protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();
            protected override DbTransaction DbTransaction { get; set; }
            public override void Cancel() => releaseCancel.Wait(TimeSpan.FromSeconds(10));
            public override int ExecuteNonQuery() => throw new NotSupportedException();
            public override object ExecuteScalar() => throw new NotSupportedException();
            public override void Prepare() { }
            protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();

            protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
            {
                // Mirror Microsoft.Data.SqlClient's synchronous token registration of Cancel().
                using var providerCancelRegistration = cancellationToken.Register(Cancel);
                executionStarted.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return null;
            }
        }
    }
}
