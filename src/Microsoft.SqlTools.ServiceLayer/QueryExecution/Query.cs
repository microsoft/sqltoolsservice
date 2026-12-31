// 
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlTools.ServiceLayer.BatchParser;
using Microsoft.SqlTools.ServiceLayer.BatchParser.ExecutionEngineCode;
using Microsoft.SqlTools.ServiceLayer.Connection;
using Microsoft.SqlTools.ServiceLayer.Connection.ReliableConnection;
using Microsoft.SqlTools.ServiceLayer.QueryExecution.Contracts;
using Microsoft.SqlTools.ServiceLayer.QueryExecution.Contracts.ExecuteRequests;
using Microsoft.SqlTools.ServiceLayer.QueryExecution.DataStorage;
using Microsoft.SqlTools.ServiceLayer.SqlContext;
using Microsoft.SqlTools.Utility;

namespace Microsoft.SqlTools.ServiceLayer.QueryExecution
{
    /// <summary>
    /// Internal representation of an active query
    /// </summary>
    public class Query : IDisposable
    {
        #region Constants

        /// <summary>
        /// "Error" code produced by SQL Server when the database context (name) for a connection changes.
        /// </summary>
        private const int DatabaseContextChangeErrorNumber = 5701;

        /// <summary>
        /// ON keyword
        /// </summary>
        private const string On = "ON";

        /// <summary>
        /// OFF keyword
        /// </summary>
        private const string Off = "OFF";

        /// <summary>
        /// showplan_xml statement
        /// </summary>
        private const string SetShowPlanXml = "SET SHOWPLAN_XML {0}";

        /// <summary>
        /// statistics xml statement
        /// </summary>
        private const string SetStatisticsXml = "SET STATISTICS XML {0}";

        #endregion

        #region Member Variables

        /// <summary>
        /// Cancellation token source, used for cancelling async db actions
        /// </summary>
        private readonly CancellationTokenSource cancellationSource;
        private Task cancellationTask;

        /// <summary>
        /// For IDisposable implementation, whether or not this object has been disposed
        /// </summary>
        private bool disposed;

        /// <summary>
        /// The connection info associated with the file editor owner URI, used to create a new
        /// connection upon execution of the query
        /// </summary>
        private readonly ConnectionInfo editorConnection;

        /// <summary>
        /// Whether or not the execute method has been called for this query
        /// </summary>
        private bool hasExecuteBeenCalled;

        /// <summary>
        /// Name of the new database if the database name was changed in the query
        /// </summary>
        private string newDatabaseName;

        /// <summary>
        /// On Error Action for the query in SQLCMD Mode- Ignore or Exit
        /// </summary>
        private OnErrorAction onErrorAction;

        /// <summary>
        /// Connection that is used for query to run 
        /// This is always initialized from editor connection but might be different in case of SQLCMD mode
        /// </summary>
        private DbConnection queryConnection;

        /// <summary>
        /// Cancelled but not user but by SQLCMD settings
        /// </summary>
        private bool CancelledBySqlCmd;

        #endregion

        /// <summary>
        /// Constructor for a query
        /// </summary>
        /// <param name="queryText">The text of the query to execute</param>
        /// <param name="connection">The information of the connection to use to execute the query</param>
        /// <param name="settings">Settings for how to execute the query, from the user</param>
        /// <param name="outputFactory">Factory for creating output files</param>
        /// <param name="sqlCmdMode">
        /// When specified, determines SQLCMD mode for this query instead of <see cref="QueryExecutionSettings.IsSqlCmdMode"/>
        /// </param>
        public Query(
            string queryText,
            ConnectionInfo connection,
            QueryExecutionSettings settings,
            IFileStreamFactory outputFactory,
            bool getFullColumnSchema = false,
            bool applyExecutionSettings = false,
            SelectionData executionSelection = null,
            SqlCmdMode? sqlCmdMode = null)
        {
            // Sanity check for input
            Validate.IsNotNull(nameof(queryText), queryText);
            Validate.IsNotNull(nameof(connection), connection);
            Validate.IsNotNull(nameof(settings), settings);
            Validate.IsNotNull(nameof(outputFactory), outputFactory);

            // Initialize the internal state
            QueryText = queryText;
            editorConnection = connection;
            cancellationSource = new CancellationTokenSource();

            // Process the query into batches 
            BatchParserWrapper parser = new BatchParserWrapper();
            ExecutionEngineConditions conditions = null;
            IsSqlCmdMode = ResolveSqlCmdMode(queryText, settings, sqlCmdMode);
            if (IsSqlCmdMode)
            {
                conditions = new ExecutionEngineConditions() { IsSqlCmd = true };
            }
            List<BatchDefinition> parserResult = parser.GetBatches(queryText, conditions);

            var batchSelection = parserResult
                .Select((batchDefinition, index) =>
                    new Batch(
                        batchDefinition.BatchText,
                        TranslateBatchSelectionToDocument(
                            new SelectionData(
                            batchDefinition.StartLine - 1,
                            batchDefinition.StartColumn - 1,
                            batchDefinition.EndLine - 1,
                            batchDefinition.EndColumn - 1),
                            executionSelection),
                        index, outputFactory,
                        batchDefinition.SqlCmdCommand,
                        batchDefinition.BatchExecutionCount,
                        getFullColumnSchema));

            Batches = batchSelection.ToArray();

            // Create our batch lists
            BeforeBatches = new List<Batch>();
            AfterBatches = new List<Batch>();

            if (applyExecutionSettings)
            {
                ApplyExecutionSettings(connection, settings, outputFactory);
            }

            this.Settings = settings;
        }

        /// <summary>
        /// Determines whether a query runs in SQLCMD mode. A requested <see cref="SqlCmdMode"/> takes precedence
        /// over the settings.
        /// </summary>
        internal static bool ResolveSqlCmdMode(
            string queryText,
            QueryExecutionSettings settings,
            SqlCmdMode? sqlCmdMode)
        {
            switch (sqlCmdMode)
            {
                case SqlCmdMode.On:
                    return true;
                case SqlCmdMode.Off:
                    return false;
                case SqlCmdMode.Auto:
                    return SqlCmdSyntaxDetector.ContainsSqlCmdSyntax(queryText);
                default:
                    return settings.IsSqlCmdMode;
            }
        }

        private static SelectionData TranslateBatchSelectionToDocument(
            SelectionData batchSelection,
            SelectionData executionSelection)
        {
            if (batchSelection == null || executionSelection == null)
            {
                return batchSelection;
            }

            return new SelectionData(
                batchSelection.StartLine + executionSelection.StartLine,
                batchSelection.StartColumn + (batchSelection.StartLine == 0 ? executionSelection.StartColumn : 0),
                batchSelection.EndLine + executionSelection.StartLine,
                batchSelection.EndColumn + (batchSelection.EndLine == 0 ? executionSelection.StartColumn : 0));
        }

        #region Events

        /// <summary>
        /// Delegate type for callback when a query completes or fails
        /// </summary>
        /// <param name="query">The query that completed</param>
        public delegate Task QueryAsyncEventHandler(Query query);

        /// <summary>
        /// Delegate type for callback when a query fails
        /// </summary>
        /// <param name="query">Query that raised the event</param>
        /// <param name="exception">Exception that caused the query to fail</param>
        public delegate Task QueryAsyncErrorEventHandler(Query query, Exception exception);

        /// <summary>
        /// Event to be called when a batch is completed.
        /// </summary>
        public event Batch.BatchAsyncEventHandler BatchCompleted;

        /// <summary>
        /// Event that will be called when a message has been emitted
        /// </summary>
        public event Batch.BatchAsyncMessageHandler BatchMessageSent;

        /// <summary>
        /// Event to be called when a batch starts execution.
        /// </summary>
        public event Batch.BatchAsyncEventHandler BatchStarted;

        /// <summary>
        /// Callback for when the query has completed successfully
        /// </summary>
        public event QueryAsyncEventHandler QueryCompleted;

        /// <summary>
        /// Callback for when the query has failed
        /// </summary>
        public event QueryAsyncErrorEventHandler QueryFailed;

        /// <summary>
        /// Event to be called when a resultset has completed.
        /// </summary>
        public event ResultSet.ResultSetAsyncEventHandler ResultSetCompleted;

        /// <summary>
        /// Event that will be called when the resultSet first becomes available. This is as soon as we start reading the results.
        /// </summary>
        public event ResultSet.ResultSetAsyncEventHandler ResultSetAvailable;

        /// <summary>
        /// Event that will be called when additional rows in the result set are available (rowCount available has increased)
        /// </summary>
        public event ResultSet.ResultSetAsyncEventHandler ResultSetUpdated;
        #endregion

        #region Properties

        /// <summary>
        /// The batches which should run before the user batches 
        /// </summary>
        private List<Batch> BeforeBatches { get; }

        /// <summary>
        /// The batches underneath this query
        /// </summary>
        internal Batch[] Batches { get; }

        /// <summary>
        /// Whether this query was parsed and is executed in SQLCMD mode
        /// </summary>
        public bool IsSqlCmdMode { get; }

        /// <summary>
        /// The batches which should run after the user batches 
        /// </summary>
        internal List<Batch> AfterBatches { get; }

        /// <summary>
        /// The summaries of the batches underneath this query
        /// </summary>
        public BatchSummary[] BatchSummaries
        {
            get
            {
                if (!HasExecuted && !HasCancelled && !HasErrored)
                {
                    throw new InvalidOperationException("Query has not been executed.");
                }
                return Batches.Select(b => b.Summary).ToArray();
            }
        }

        /// <summary>
        /// Storage for the async task for execution. Set as internal in order to await completion
        /// in unit tests.
        /// </summary>
        internal Task ExecutionTask { get; private set; }

        internal volatile bool IsBusy;

        internal async Task FinishExecutionAsync()
        {
            Task pending;
            lock (cancellationSource)
            {
                pending = cancellationTask;
                if (pending == null)
                {
                    IsBusy = false;
                    return;
                }
            }
            await pending;
            IsBusy = false;
        }

        /// <summary>
        /// Whether or not the query has completed executed, regardless of success or failure
        /// </summary>
        /// <remarks>
        /// Don't touch the setter unless you're doing unit tests!
        /// </remarks>
        public bool HasExecuted
        {
            get { return Batches.Length == 0 ? hasExecuteBeenCalled : Batches.All(b => b.HasExecuted); }
            internal set
            {
                hasExecuteBeenCalled = value;
                foreach (var batch in Batches)
                {
                    batch.HasExecuted = value;
                }
            }
        }

        /// <summary>
        /// if the query has been cancelled (before execution started)
        /// </summary>
        public bool HasCancelled { get; private set; }

        /// <summary>
        /// Token cancelled by <see cref="Cancel"/>, for work done before batch execution starts.
        /// </summary>
        internal CancellationToken CancellationToken => cancellationSource.Token;

        /// <summary>
        /// if the query has errored out (before batch execution started)
        /// </summary>
        public bool HasErrored { get; private set; }

        /// <summary>
        /// Marks a query that was accepted but could not be started as errored, so it is reported
        /// and cleaned up like any other failed query instead of lingering as "in progress".
        /// </summary>
        internal void MarkErroredBeforeExecution()
        {
            HasErrored = true;
        }

        /// <summary>
        /// The Process ID of the query when connected.
        /// </summary>
        public string ServerConnectionId { get; private set; }

        /// <summary>
        /// Records the server session id of the query connection. It can change when the connection
        /// reconnects, so it is refreshed each time the connection is used.
        /// </summary>
        internal void UpdateServerConnectionId(ReliableSqlConnection sqlConn)
        {
            if (sqlConn.GetUnderlyingConnection() is SqlConnection connection && connection.ServerProcessId != 0)
            {
                ServerConnectionId = connection.ServerProcessId.ToString();
            }
            else
            {
                // An inactive connection no longer owns the previously reported session.
                ServerConnectionId = null;
            }
        }

        /// <summary>
        /// The text of the query to execute
        /// </summary>
        public string QueryText { get; }

        /// <summary>
        /// Query execution settings
        /// </summary>
        public QueryExecutionSettings Settings { get; private set; }

        #endregion

        #region Public Methods

        /// <summary>
        /// Cancels the query by issuing the cancellation token
        /// </summary>
        public void Cancel()
        {
            lock (cancellationSource)
            {
                if (!IsBusy && (HasExecuted || HasErrored))
                {
                    throw new InvalidOperationException(SR.QueryServiceCancelAlreadyCompleted);
                }
                HasCancelled = true;
                // Mark the token immediately without running blocking provider callbacks on the RPC thread.
                cancellationTask ??= cancellationSource.CancelAsync()
                    .ContinueWithOnFaulted(t => Logger.Warning($"Error cancelling query: {t.Exception}"));
            }
        }

        /// <summary>
        /// Launches the asynchronous process for executing the query
        /// </summary>
        public void Execute()
        {
            IsBusy = true;
            ExecutionTask = Task.Run(ExecuteInternal)
                .ContinueWithOnFaulted(t => Logger.Error($"Failed to report query completion: {t.Exception}"));
        }

        /// <summary>
        /// Retrieves a subset of the result sets
        /// </summary>
        /// <param name="batchIndex">The index for selecting the batch item</param>
        /// <param name="resultSetIndex">The index for selecting the result set</param>
        /// <param name="startRow">The starting row of the results</param>
        /// <param name="rowCount">How many rows to retrieve</param>
        /// <param name="cancellationToken">Cancellation token used to cancel subset retrieval.</param>
        /// <returns>A subset of results</returns>
        public Task<ResultSetSubset> GetSubset(
            int batchIndex,
            int resultSetIndex,
            long startRow,
            int rowCount,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            Logger.Start($"Starting GetSubset execution for batchIndex:'{batchIndex}', resultSetIndex:'{resultSetIndex}', startRow:'{startRow}', rowCount:'{rowCount}'");
            // Sanity check to make sure that the batch is within bounds
            if (batchIndex < 0 || batchIndex >= Batches.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(batchIndex), SR.QueryServiceSubsetBatchOutOfRange);
            }

            return Batches[batchIndex].GetSubset(resultSetIndex, startRow, rowCount, cancellationToken);
        }

        /// <summary>
        /// Retrieves the column names for a result set inside a batch.
        /// </summary>
        /// <param name="batchIndex">The index for selecting the batch item</param>
        /// <param name="resultSetIndex">The index for selecting the result set</param>
        /// <returns>The column names</returns>
        public List<string> GetColumnNames(int batchIndex, int resultSetIndex)
        {
            if (batchIndex < 0 || batchIndex >= Batches.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(batchIndex));
            }
            return Batches[batchIndex].ResultSets[resultSetIndex].Columns.Select(c => c.ColumnName).ToList();
        }

        /// <summary>
        /// Retrieves a subset of the result sets
        /// </summary>
        /// <param name="batchIndex">The index for selecting the batch item</param>
        /// <param name="resultSetIndex">The index for selecting the result set</param>
        /// <returns>The Execution Plan, if the result set has one</returns>
        public Task<Contracts.ExecutionPlan> GetExecutionPlan(int batchIndex, int resultSetIndex)
        {
            // Sanity check to make sure that the batch is within bounds
            if (batchIndex < 0 || batchIndex >= Batches.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(batchIndex), SR.QueryServiceSubsetBatchOutOfRange);
            }

            return Batches[batchIndex].GetExecutionPlan(resultSetIndex);
        }

        /// <summary>
        /// Saves the requested results to a file format of the user's choice
        /// </summary>
        /// <param name="saveParams">Parameters for the save as request</param>
        /// <param name="fileFactory">
        /// Factory for creating the reader/writer pair for the requested output format
        /// </param>
        /// <param name="successHandler">Delegate to call when the request completes successfully</param>
        /// <param name="failureHandler">Delegate to call if the request fails</param>
        public void SaveAs(SaveResultsRequestParams saveParams, IFileStreamFactory fileFactory,
            ResultSet.SaveAsAsyncEventHandler successHandler, ResultSet.SaveAsFailureAsyncEventHandler failureHandler)
        {
            // Sanity check to make sure that the batch is within bounds
            if (saveParams.BatchIndex < 0 || saveParams.BatchIndex >= Batches.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(saveParams.BatchIndex), SR.QueryServiceSubsetBatchOutOfRange);
            }

            Batches[saveParams.BatchIndex].SaveAs(saveParams, fileFactory, successHandler, failureHandler);
        }

        /// <summary>
        /// Changes the OwnerURI for the editor connection.
        /// </summary>
        public String ConnectionOwnerURI
        {
            get
            {
                return this.editorConnection.OwnerUri;
            }
            set
            {
                this.editorConnection.OwnerUri = value;
            }
        }

        #endregion

        #region Private Helpers

        /// <summary>
        /// Executes this query asynchronously and collects all result sets
        /// </summary>
        private async Task ExecuteInternal()
        {
            Exception failure = null;
            try
            {
                await ExecuteBatchesAsync();
            }
            catch (Exception e)
            {
                HasErrored = true;
                failure = e;
            }
            finally
            {
                // Clients can execute again as soon as they receive the terminal event.
                await FinishExecutionAsync();
            }

            if (failure != null)
            {
                if (QueryFailed != null)
                {
                    await QueryFailed(this, failure);
                }
            }
            else if (QueryCompleted != null)
            {
                await QueryCompleted(this);
            }
        }

        private async Task ExecuteBatchesAsync()
        {
            ReliableSqlConnection sqlConn = null;
            try
            {
                // check for cancellation token before actually making connection
                cancellationSource.Token.ThrowIfCancellationRequested();

                // Mark that we've internally executed
                hasExecuteBeenCalled = true;

                // Don't actually execute if there aren't any batches to execute
                if (Batches.Length == 0)
                {
                    if (BatchMessageSent != null)
                    {
                        await BatchMessageSent(new ResultMessage(SR.QueryServiceCompletedSuccessfully, false, null));
                    }
                    return;
                }

                // Locate and setup the connection
                queryConnection = await ConnectionService.Instance.GetOrOpenConnection(editorConnection.OwnerUri,
                    ConnectionType.Default, alwaysPersistSecurity: false, cancellationToken: cancellationSource.Token);
                onErrorAction = OnErrorAction.Ignore;
                sqlConn = queryConnection as ReliableSqlConnection;
                if (sqlConn != null)
                {
                    // Report the session before any batch starts so clients can watch it while it runs
                    UpdateServerConnectionId(sqlConn);

                    // Subscribe to database informational messages
                    sqlConn.GetUnderlyingConnection().FireInfoMessageEventOnUserErrors = true;
                    sqlConn.GetUnderlyingConnection().InfoMessage += OnInfoMessage;
                }


                // Execute beforeBatches synchronously, before the user defined batches 
                foreach (Batch b in BeforeBatches)
                {
                    await b.Execute(queryConnection, cancellationSource.Token);
                }

                // We need these to execute synchronously, otherwise the user will be very unhappy
                foreach (Batch b in Batches)
                {
                    // Add completion callbacks 
                    b.BatchStart += BatchStarted;
                    b.BatchCompletion += BatchCompleted;
                    b.BatchMessageSent += BatchMessageSent;
                    b.ResultSetCompletion += ResultSetCompleted;
                    b.ResultSetAvailable += ResultSetAvailable;
                    b.ResultSetUpdated += ResultSetUpdated;

                    await ExecuteBatch(b);
                }

                // Execute afterBatches synchronously, after the user defined batches
                foreach (Batch b in AfterBatches)
                {
                    await b.Execute(queryConnection, cancellationSource.Token);
                }

            }
            catch (Exception e)
            {
                if (e is SqlCmdException || CancelledBySqlCmd)
                {
                    await BatchMessageSent(new ResultMessage(SR.SqlCmdExitOnError, false, null));
                }
                else if (e is OperationCanceledException)
                {
                    await BatchMessageSent(new ResultMessage(SR.QueryServiceQueryCancelled, false, null));
                }
                throw;
            }
            finally
            {
                // Remove the message handler from the connection
                if (sqlConn != null)
                {
                    sqlConn.GetUnderlyingConnection().InfoMessage -= OnInfoMessage;
                    UpdateServerConnectionId(sqlConn);
                }

                // If any message notified us we had changed databases, then we must let the connection service know 
                if (newDatabaseName != null)
                {
                    await ConnectionService.Instance.UpdateDatabaseContextAfterQueryAsync(
                        editorConnection, newDatabaseName, cancellationSource.Token);
                }

                if (sqlConn != null && !HasCancelled)
                {
                    foreach (Batch b in Batches)
                    {
                        if (b.HasError)
                        {
                            try
                            {
                                await ConnectionService.EnsureConnectionIsOpenAsync(sqlConn, cancellationSource.Token);
                            }
                            catch (Exception ex)
                            {
                                Logger.Warning($"Unable to reopen query connection after batch error: {ex.Message}");
                            }
                            break;
                        }
                    }
                }
            }
        }
        private async Task ExecuteBatch(Batch b)
        {
            if (b.SqlCmdCommand != null)
            {
                b.HandleOnErrorAction += HandleOnErrorAction;
                await PerformInplaceSqlCmdAction(b);
            }

            await b.Execute(queryConnection, cancellationSource.Token, this.onErrorAction);

            if (CancelledBySqlCmd)
            {
                throw new SqlCmdException(SR.SqlCmdExitOnError);
            }
        }

        public async Task PerformInplaceSqlCmdAction(Batch b)
        {
            try
            {
                switch (b.SqlCmdCommand.LexerTokenType)
                {
                    case LexerTokenType.Connect:
                        var qc = (b.SqlCmdCommand as ConnectSqlCmdCommand)?.Connect();
                        queryConnection = qc ?? queryConnection;
                        break;
                    case LexerTokenType.OnError:
                        onErrorAction = (b.SqlCmdCommand as OnErrorSqlCmdCommand).Action;
                        break;
                    default:
                        throw new SqlCmdException(string.Format(SR.SqlCmdUnsupportedToken, b.SqlCmdCommand.LexerTokenType));
                }
            }
            catch (Exception ex)
            {
                b.HasError = true;
                await BatchMessageSent(new ResultMessage(ex.Message, true, null));
                if (this.onErrorAction == OnErrorAction.Exit)
                {
                    HasCancelled = true;
                    CancelledBySqlCmd = true;
                    cancellationSource.Cancel();
                    throw new SqlCmdException(SR.SqlCmdExitOnError);
                }

            }
        }

        private void HandleOnErrorAction(object sender, bool iserror)
        {
            if (iserror && this.onErrorAction == OnErrorAction.Exit)
            {
                HasCancelled = true;
                CancelledBySqlCmd = true;
                cancellationSource.Cancel();
            }
        }

        /// <summary>
        /// Handler for database messages during query execution
        /// </summary>
        private void OnInfoMessage(object sender, SqlInfoMessageEventArgs args)
        {
            SqlConnection conn = sender as SqlConnection ?? throw new InvalidOperationException(SR.QueryServiceMessageSenderNotSql);

            foreach (SqlError error in args.Errors)
            {
                // Did the database context change (error code 5701)?
                if (error.Number == DatabaseContextChangeErrorNumber)
                {
                    newDatabaseName = conn.Database;
                }
            }
        }

        /// <summary>
        /// Function to add a new batch to a Batch set
        /// </summary>
        private static void AddBatch(string query, ICollection<Batch> batchSet, IFileStreamFactory outputFactory)
        {
            batchSet.Add(new Batch(query, null, batchSet.Count, outputFactory, 1));
        }

        private void ApplyExecutionSettings(
            ConnectionInfo connection,
            QueryExecutionSettings settings,
            IFileStreamFactory outputFactory)
        {
            outputFactory.QueryExecutionSettings = settings;
            QuerySettingsHelper helper = new QuerySettingsHelper(settings);

            // set query execution plan options
            if (DoesSupportExecutionPlan(connection))
            {
                // Checking settings for execution plan options 
                if (settings.ExecutionPlanOptions.IncludeEstimatedExecutionPlanXml)
                {
                    // Enable set showplan xml
                    AddBatch(string.Format(SetShowPlanXml, On), BeforeBatches, outputFactory);
                    AddBatch(string.Format(SetShowPlanXml, Off), AfterBatches, outputFactory);
                }
                else if (settings.ExecutionPlanOptions.IncludeActualExecutionPlanXml)
                {
                    AddBatch(string.Format(SetStatisticsXml, On), BeforeBatches, outputFactory);
                    AddBatch(string.Format(SetStatisticsXml, Off), AfterBatches, outputFactory);
                }
            }

            StringBuilder builderBefore = new StringBuilder(512);
            StringBuilder builderAfter = new StringBuilder(512);

            if (!connection.IsSqlDW)
            {
                // "set noexec off" should be the very first command, cause everything after 
                // corresponding "set noexec on" is not executed until "set noexec off"
                // is encounted
                // NOEXEC is not currently supported by SqlOnDemand servers
                if (settings.NoExec && connection.EngineEdition != SqlServer.Management.Common.DatabaseEngineEdition.SqlOnDemand)
                {
                    builderAfter.AppendFormat("{0} ", helper.GetSetNoExecString(false));
                }

                if (settings.StatisticsIO)
                {
                    builderBefore.AppendFormat("{0} ", helper.GetSetStatisticsIOString(true));
                    builderAfter.AppendFormat("{0} ", helper.GetSetStatisticsIOString(false));
                }

                if (settings.StatisticsTime)
                {
                    builderBefore.AppendFormat("{0} ", helper.GetSetStatisticsTimeString(true));
                    builderAfter.AppendFormat("{0} ", helper.GetSetStatisticsTimeString(false));
                }
            }

            if (settings.ParseOnly)
            {
                builderBefore.AppendFormat("{0} ", helper.GetSetParseOnlyString(true));
                builderAfter.AppendFormat("{0} ", helper.GetSetParseOnlyString(false));
            }

            if (!connection.IsSqlDW)
            {
                // "set noexec on" should be the very last command, cause everything after it is not
                // being executed unitl "set noexec off" is encounered
                // NOEXEC is not currently supported by SqlOnDemand servers
                if (settings.NoExec && connection.EngineEdition != SqlServer.Management.Common.DatabaseEngineEdition.SqlOnDemand)
                {
                    builderBefore.AppendFormat("{0} ", helper.GetSetNoExecString(true));
                }
            }

            // add connection option statements before query execution
            if (builderBefore.Length > 0)
            {
                AddBatch(builderBefore.ToString(), BeforeBatches, outputFactory);
            }

            // add connection option statements after query execution
            if (builderAfter.Length > 0)
            {
                AddBatch(builderAfter.ToString(), AfterBatches, outputFactory);
            }
        }

        #endregion

        #region IDisposable Implementation

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (disposed)
            {
                return;
            }

            if (disposing)
            {
                lock (cancellationSource)
                {
                    if (cancellationTask is { IsCompleted: false })
                    {
                        _ = cancellationTask.ContinueWith(_ => cancellationSource.Dispose(), TaskScheduler.Default);
                    }
                    else
                    {
                        cancellationSource.Dispose();
                    }
                }
                foreach (Batch b in Batches)
                {
                    b.Dispose();
                }
            }

            disposed = true;
        }

        /// <summary>
        /// Does this connection support XML Execution plans
        /// </summary>
        private bool DoesSupportExecutionPlan(ConnectionInfo connectionInfo)
        {
            // Determining which execution plan options may be applied (may be added to for pre-yukon support)
            return (!connectionInfo.IsSqlDW && connectionInfo.MajorVersion >= 9);
        }

        #endregion
    }
}
