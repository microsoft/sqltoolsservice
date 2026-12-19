//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable
#pragma warning disable CS8632

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.SqlServer.Management.Common;
using Microsoft.SqlServer.Management.SqlParser;
using Microsoft.SqlServer.Management.SqlParser.Binder;
using Microsoft.SqlServer.Management.SqlParser.Common;
using Microsoft.SqlServer.Management.SqlParser.Intellisense;
using Microsoft.SqlServer.Management.SqlParser.Parser;
using Microsoft.SqlServer.Management.SqlParser.SqlCodeDom;
using DacModel = Microsoft.SqlServer.Dac.Model;
using Microsoft.SqlTools.Extensibility;
using Microsoft.SqlTools.Hosting.Protocol;
using Microsoft.SqlTools.LanguageService.AutoParameterizaition;
using Microsoft.SqlTools.LanguageService.Connection;
using Microsoft.SqlTools.LanguageService.Connection.Contracts;
using Microsoft.SqlTools.LanguageService.LanguageServices.Completion;
using Microsoft.SqlTools.LanguageService.LanguageServices.Completion.Extension;
using Microsoft.SqlTools.LanguageService.LanguageServices.Contracts;
using Microsoft.SqlTools.LanguageService.Scripting;
using Microsoft.SqlTools.ServiceLayer.SqlContext;
using Microsoft.SqlTools.LanguageService.Workspace;
using Microsoft.SqlTools.LanguageService.Workspace.Contracts;
using Microsoft.SqlTools.Utility;
using Microsoft.SqlTools.SqlCore.IntelliSense;
using Location = Microsoft.SqlTools.LanguageService.Workspace.Contracts.Location;
using Range = Microsoft.SqlTools.LanguageService.Workspace.Contracts.Range;
using PeekDefSR = Microsoft.SqlTools.LanguageService.SR;

namespace Microsoft.SqlTools.LanguageService.LanguageServices
{
    /// <summary>
    /// Main class for Language Service functionality including anything that requires knowledge of
    /// the language to perform, such as definitions, intellisense, etc.
    /// </summary>
    public class TSqlLanguageService : IDisposable
    {
        #region Singleton Instance Implementation

        private static readonly Lazy<TSqlLanguageService> instance = new Lazy<TSqlLanguageService>(() => new TSqlLanguageService());

        /// <summary>
        /// Gets the singleton instance object
        /// </summary>
        public static TSqlLanguageService Instance
        {
            get { return instance.Value; }
        }

        #endregion

        #region Instance fields and constructor

        public const string SQL_LANG = "SQL";

        public const string SQL_CMD_LANG = "SQLCMD";

        internal const string ProjectContextKeyPrefix = "project_";

        private const int OneSecond = 1000;

        private const int PrepopulateBindTimeout = 60000;

        internal const string DefaultBatchSeperator = "GO";

        internal const int DiagnosticParseDelay = 750;

        // Diagnostics (and the tree refresh completion relies on for large scripts) use a longer debounce so the
        // expensive parse only runs after the user truly stops typing, not during a brief pause in a typing session
        // (which would make resuming feel sluggish when it collides with an in-flight parse).
        internal const int LargeScriptDiagnosticParseDelay = 1000;

        // Scripts larger than this (in characters) are treated as "large" for completion: parsing them on every
        // keystroke allocates enough to cause GC stalls that make typing lag, so completion does not parse inline.
        // Instead it returns the default list and relies on the debounced diagnostics parse (which resets on every
        // keystroke, so it only runs once typing stops) to refresh the cached tree; a request after typing stops is
        // then accurate. Smaller scripts parse inline and stay fully accurate.
        internal const int LargeScriptCompletionThresholdChars = 100_000;

        internal const int HoverTimeout = 500;

        internal const int OnConnectionWaitTimeout = 300 * OneSecond;

        internal const int PeekDefinitionTimeout = 10 * OneSecond;

        internal const int ExtensionLoadingTimeout = 10 * OneSecond;

        internal const int CompletionExtTimeout = 200;

        // The parser recurses deeply on large scripts, so it runs on a thread with a larger stack.
        internal const int ParseThreadStackSize = 5 * 1024 * 1024;

        // {0} = bracketed object name, e.g. [TableName] or [dbo].[TableName]
        internal const string DuplicateNameWarningFormat =
            "A schema object with the name {0} already exists. Would you like to continue?";

        // For testability only
        internal Task DelayedDiagnosticsTask = null;

        private IConnectionService connectionService = null;

        private IProjectIntelliSenseService projectIntelliSenseService = null;

        private ILanguageWorkspaceService workspaceServiceInstance;

        private ILanguageServiceHost serviceHostInstance;

        private object parseMapLock = new();

        private ScriptParseInfo currentCompletionParseInfo;

        private ConnectedBindingQueue bindingQueue = new ConnectedBindingQueue();

        private ParseOptions defaultParseOptions = new ParseOptions(
            batchSeparator: TSqlLanguageService.DefaultBatchSeperator,
            isQuotedIdentifierSet: true,
            compatibilityLevel: DatabaseCompatibilityLevel.Current,
            transactSqlVersion: TransactSqlVersion.Current);

        private ConcurrentDictionary<string, bool> nonMssqlUriMap = new();

        private readonly ConcurrentDictionary<string, string> batchSeparatorByUri = new(StringComparer.OrdinalIgnoreCase);

        private Lazy<ConcurrentDictionary<string, ScriptParseInfo>> scriptParseInfoMap
            = new Lazy<ConcurrentDictionary<string, ScriptParseInfo>>(
                () => new ConcurrentDictionary<string, ScriptParseInfo>(StringComparer.OrdinalIgnoreCase));

        private readonly ConcurrentDictionary<string, ICompletionExtension> completionExtensions = new();
        private readonly ConcurrentDictionary<string, DateTime> extAssemblyLastUpdateTime = new();
        private readonly ConcurrentDictionary<string, AsyncLock> uriAsyncLocks = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, CompletionRequestState> completionRequestStates = new(StringComparer.OrdinalIgnoreCase);

        private sealed class CompletionRequestState
        {
            internal CancellationTokenSource CurrentCancellation { get; set; }
        }

        // Debounce state for project IntelliSense model updates (one CTS per file URI).
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _intelliSenseUpdateDebounce = new(StringComparer.OrdinalIgnoreCase);
        private const int IntelliSenseUpdateDebounceMs = 500;

        // Serializes DacFx model mutations per project so that concurrent edits across multiple
        // files in the same project do not race when updating shared model/provider state.
        private readonly ConcurrentDictionary<string, AsyncLock> projectModelUpdateLocks = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Gets a mapping dictionary for SQL file URIs to ScriptParseInfo objects
        /// </summary>
        internal ConcurrentDictionary<string, ScriptParseInfo> ScriptParseInfoMap
        {
            get
            {
                return this.scriptParseInfoMap.Value;
            }
        }

        private ParseOptions DefaultParseOptions
        {
            get
            {
                return this.defaultParseOptions;
            }
        }

        /// <summary>
        /// Default, parameterless constructor.
        /// </summary>
        internal TSqlLanguageService()
        {
        }

        #endregion

        #region Properties

        /// <summary>
        /// Gets or sets the binding queue instance
        /// Internal for testing purposes only
        /// </summary>
        internal ConnectedBindingQueue BindingQueue
        {
            get
            {
                return this.bindingQueue;
            }
            set
            {
                this.bindingQueue = value;
            }
        }

        /// <summary>
        /// Gets or sets the connection service used by the language service.
        /// The host sets this immediately after the language service is created
        /// (see HostLoader) so this class does not reference the concrete ConnectionService
        /// type directly (inverted control). Setter is also used by tests to inject a fake.
        /// </summary>
        internal IConnectionService ConnectionServiceInstance
        {
            get
            {
                return connectionService ?? throw new InvalidOperationException($"{nameof(ConnectionServiceInstance)} has not been set.");
            }

            set
            {
                connectionService = value;
                connectionService?.RegisterConnectedQueue(Constants.LanguageServiceFeature, bindingQueue);
            }
        }

        /// <summary>
        /// Gets or sets the SQL projects service used for project-aware IntelliSense.
        /// The host sets this when the language service is initialized (see HostLoader) so this
        /// class does not reference the concrete SqlProjectsService type directly (inverted control).
        /// Setter is also used by tests to inject a fake.
        /// </summary>
        internal IProjectIntelliSenseService ProjectIntelliSenseService
        {
            get
            {
                return projectIntelliSenseService ?? throw new InvalidOperationException($"{nameof(ProjectIntelliSenseService)} has not been set.");
            }

            set
            {
                projectIntelliSenseService = value;
            }
        }

        private CancellationTokenSource? existingRequestCancellation;

        /// <summary>
        /// Gets or sets the current workspace service instance
        /// Setter for internal testing purposes only
        /// </summary>
        internal ILanguageWorkspaceService WorkspaceServiceInstance
        {
            get
            {
                return workspaceServiceInstance ?? throw new InvalidOperationException($"{nameof(WorkspaceServiceInstance)} has not been set.");
            }
            set
            {
                workspaceServiceInstance = value;
            }
        }

        /// <summary>
        /// Gets or sets the service host the language service registers handlers on and sends events through.
        /// The host sets this when the language service is initialized (see HostLoader) so this class does
        /// not reference the concrete ServiceHost type directly (inverted control). Setter is also used by
        /// tests to inject a fake.
        /// </summary>
        internal ILanguageServiceHost ServiceHostInstance
        {
            get
            {
                return this.serviceHostInstance ?? throw new InvalidOperationException($"{nameof(ServiceHostInstance)} has not been set.");
            }
            set
            {
                this.serviceHostInstance = value;
            }
        }

        /// <summary>
        /// Gets the current settings
        /// </summary>
        internal ILanguageServiceSettings CurrentWorkspaceSettings
        {
            get { return WorkspaceServiceInstance.CurrentSettings; }
        }

        /// <summary>
        /// Gets the current workspace instance
        /// </summary>
        internal Microsoft.SqlTools.LanguageService.Workspace.Workspace CurrentWorkspace
        {
            get { return WorkspaceServiceInstance.Workspace; }
        }

        /// <summary>
        /// Gets the files open in the workspace, with their current (possibly unsaved) contents.
        /// Returns false when no workspace is attached yet.
        /// </summary>
        internal bool TryGetOpenedFiles(out ScriptFile[] openedFiles)
        {
            Microsoft.SqlTools.LanguageService.Workspace.Workspace workspace = workspaceServiceInstance?.Workspace;
            openedFiles = workspace?.GetOpenedFiles() ?? Array.Empty<ScriptFile>();
            return workspace != null;
        }

        /// <summary>
        /// Gets or sets the current SQL Tools context
        /// </summary>
        /// <returns></returns>
        internal SqlToolsContext Context { get; set; }

        #endregion

        #region Public Methods

        /// <summary>
        /// Initializes the Language Service instance
        /// </summary>
        /// <param name="serviceHost"></param>
        /// <param name="context"></param>
        /// <param name="connectionService">
        /// The connection service the language service resolves connections through. Passed in by the
        /// host so this class does not reference the concrete ConnectionService type (inverted control).
        /// </param>
        /// <param name="projectIntelliSenseService">
        /// The SQL projects service used for project-aware IntelliSense. Passed in by the host so this
        /// class does not reference the concrete SqlProjectsService type (inverted control).
        /// </param>
        /// <param name="workspaceService">
        /// The workspace service that tracks open files and settings. Passed in by the host so this
        /// class does not reference the concrete WorkspaceService&lt;SqlToolsSettings&gt; type (inverted control).
        /// </param>
        public void InitializeService(ILanguageServiceHost serviceHost, SqlToolsContext context, IConnectionService connectionService, IProjectIntelliSenseService projectIntelliSenseService, ILanguageWorkspaceService workspaceService)
        {
            if (serviceHost is null)
            {
                throw new ArgumentNullException(nameof(serviceHost));
            }

            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            if (connectionService is null)
            {
                throw new ArgumentNullException(nameof(connectionService));
            }

            if (projectIntelliSenseService is null)
            {
                throw new ArgumentNullException(nameof(projectIntelliSenseService));
            }

            if (workspaceService is null)
            {
                throw new ArgumentNullException(nameof(workspaceService));
            }

            // Wire up the connection service right away so it is available before any handler runs.
            ConnectionServiceInstance = connectionService;
            ProjectIntelliSenseService = projectIntelliSenseService;
            ServiceHostInstance = serviceHost;
            WorkspaceServiceInstance = workspaceService;
            // Register the requests that this service will handle

            // turn off until needed (10/28/2016)
            // serviceHost.SetRequestHandler(DocumentHighlightRequest.Type, HandleDocumentHighlightRequest);

            // Returns all locations where the symbol under the cursor is referenced (currently supported for SQL project files only; returns empty for connected files).
            // Parallel safe: the cursor file is re-parsed under a per-ScriptParseInfo lock when needed; token scanning across candidate files is read-only.
            serviceHost.SetRequestHandler(ReferencesRequest.Type, HandleReferencesRequest, isParallelProcessingSupported: true);

            // Renames all occurrences of the symbol under the cursor across the project (SQL project files only).
            // Returns element metadata so the client can append a .refactorlog entry after the user confirms.
            // Parallel safe: shares FindProjectSymbolLocations which is read-only after parse.
            serviceHost.SetRequestHandler(SqlSymbolRenameRequest.Type, HandleSqlRenameRequest, isParallelProcessingSupported: true);

            // Moves the schema-owned object under the cursor to a different schema across the project.
            // Returns reference edits plus the full .refactorlog content for the client to write.
            // Parallel safe: shares FindProjectSymbolLocations which is read-only after parse.
            serviceHost.SetRequestHandler(SqlMoveToSchemaRequest.Type, HandleMoveToSchemaRequest, isParallelProcessingSupported: true);

            // Lists the schemas defined in the SQL project that owns the document (for the move-to-schema picker).
            // Parallel safe: reads the DacFx model only.
            serviceHost.SetRequestHandler(ListProjectSchemasRequest.Type, HandleListSchemasRequest, isParallelProcessingSupported: true);

            // Returns signature help for the current cursor position.
            // Parallel safe because stateful metadata work stays serialized by ScriptParseInfo locks and the binding queue.
            serviceHost.SetRequestHandler(SignatureHelpRequest.Type, HandleSignatureHelpRequest, isParallelProcessingSupported: true);

            // Returns hover details for the current token.
            // Parallel safe because it reads request-local state and shared metadata access is already serialized.
            serviceHost.SetRequestHandler(HoverRequest.Type, HandleHoverRequest, isParallelProcessingSupported: true);

            // Resolves extra metadata for a selected completion item.
            // Parallel safe because it only reads the current completion snapshot.
            serviceHost.SetRequestHandler(CompletionResolveRequest.Type, HandleCompletionResolveRequest, isParallelProcessingSupported: true);

            // Returns completions at the current cursor position.
            // Parallel safe because newer requests cancel older ones before stale completion state can win.
            serviceHost.SetRequestHandler(CompletionRequest.Type, HandleCompletionRequest, isParallelProcessingSupported: true);

            // Resolves definition locations for the token under the cursor.
            // Parallel safe because each request uses its own temp script path and request-local state.
            serviceHost.SetRequestHandler(DefinitionRequest.Type, HandleDefinitionRequest, isParallelProcessingSupported: true);

            // Parses request text and returns syntax diagnostics.
            // Parallel safe because it only operates on request-local text and does not mutate LanguageService state.
            serviceHost.SetRequestHandler(SyntaxParseRequest.Type, HandleSyntaxParseRequest, isParallelProcessingSupported: true);

            // Rebuilds IntelliSense metadata for a document.
            // Parallel safe because same-URI rebuilds are serialized explicitly by uriAsyncLocks.
            serviceHost.SetEventHandler(RebuildIntelliSenseNotification.Type, HandleRebuildIntelliSenseNotification, isParallelProcessingSupported: true);

            // Updates whether a document should use MSSQL language services.
            // Parallel safe because same-URI flavor transitions are serialized before shared state is updated.
            serviceHost.SetEventHandler(LanguageFlavorChangeNotification.Type, HandleDidChangeLanguageFlavorNotification, isParallelProcessingSupported: true);

            serviceHost.SetRequestHandler(CompletionExtLoadRequest.Type, HandleCompletionExtLoadRequest);

            // Register a no-op shutdown task for validation of the shutdown logic
            serviceHost.RegisterShutdownTask((shutdownParams, shutdownRequestContext) =>
            {
                Logger.Verbose("Shutting down language service");
                DeletePeekDefinitionScripts();
                this.Dispose();
                return Task.FromResult(0);
            });

            // Register the configuration update handler
            WorkspaceServiceInstance.RegisterConfigChangeCallback(HandleDidChangeConfigurationNotification);

            // Register the file change update handler
            WorkspaceServiceInstance.RegisterTextDocChangeCallback(HandleDidChangeTextDocumentNotification);

            // Register the file open update handler
            WorkspaceServiceInstance.RegisterTextDocOpenCallback(HandleDidOpenTextDocumentNotification);

            // Register the file open update handler
            WorkspaceServiceInstance.RegisterTextDocCloseCallback(HandleDidCloseTextDocumentNotification);

            // Register the file save update handler
            WorkspaceServiceInstance.RegisterTextDocSaveCallback(HandleDidSaveTextDocumentNotification);

            // Register a callback for when a connection is created
            ConnectionServiceInstance.RegisterOnConnectionTask(StartUpdateLanguageServiceOnConnection);

            // Register a callback for when a connection is closed
            ConnectionServiceInstance.RegisterOnDisconnectTask(RemoveAutoCompleteCacheUriReference);

            // Store the SqlToolsContext for future use
            Context = context;

        }

        #endregion

        #region Request Handlers

        /// <summary>
        /// Completion extension load request callback
        /// </summary>
        /// <param name="param"></param>
        /// <param name="requestContext"></param>
        /// <returns></returns>
        internal async Task HandleCompletionExtLoadRequest(CompletionExtensionParams param, RequestContext<bool> requestContext)
        {
            //register the new assembly
            var serviceProvider = (ExtensionServiceProvider)ServiceHostInstance.ServiceProvider;
            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(param.AssemblyPath);
            var assemblies = new Assembly[] { assembly };
            serviceProvider.AddAssembliesToConfiguration<ICompletionExtension>(assemblies);
            foreach (var ext in serviceProvider.GetServices<ICompletionExtension>())
            {
                var cancellationTokenSource = new CancellationTokenSource(ExtensionLoadingTimeout);
                var cancellationToken = cancellationTokenSource.Token;
                string extName = ext.Name;
                string extTypeName = ext.GetType().FullName;
                if (extTypeName != param.TypeName)
                {
                    continue;
                }

                if (!CheckIfAssemblyShouldBeLoaded(param.AssemblyPath, extTypeName))
                {
                    await requestContext.SendError(string.Format("Skip loading {0} because it's already loaded", param.AssemblyPath));
                    return;
                }

                await ext.Initialize(param.Properties, cancellationToken).WithTimeout(ExtensionLoadingTimeout);
                cancellationTokenSource.Dispose();
                if (!string.IsNullOrEmpty(extName))
                {
                    completionExtensions[extName] = ext;
                    await requestContext.SendResult(true);
                    return;
                }
                else
                {
                    await requestContext.SendError(string.Format("Skip loading an unnamed completion extension from {0}", param.AssemblyPath));
                    return;
                }
            }

            await requestContext.SendError(string.Format("Couldn't discover completion extension with type {0} in {1}", param.TypeName, param.AssemblyPath));
        }

        /// <summary>
        /// Check whether a particular assembly should be reloaded based on
        /// whether it's been updated since it was last loaded.
        /// </summary>
        /// <param name="assemblyPath">The assembly path</param>
        /// <param name="extTypeName">The type loading from the assembly</param>
        /// <returns></returns>
        private bool CheckIfAssemblyShouldBeLoaded(string assemblyPath, string extTypeName)
        {
            var lastModified = File.GetLastWriteTime(assemblyPath);
            if (extAssemblyLastUpdateTime.ContainsKey(extTypeName))
            {
                if (lastModified > extAssemblyLastUpdateTime[extTypeName])
                {
                    extAssemblyLastUpdateTime[extTypeName] = lastModified;
                    return true;
                }
            }
            else
            {
                extAssemblyLastUpdateTime[extTypeName] = lastModified;
                return true;
            }

            return false;

        }

        /// <summary>
        /// T-SQL syntax parse request callback
        /// </summary>
        /// <param name="param"></param>
        /// <param name="requestContext"></param>
        /// <returns></returns>
        internal async Task HandleSyntaxParseRequest(SyntaxParseParams param, RequestContext<SyntaxParseResult> requestContext)
        {
            ParseResult result = Parser.Parse(
                param.Query,
                GetParseOptionsForDocument(param.OwnerUri, this.DefaultParseOptions));
            SyntaxParseResult syntaxResult = new SyntaxParseResult();
            if (result != null && !result.Errors.Any())
            {
                syntaxResult.Parseable = true;
            }
            else
            {
                syntaxResult.Parseable = false;
                string[] errorMessages = new string[result.Errors.Count()];
                for (int i = 0; i < result.Errors.Count(); i++)
                {
                    errorMessages[i] = result.Errors.ElementAt(i).Message;
                }
                syntaxResult.Errors = errorMessages;
            }
            await requestContext.SendResult(syntaxResult);
        }

        /// <summary>
        /// Auto-complete completion provider request callback
        /// </summary>
        /// <param name="textDocumentPosition"></param>
        /// <param name="requestContext"></param>
        /// <returns></returns>
        internal async Task HandleCompletionRequest(
            TextDocumentPosition textDocumentPosition,
            RequestContext<CompletionItem[]> requestContext)
        {
            string uri = textDocumentPosition?.TextDocument?.Uri;
            CompletionItem[] completionItems = await RunLatestCompletionByUriAsync(
                uri,
                async cancellationToken =>
                {
                    ScriptFile scriptFile = CurrentWorkspace.GetFile(uri);
                    if (scriptFile == null)
                    {
                        return null;
                    }

                    if (ShouldSkipIntellisense(scriptFile.ClientUri))
                    {
                        Logger.Verbose($"Skipping completion request for {scriptFile.ClientUri} because intellisense is disabled or file is non-MSSQL");
                        return null;
                    }

                    ConnectionInfoBase connInfo = null;
                    // Check if we need to refresh the auth token, and if we do then don't pass in the
                    // connection so that we only show the default options until the refreshed token is returned
                    if (!await ConnectionServiceInstance.TryRequestRefreshAuthToken(scriptFile.ClientUri))
                    {
                        ConnectionServiceInstance.TryFindConnection(scriptFile.ClientUri, out connInfo);
                    }

                    return await GetCompletionItems(
                        textDocumentPosition,
                        scriptFile,
                        connInfo,
                        cancellationToken);
                });

            await requestContext.SendResult(completionItems);
        }

        /// <summary>
        /// Runs completion requests independently per document while allowing only the latest
        /// request for a URI to enter the completion operation or publish a result.
        /// </summary>
        internal async Task<T> RunLatestCompletionByUriAsync<T>(
            string uri,
            Func<CancellationToken, Task<T>> operation)
            where T : class
        {
            if (string.IsNullOrWhiteSpace(uri))
            {
                return await operation(CancellationToken.None);
            }

            CompletionRequestState state = completionRequestStates.GetOrAdd(uri, _ => new CompletionRequestState());
            var cancellation = new CancellationTokenSource();
            CancellationToken cancellationToken = cancellation.Token;
            bool cancelledPreviousRequest;
            lock (state)
            {
                cancelledPreviousRequest = state.CurrentCancellation != null;
                state.CurrentCancellation?.Cancel();
                state.CurrentCancellation = cancellation;
            }
            if (cancelledPreviousRequest)
            {
                Logger.Verbose($"Completion request for '{uri}' cancelled the previous request for the same document");
            }

            Stopwatch requestStopwatch = Stopwatch.StartNew();
            Logger.Verbose($"Completion request queued for '{uri}'");
            try
            {
                T result = null;
                await RunSerializedByUriAsync(uri, async () =>
                {
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        Logger.Verbose($"Completion request started for '{uri}' after waiting {requestStopwatch.ElapsedMilliseconds} ms for URI serialization");
                        result = await operation(cancellationToken);
                    }
                    else
                    {
                        Logger.Verbose($"Skipping superseded completion request for '{uri}' after waiting {requestStopwatch.ElapsedMilliseconds} ms for URI serialization");
                    }
                });
                Logger.Verbose($"Completion request finished for '{uri}' after {requestStopwatch.ElapsedMilliseconds} ms; cancelled: {cancellationToken.IsCancellationRequested}");
                return cancellationToken.IsCancellationRequested ? null : result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Logger.Verbose($"Completion request cancelled for '{uri}' after {requestStopwatch.ElapsedMilliseconds} ms");
                return null;
            }
            finally
            {
                lock (state)
                {
                    if (ReferenceEquals(state.CurrentCancellation, cancellation))
                    {
                        state.CurrentCancellation = null;
                    }
                }
                cancellation.Dispose();
            }
        }

        /// <summary>
        /// Handle the resolve completion request event to provide additional
        /// autocomplete metadata to the currently select completion item
        /// </summary>
        /// <param name="completionItem"></param>
        /// <param name="requestContext"></param>
        /// <returns></returns>
        internal async Task HandleCompletionResolveRequest(
            CompletionItem completionItem,
            RequestContext<CompletionItem> requestContext)
        {
            // check if Intellisense suggestions are enabled
            // Note: Do not know file, so no need to check for MSSQL flavor
            if (!CurrentWorkspaceSettings.IsSuggestionsEnabled)
            {
                await requestContext.SendResult(completionItem);
            }
            else
            {
                CompletionItem resolvedItem = await ResolveCompletionItem(completionItem);
                await requestContext.SendResult(resolvedItem);

            }
        }

        internal async Task HandleDefinitionRequest(TextDocumentPosition textDocumentPosition, RequestContext<Location[]> requestContext)
        {
            DocumentStatusHelper.SendStatusChange(requestContext, textDocumentPosition, DocumentStatusHelper.DefinitionRequested);

            if (!ShouldSkipIntellisense(textDocumentPosition.TextDocument.Uri))
            {
                // Retrieve document and connection (null for project files — handled by GetDefinition)
                ConnectionInfoBase connInfo;
                var scriptFile = CurrentWorkspace.GetFile(textDocumentPosition.TextDocument.Uri);
                bool isConnected = false;
                bool succeeded = false;
                DefinitionResult definitionResult = null;
                if (scriptFile != null)
                {
                    isConnected = ConnectionServiceInstance.TryFindConnection(scriptFile.ClientUri, out connInfo);
                    definitionResult = await GetDefinition(textDocumentPosition, scriptFile, connInfo);
                }

                if (definitionResult != null && !definitionResult.IsErrorResult)
                {
                    await requestContext.SendResult(definitionResult.Locations);
                    succeeded = true;
                }
                else
                {
                    await requestContext.SendResult(Array.Empty<Location>());
                }

                DocumentStatusHelper.SendTelemetryEvent(requestContext, CreatePeekTelemetryProps(succeeded, isConnected));
            }
            else
            {
                // Send an empty result so that processing does not hang when peek def service called from non-mssql clients
                await requestContext.SendResult(Array.Empty<Location>());
            }

            DocumentStatusHelper.SendStatusChange(requestContext, textDocumentPosition, DocumentStatusHelper.DefinitionRequestCompleted);
        }

        private static TelemetryProperties CreatePeekTelemetryProps(bool succeeded, bool connected)
        {
            return new TelemetryProperties
            {
                Properties = new Dictionary<string, string>
                {
                    { TelemetryPropertyNames.Succeeded, succeeded.ToOneOrZeroString() },
                    { TelemetryPropertyNames.Connected, connected.ToOneOrZeroString() }
                },
                EventName = TelemetryEventNames.PeekDefinitionRequested
            };
        }

        internal async Task HandleSignatureHelpRequest(
            TextDocumentPosition textDocumentPosition,
            RequestContext<SignatureHelp> requestContext)
        {
            // check if Intellisense suggestions are enabled
            if (ShouldSkipNonMssqlFile(textDocumentPosition))
            {
                await requestContext.SendResult(null);
            }
            else
            {
                ScriptFile scriptFile = CurrentWorkspace.GetFile(
                    textDocumentPosition.TextDocument.Uri);
                if (scriptFile != null)
                {
                    SignatureHelp help = await GetSignatureHelp(textDocumentPosition, scriptFile);
                    if (help != null)
                    {
                        await requestContext.SendResult(help);
                    }
                    else
                    {
                        await requestContext.SendResult(new SignatureHelp());
                    }
                }
                else
                {
                    await requestContext.SendResult(null);
                }
            }
        }

        private async Task HandleHoverRequest(
            TextDocumentPosition textDocumentPosition,
            RequestContext<Hover> requestContext)
        {
            // check if Quick Info hover tooltips are enabled
            if (CurrentWorkspaceSettings.IsQuickInfoEnabled
                && !ShouldSkipNonMssqlFile(textDocumentPosition))
            {
                var scriptFile = CurrentWorkspace.GetFile(
                    textDocumentPosition.TextDocument.Uri);

                if (scriptFile != null)
                {
                    Hover hover = await GetHoverItem(textDocumentPosition, scriptFile);
                    await requestContext.SendResult(hover);
                    return;
                }
            }

            await requestContext.SendResult(null);
        }

        #endregion

        #region Handlers for Events from Other Services

        /// <summary>
        /// Handle the file open notification
        /// </summary>
        /// <param name="uri"></param>
        /// <param name="scriptFile"></param>
        /// <param name="eventContext"></param>
        /// <returns></returns>
        public async Task HandleDidOpenTextDocumentNotification(
            string uri,
            ScriptFile scriptFile,
            EventContext eventContext)
        {
            try
            {
                // if not in the preview window and diagnostics are enabled then run diagnostics
                if (!IsPreviewWindow(scriptFile)
                    && CurrentWorkspaceSettings.IsDiagnosticsEnabled)
                {
                    await RunScriptDiagnostics(
                        new ScriptFile[] { scriptFile },
                        eventContext);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Unknown error " + ex.ToString());
                // TODO: need mechanism return errors from event handlers
            }
        }

        /// <summary>
        /// Handles text document change events
        /// </summary>
        /// <param name="textChangeParams"></param>
        /// <param name="eventContext"></param>
        public async Task HandleDidChangeTextDocumentNotification(ScriptFile[] changedFiles, EventContext eventContext)
        {
            try
            {
                // Keep the DacFx TSqlModel in sync with in-memory edits so that
                // Find All References and rename results reflect unsaved changes.
                // Deduplicate by URI: a single didChange message can carry multiple incremental
                // edits for the same file (e.g. paste, multi-cursor). All edits are already
                // applied to ScriptFile.Contents by the time we get here, so one model update
                // per unique file with the final content is sufficient.
                foreach (var file in changedFiles.GroupBy(f => f.ClientUri).Select(g => g.Last()))
                {
                    if (TryGetProjectUriForSqlFile(file.ClientUri, out string projectUri))
                        ScheduleDebouncedIntelliSenseUpdate(file.ClientUri, projectUri, file.Contents, eventContext);
                }

                if (CurrentWorkspaceSettings.IsDiagnosticsEnabled)
                {
                    // For project files, diagnostics are triggered AFTER the debounced model
                    // update completes (in ScheduleDebouncedIntelliSenseUpdate) so they reflect
                    // the current model state. Running them here (before the model is updated)
                    // would produce stale results and interfere with the debounced diagnostic.
                    var nonProjectFiles = changedFiles
                        .Where(f => !TryGetProjectUriForSqlFile(f.ClientUri, out _))
                        .ToArray();
                    if (nonProjectFiles.Length > 0)
                        await this.RunScriptDiagnostics(nonProjectFiles, eventContext);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Unknown error " + ex.ToString());
                // TODO: need mechanism return errors from event handlers
            }
        }

        /// <summary>
        /// Schedules a debounced DacFx TSqlModel update for the given file.
        /// Any previously pending update for the same URI is cancelled so that rapid
        /// keystrokes collapse into a single model rebuild fired after
        /// <see cref="IntelliSenseUpdateDebounceMs"/> of inactivity.
        /// </summary>
        private void ScheduleDebouncedIntelliSenseUpdate(string fileUri, string projectUri, string contents, EventContext eventContext)
        {
            var newCts = new CancellationTokenSource();
            if (_intelliSenseUpdateDebounce.TryRemove(fileUri, out var oldCts))
            {
                oldCts.Cancel();
                oldCts.Dispose();
            }
            _intelliSenseUpdateDebounce[fileUri] = newCts;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(IntelliSenseUpdateDebounceMs, newCts.Token);

                    // Serialize model mutations for this project so concurrent edits across
                    // multiple files don't race when updating shared model/provider state.
                    AsyncLock projectLock = projectModelUpdateLocks.GetOrAdd(projectUri, _ => new AsyncLock());
                    using (await projectLock.LockAsync())
                    {
                        await ProjectIntelliSenseService.UpdateProjectIntelliSenseAsync(
                            projectUri, fileUri, deleted: false, sqlTextOverride: contents);
                    }

                    // Re-run diagnostics on all open project files so squiggles clear/appear
                    // immediately after a model change — not just on the next file save.
                    if (CurrentWorkspaceSettings.IsDiagnosticsEnabled)
                    {
                        List<ScriptFile> filesToRefresh = GetOpenProjectFilesToRefresh(projectUri, fileUri);
                        if (filesToRefresh.Count > 0)
                        {
                            newCts.Token.ThrowIfCancellationRequested();
                            await RunScriptDiagnostics(filesToRefresh.ToArray(), eventContext);
                        }
                    }
                }
                catch (OperationCanceledException) { /* superseded by a newer edit — expected */ }
                catch (Exception ex) { Logger.Error($"IntelliSense model update failed for {fileUri}: {ex}"); }
                finally
                {
                    // Only remove and dispose if this task's CTS is still the current entry.
                    // Using TryGetValue + ReferenceEquals avoids accidentally evicting a newer
                    // CTS that a concurrent edit has already stored for the same file.
                    if (_intelliSenseUpdateDebounce.TryGetValue(fileUri, out var currentCts)
                        && ReferenceEquals(currentCts, newCts))
                    {
                        _intelliSenseUpdateDebounce.TryRemove(fileUri, out _);
                        newCts.Dispose();
                    }
                }
            });
        }

        /// <summary>
        /// Handle the file close notification
        /// </summary>
        /// <param name="uri"></param>
        /// <param name="scriptFile"></param>
        /// <param name="eventContext"></param>
        /// <returns></returns>
        public async Task HandleDidCloseTextDocumentNotification(
            string uri,
            ScriptFile scriptFile,
            EventContext eventContext)
        {
            try
            {
                batchSeparatorByUri.TryRemove(NormalizeUri(uri), out _);

                // This clears the uri of the connection from the tokenUpdateUris map, which is used to track
                // open editors that have requested a refreshed Microsoft Entra token.
                ConnectionServiceInstance.TokenUpdateUris.TryRemove(uri, out var result);
                // if not in the preview window and diagnostics are enabled then clear diagnostics
                if (!IsPreviewWindow(scriptFile)
                    && CurrentWorkspaceSettings.IsDiagnosticsEnabled)
                {
                    await DiagnosticsHelper.ClearScriptDiagnostics(uri, eventContext);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Unknown error " + ex.ToString());
                // TODO: need mechanism return errors from event handlers
            }
        }

        /// <summary>
        /// Handle the file save notification
        /// </summary>
        /// <param name="uri"></param>
        /// <param name="eventContext"></param>
        /// <returns></returns>
        public async Task HandleDidSaveTextDocumentNotification(
            string uri,
            EventContext eventContext)
        {
            try
            {
                if (!TryGetProjectUriForSqlFile(uri, out string projectUri))
                    return;

                await ProjectIntelliSenseService.UpdateProjectIntelliSenseAsync(projectUri, uri, deleted: false);

                // After the model update, re-run diagnostics on ALL open project files
                // (including the saved file itself). This is necessary because:
                // - The saved file's diagnostics may have been computed before the model update
                //   (triggered by didChange), so its squiggles reflect stale _duplicates state.
                // - Sibling files need refreshing too so their squiggles clear/appear immediately.
                if (CurrentWorkspaceSettings.IsDiagnosticsEnabled)
                {
                    List<ScriptFile> filesToRefresh = GetOpenProjectFilesToRefresh(projectUri, uri);
                    if (filesToRefresh.Count > 0)
                        await RunScriptDiagnostics(filesToRefresh.ToArray(), eventContext);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Unknown error " + ex.ToString());
            }
        }

        /// <summary>
        /// Returns the project files that are open in the editor, changed file first. Matches by
        /// normalized URI: Workspace.GetFile would load unopened files from disk, and the client's
        /// escaped URIs (file:///c%3A/...) do not match the unescaped ones the project reports.
        /// </summary>
        private List<ScriptFile> GetOpenProjectFilesToRefresh(string projectUri, string changedFileUri)
        {
            string normalizedChangedUri = NormalizeUri(changedFileUri);
            var siblingUris = new HashSet<string>(
                ProjectIntelliSenseService.GetSiblingProjectFileUris(projectUri, changedFileUri).Select(NormalizeUri),
                StringComparer.OrdinalIgnoreCase);

            var filesToRefresh = new List<ScriptFile>();
            var includedUris = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ScriptFile openFile in CurrentWorkspace.GetOpenedFiles())
            {
                if (string.IsNullOrEmpty(openFile?.ClientUri))
                {
                    continue;
                }

                string openUri = NormalizeUri(openFile.ClientUri);
                bool isChangedFile = string.Equals(openUri, normalizedChangedUri, StringComparison.OrdinalIgnoreCase);
                if ((isChangedFile || siblingUris.Contains(openUri)) && includedUris.Add(openUri))
                {
                    if (isChangedFile)
                    {
                        filesToRefresh.Insert(0, openFile);
                    }
                    else
                    {
                        filesToRefresh.Add(openFile);
                    }
                }
            }

            return filesToRefresh;
        }

        /// <summary>
        /// Re-runs diagnostics on the project's files that are open in the editor, for example after the project's
        /// database references changed in its IntelliSense model, so squiggles for names that now resolve (or no
        /// longer resolve) update without waiting for the next edit.
        /// </summary>
        public async Task RefreshOpenProjectFileDiagnosticsAsync(string projectUri)
        {
            if (!CurrentWorkspaceSettings.IsDiagnosticsEnabled)
            {
                return;
            }

            // Excluding the project file itself leaves every script of the project.
            List<ScriptFile> openFiles = GetOpenProjectFilesToRefresh(projectUri, projectUri);
            if (openFiles.Count > 0)
            {
                await RunScriptDiagnostics(openFiles.ToArray(), new HostEventContext(ServiceHostInstance));
            }
        }

        /// <summary>
        /// Sends events through the service host, for work that was not started by a client notification.
        /// </summary>
        private sealed class HostEventContext : EventContext
        {
            private readonly IEventSender eventSender;

            public HostEventContext(IEventSender eventSender)
            {
                this.eventSender = eventSender;
            }

            public override Task SendEvent<TParams>(Hosting.Protocol.Contracts.EventType<TParams> eventType, TParams eventParams) =>
                eventSender.SendEvent(eventType, eventParams);
        }

        /// <summary>
        /// Returns the project URI for a given SQL file URI if the file belongs to a SQL project,
        /// or <c>false</c> if the file should be skipped (not a .sql file, not a project file,
        /// or the URI is the .sqlproj itself).
        /// </summary>
        private bool TryGetProjectUriForSqlFile(string fileUri, out string projectUri)
        {
            projectUri = null;

            if (!string.Equals(Path.GetExtension(fileUri), ".sql", StringComparison.OrdinalIgnoreCase))
                return false;

            ScriptParseInfo parseInfo = GetScriptParseInfo(fileUri, createIfNotExists: false);
            if (parseInfo == null || !parseInfo.IsProject)
                return false;

            string contextKey = parseInfo.ConnectionKey;
            if (contextKey == null || !contextKey.StartsWith(ProjectContextKeyPrefix, StringComparison.Ordinal))
                return false;

            projectUri = contextKey.Substring(ProjectContextKeyPrefix.Length);

            // Skip the .sqlproj URI itself — it is stamped as a project file but must not be fed
            // into TSqlModel.AddOrUpdateObjects.
            if (string.Equals(fileUri, projectUri, StringComparison.OrdinalIgnoreCase))
            {
                projectUri = null;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Handle the rebuild IntelliSense cache notification
        /// </summary>
        /// <param name="rebuildParams">Rebuild params</param>
        /// <param name="eventContext">Event context</param>
        /// <returns>Async task</returns>
        public async Task HandleRebuildIntelliSenseNotification(
            RebuildIntelliSenseParams rebuildParams,
            EventContext eventContext)
        {
            await RunSerializedByUriAsync(
                rebuildParams.OwnerUri,
                () => DoHandleRebuildIntellisenseNotification(rebuildParams, eventContext));
        }

        /// <summary>
        /// Internal method to handle rebuild intellisense notification
        /// </summary>
        /// <param name="rebuildParams">Rebuild params</param>
        /// <param name="eventContext">Event context</param>
        /// <returns>Async task</returns>
        public virtual async Task DoHandleRebuildIntellisenseNotification(RebuildIntelliSenseParams rebuildParams, EventContext eventContext)
        {
            try
            {
                Logger.Verbose("HandleRebuildIntelliSenseNotification");

                // Skip closing this file if the file doesn't exist
                var scriptFile = this.CurrentWorkspace.GetFile(rebuildParams.OwnerUri);
                if (scriptFile == null)
                {
                    return;
                }

                ConnectionInfoBase connInfo;
                ConnectionServiceInstance.TryFindConnection(
                    scriptFile.ClientUri,
                    out connInfo);

                // check that there is an active connection for the current editor
                if (connInfo != null)
                {
                    // Get the current ScriptInfo if one exists so we can lock it while we're rebuilding the cache
                    ScriptParseInfo scriptInfo = GetScriptParseInfo(connInfo.OwnerUri, createIfNotExists: false);
                    if (scriptInfo != null && scriptInfo.IsConnected &&
                        await scriptInfo.BuildingMetadataLock.TryEnterAsync(TSqlLanguageService.OnConnectionWaitTimeout))
                    {
                        try
                        {
                            try
                            {
                                await this.BindingQueue.AddConnectionContextAsync(connInfo, featureName: Constants.LanguageServiceFeature, overwrite: true);
                                RemoveScriptParseInfo(rebuildParams.OwnerUri);
                            }
                            finally
                            {
                                // Released before the metadata rebuild below, which takes the document's lock itself.
                                scriptInfo.BuildingMetadataLock.Exit();
                            }

                            await UpdateLanguageServiceOnConnection(connInfo);
                        }
                        catch (Exception ex)
                        {
                            Logger.Error("Unknown error " + ex.ToString());
                        }

                        // if not in the preview window and diagnostics are enabled then run diagnostics
                        if (!IsPreviewWindow(scriptFile)
                            && CurrentWorkspaceSettings.IsDiagnosticsEnabled)
                        {
                            await RunScriptDiagnostics(
                                                new ScriptFile[] { scriptFile },
                                                eventContext);
                        }

                        // Send a notification to signal that autocomplete is ready
                        await ServiceHostInstance.SendEvent(IntelliSenseReadyNotification.Type, new IntelliSenseReadyParams() { OwnerUri = connInfo.OwnerUri });
                    }
                    else
                    {
                        // Send a notification to signal that autocomplete is ready
                        await ServiceHostInstance.SendEvent(IntelliSenseReadyNotification.Type, new IntelliSenseReadyParams() { OwnerUri = rebuildParams.OwnerUri });
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Unknown error " + ex.ToString());
                await ServiceHostInstance.SendEvent(IntelliSenseReadyNotification.Type, new IntelliSenseReadyParams() { OwnerUri = rebuildParams.OwnerUri });
            }
        }

        /// <summary>
        /// Handle the file configuration change notification
        /// </summary>
        /// <param name="newSettings"></param>
        /// <param name="oldSettings"></param>
        /// <param name="eventContext"></param>
        public async Task HandleDidChangeConfigurationNotification(
            ILanguageServiceSettings newSettings,
            ILanguageServiceSettings oldSettings,
            EventContext eventContext)
        {
            try
            {
                bool oldEnableIntelliSense = oldSettings.IsIntelliSenseEnabled;
                bool oldAlwaysEncryptedParameterizationEnabled = oldSettings.IsAlwaysEncryptedParameterizationEnabled;
                bool? oldEnableDiagnostics = oldSettings.IsErrorCheckingEnabled;

                // update the current settings to reflect any changes
                CurrentWorkspaceSettings.UpdateFrom(newSettings);

                // if script analysis settings have changed we need to clear the current diagnostic markers
                if (oldEnableIntelliSense != newSettings.IsIntelliSenseEnabled
                    || oldEnableDiagnostics != newSettings.IsErrorCheckingEnabled
                    || oldAlwaysEncryptedParameterizationEnabled != newSettings.IsAlwaysEncryptedParameterizationEnabled)
                {
                    // if the user just turned off diagnostics then send an event to clear the error markers
                    if (!newSettings.IsDiagnosticsEnabled)
                    {
                        foreach (var scriptFile in CurrentWorkspace.GetOpenedFiles())
                        {
                            await DiagnosticsHelper.ClearScriptDiagnostics(scriptFile.ClientUri, eventContext);
                        }
                    }
                    // otherwise rerun diagnostic analysis on all opened SQL files
                    else
                    {
                        await RunScriptDiagnostics(CurrentWorkspace.GetOpenedFiles(), eventContext);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Unknown error " + ex.ToString());
                // TODO: need mechanism return errors from event handlers
            }
        }

        /// <summary>
        /// Handles language flavor changes by disabling intellisense on a file if it does not match the specific
        /// "MSSQL" language flavor returned by our service
        /// </summary>
        /// <param name="info"></param>
        public async Task HandleDidChangeLanguageFlavorNotification(
            LanguageFlavorChangeParams changeParams,
            EventContext eventContext)
        {
            try
            {
                Validate.IsNotNull(nameof(changeParams), changeParams);
                Validate.IsNotNull(nameof(changeParams), changeParams.Uri);
                await RunSerializedByUriAsync(
                    changeParams.Uri,
                    () => DoHandleDidChangeLanguageFlavorNotification(changeParams, eventContext));
            }
            catch (Exception ex)
            {
                Logger.Error("Unknown error " + ex.ToString());
                // TODO: need mechanism return errors from event handlers
            }
        }

        private async Task DoHandleDidChangeLanguageFlavorNotification(
            LanguageFlavorChangeParams changeParams,
            EventContext eventContext)
        {
            bool batchSeparatorChanged = UpdateBatchSeparator(changeParams.Uri, changeParams.BatchSeparator);
            bool shouldBlock = false;
            if (SQL_LANG.Equals(changeParams.Language, StringComparison.OrdinalIgnoreCase))
            {
                shouldBlock = !ServiceHostInstance.ProviderName.Equals(changeParams.Flavor, StringComparison.OrdinalIgnoreCase);
            }
            if (SQL_CMD_LANG.Equals(changeParams.Language, StringComparison.OrdinalIgnoreCase))
            {
                shouldBlock = true; // the provider will continue to be mssql
            }
            if (shouldBlock)
            {
                this.nonMssqlUriMap.AddOrUpdate(changeParams.Uri, true, (k, oldValue) => true);
                if (CurrentWorkspace.ContainsFile(changeParams.Uri))
                {
                    await DiagnosticsHelper.ClearScriptDiagnostics(changeParams.Uri, eventContext);
                }
            }
            else
            {
                bool wasBlocked = this.nonMssqlUriMap.TryRemove(changeParams.Uri, out _);
                if (batchSeparatorChanged && !wasBlocked)
                {
                    ScriptFile scriptFile = CurrentWorkspace.GetFile(changeParams.Uri);
                    if (scriptFile != null && CurrentWorkspaceSettings.IsDiagnosticsEnabled)
                    {
                        await RunScriptDiagnostics(new[] { scriptFile }, eventContext);
                    }
                }
                else
                {
                    // should rebuild intellisense when re-considering as sql
                    RebuildIntelliSenseParams param = new RebuildIntelliSenseParams { OwnerUri = changeParams.Uri };
                    await DoHandleRebuildIntellisenseNotification(param, eventContext);
                }
            }
        }

        private bool UpdateBatchSeparator(string uri, string? batchSeparator)
        {
            string normalizedUri = NormalizeUri(uri);
            if (string.IsNullOrEmpty(batchSeparator))
            {
                if (!batchSeparatorByUri.TryRemove(normalizedUri, out _))
                {
                    return false;
                }

                InvalidateParseResult(normalizedUri);
                return true;
            }

            if (batchSeparatorByUri.TryGetValue(normalizedUri, out string currentBatchSeparator)
                && string.Equals(currentBatchSeparator, batchSeparator, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            batchSeparatorByUri[normalizedUri] = batchSeparator;
            InvalidateParseResult(normalizedUri);
            return true;
        }

        private void InvalidateParseResult(string uri)
        {
            ScriptParseInfo parseInfo = GetScriptParseInfo(uri, createIfNotExists: false);
            if (parseInfo != null)
            {
                parseInfo.ParseResult = null;
            }
        }

        private async Task RunSerializedByUriAsync(string uri, Func<Task> operation)
        {
            if (string.IsNullOrWhiteSpace(uri))
            {
                await operation();
                return;
            }

            AsyncLock uriLock = uriAsyncLocks.GetOrAdd(uri, _ => new AsyncLock());
            using (await uriLock.LockAsync())
            {
                await operation();
            }
        }

        #endregion


        #region "AutoComplete Provider methods"

        /// <summary>
        /// Remove a reference to an autocomplete cache from a URI. If
        /// it is the last URI connected to a particular connection,
        /// then remove the cache.
        /// </summary>
        public Task RemoveAutoCompleteCacheUriReference(IConnectionSummary summary, string ownerUri)
        {
            RemoveScriptParseInfo(ownerUri);

            // currently this method is disabled, but we need to reimplement now that the
            // implementation of the 'cache' has changed.
            return Task.CompletedTask;
        }

        /// <summary>
        /// Parses the SQL text and binds it to the SMO metadata provider if connected
        /// </summary>
        /// <param name="scriptFile">The current document and its SQL text.</param>
        /// <param name="connInfo">Connection information used for metadata binding.</param>
        /// <returns>The ParseResult instance returned from SQL Parser</returns>
        public Task<ParseResult> ParseAndBind(ScriptFile scriptFile, ConnectionInfoBase connInfo)
        {
            Logger.Verbose($"ParseAndBind - {scriptFile}");
            // get or create the current parse info object
            ScriptParseInfo parseInfo = GetScriptParseInfo(scriptFile.ClientUri, createIfNotExists: true);

            return Task.Run(async () =>
            {
                if (await parseInfo.BuildingMetadataLock.TryEnterAsync(ConnectedBindingQueue.BindingTimeout))
                {
                    try
                    {
                        // Files with a binding context of LiveConnection or Project use the binding queue.
                        // BindingContextKind.None means there is no binding context available.
                        // A ConnectionKey is still required because binding operations are queued through it.
                        bool hasBindingContext = (parseInfo.IsConnected || parseInfo.IsProject) && parseInfo.ConnectionKey != null;

                        if (!hasBindingContext)
                        {
                            ParseResult syntaxOnlyParseResult = await TryIncrementalParseAsync(
                                scriptFile.Contents,
                                parseInfo.ParseResult,
                                GetParseOptionsForDocument(scriptFile.ClientUri, this.DefaultParseOptions));
                            if (syntaxOnlyParseResult != null)
                            {
                                parseInfo.ParseResult = syntaxOnlyParseResult;
                                Logger.Verbose($"ParseAndBind: parsed '{scriptFile.ClientUri}' without a binding context (syntax-only, no metadata binding)");
                            }
                            else
                            {
                                parseInfo.ParseResult = null;
                            }
                        }
                        else
                        {
                            QueueItem queueItem = await this.BindingQueue.QueueBindingOperationAsync(
                                key: parseInfo.ConnectionKey,
                                bindingTimeout: ConnectedBindingQueue.BindingTimeout,
                                bindOperationAsync: async (bindingContext, cancelToken) =>
                                {
                                    try
                                    {
                                        ParseResult parseResult = await TryIncrementalParseAsync(
                                            scriptFile.Contents,
                                            parseInfo.ParseResult,
                                            GetParseOptionsForDocument(scriptFile.ClientUri, bindingContext.ParseOptions));
                                        if (parseResult == null)
                                        {
                                            parseInfo.ParseResult = null;
                                            return null;
                                        }

                                        parseInfo.ParseResult = parseResult;

                                        List<ParseResult> parseResults = new List<ParseResult>();
                                        parseResults.Add(parseResult);
                                        if ((bindingContext.IsConnected || (bindingContext is ConnectedBindingContext cbc2 && cbc2.IsProjectContext)) && bindingContext.Binder != null)
                                        {
                                            // A project's binder only knows the project's database, even when the file is
                                            // also connected to a server
                                            string dbName = bindingContext is ConnectedBindingContext { IsProjectContext: true }
                                                ? parseInfo.ProjectDatabaseName
                                                : connInfo?.ConnectionDetails?.DatabaseName ?? parseInfo.ProjectDatabaseName;
                                            bindingContext.Binder.Bind(
                                                parseResults,
                                                dbName,
                                                BindMode.Batch);
                                            Logger.Verbose($"ParseAndBind: bound parse result for '{scriptFile.ClientUri}' against database '{dbName}' using connection key '{parseInfo.ConnectionKey}'");
                                        }
                                    }
                                    catch (ConnectionException ex)
                                    {
                                        // Recoverable: the parse result is still returned; only metadata binding was skipped.
                                        Logger.Warning($"ParseAndBind: connection error while binding '{scriptFile.ClientUri}': {ex}");
                                    }
                                    catch (SqlParserInternalBinderError ex)
                                    {
                                        // Recoverable: the parse result is still returned; only metadata binding was skipped.
                                        Logger.Warning($"ParseAndBind: internal binder error while binding '{scriptFile.ClientUri}': {ex}");
                                    }
                                    catch (Exception ex)
                                    {
                                        Logger.Error($"ParseAndBind: unexpected error while parsing/binding '{scriptFile.ClientUri}': {ex}");
                                    }

                                    return null;
                                });

                            if (!queueItem.WasExecuted || queueItem.TimedOut)
                            {
                                Logger.Verbose($"ParseAndBind: binding queue did not complete the parse for '{scriptFile.ClientUri}'");
                                return null;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // reset the parse result to do a full parse next time
                        parseInfo.ParseResult = null;
                        Logger.Error($"ParseAndBind: unexpected error parsing '{scriptFile.ClientUri}': {ex}");
                    }
                    finally
                    {
                        parseInfo.BuildingMetadataLock.Exit();
                    }
                }
                else
                {
                    Logger.Warning($"ParseAndBind: timed out waiting for the binding metadata lock for '{scriptFile.ClientUri}'");
                    return null;
                }

                return parseInfo.ParseResult;
            });
        }

        /// <summary>
        /// Runs parse on a separate thread to avoid blocking and crashing the main thread if the parser
        /// hangs or crashes.
        /// </summary>
        /// <returns>The parse result, or null if the parse failed.</returns>
        private async Task<ParseResult> TryIncrementalParseAsync(
            string sqlText,
            ParseResult previousParseResult,
            ParseOptions parseOptions)
        {
            var completion = new TaskCompletionSource<ParseResult>(TaskCreationOptions.RunContinuationsAsynchronously);

            Thread parseThread = this.CreateParseThread(() =>
            {
                try
                {
                    completion.SetResult(this.IncrementalParse(sqlText, previousParseResult, parseOptions));
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
            });

            parseThread.Start();

            try
            {
                ParseResult incrementalParseResult = await completion.Task;
                if (incrementalParseResult == null)
                {
                    Logger.Warning("Parser returned a null ParseResult.");
                }

                return incrementalParseResult;
            }
            catch (Exception parseException)
            {
                // Recoverable: caller resets ParseResult and performs a full parse on the next pass.
                Logger.Warning($"An unexpected error occurred while parsing: {parseException}");
                return null;
            }
        }

        internal virtual ParseResult IncrementalParse(
            string sqlText,
            ParseResult previousParseResult,
            ParseOptions parseOptions)
        {
            return Parser.IncrementalParse(sqlText, previousParseResult, parseOptions);
        }

        internal virtual Thread CreateParseThread(ThreadStart threadStart)
        {
            Thread thread = new Thread(threadStart, ParseThreadStackSize);
            thread.IsBackground = true;
            return thread;
        }

        /// <summary>
        /// Gets the parser-recognized matching token pair at a document position.
        /// </summary>
        /// <param name="uri">The URI of the open document.</param>
        /// <param name="position">The zero-based document position to examine.</param>
        /// <param name="cancellationToken">A token for cancelling the operation.</param>
        /// <returns>The matching token ranges, or <c>null</c> when no pair is found.</returns>
        public async Task<MatchingPairResult> GetMatchingPairAsync(
            string uri,
            Position position,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(uri) || position == null)
            {
                return null;
            }

            ScriptFile scriptFile = CurrentWorkspace.GetFile(uri);
            if (scriptFile == null)
            {
                return null;
            }

            ScriptParseInfo parseInfo = GetScriptParseInfo(uri, createIfNotExists: true);
            cancellationToken.ThrowIfCancellationRequested();
            if (RequiresReparse(parseInfo, scriptFile))
            {
                ConnectionInfoBase connectionInfo = null;
                connectionService?.TryFindConnection(uri, out connectionInfo);
                ParseResult parseResult = await ParseAndBind(scriptFile, connectionInfo).ConfigureAwait(false);
                if (parseResult == null)
                {
                    return null;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (!await parseInfo.BuildingMetadataLock.TryEnterAsync(ConnectedBindingQueue.BindingTimeout))
            {
                return null;
            }

            try
            {
                if (RequiresReparse(parseInfo, scriptFile))
                {
                    return null;
                }

                PairMatch pairMatch = Resolver.FindPairMatch(
                    parseInfo.ParseResult,
                    position.Line + 1,
                    position.Character + 1);
                if (pairMatch == null)
                {
                    return null;
                }

                return new MatchingPairResult
                {
                    LeftRange = ToRange(pairMatch.StartToken.StartLocation, pairMatch.StartToken.EndLocation),
                    RightRange = ToRange(pairMatch.EndToken.StartLocation, pairMatch.EndToken.EndLocation),
                };
            }
            finally
            {
                parseInfo.BuildingMetadataLock.Exit();
            }
        }

        private static Range ToRange(
            Microsoft.SqlServer.Management.SqlParser.Parser.Location start,
            Microsoft.SqlServer.Management.SqlParser.Parser.Location end)
        {
            return new Range
            {
                Start = new Position
                {
                    Line = start.LineNumber - 1,
                    Character = start.ColumnNumber - 1,
                },
                End = new Position
                {
                    Line = end.LineNumber - 1,
                    Character = end.ColumnNumber - 1,
                },
            };
        }

        /// <summary>
        /// Runs UpdateLanguageServiceOnConnection as a background task
        /// </summary>
        /// <param name="info">Connection Info</param>
        /// <returns></returns>
        public Task StartUpdateLanguageServiceOnConnection(ConnectionInfoBase info)
        {
            // Start task asynchronously without blocking main thread - this is by design.
            // Explanation: STS message queues are single-threaded queues, which should be unblocked as soon as possible.
            // All Long-running tasks should be performed in a non-blocking background task, and results should be sent when ready.
            Task.Factory.StartNew(() => UpdateLanguageServiceOnConnection(info));
            return Task.CompletedTask;
        }

        /// <summary>
        /// Starts a Task to update the autocomplete metadata provider when the user connects to a database
        /// </summary>
        /// <param name="info"></param>
        public async Task UpdateLanguageServiceOnConnection(ConnectionInfoBase info)
        {
            // Clients show "Updating IntelliSense" for a connection until they receive intelliSense/ready for it,
            // so every path through this method sends it, including the ones that skip IntelliSense setup.

            // Project files always retain their Project context — a server connection must not
            // overwrite it and redirect the file to the SMO binder. Checked first so this also holds
            // for dedicated admin connections.
            if (GetScriptParseInfo(info.OwnerUri, createIfNotExists: false)?.IsProject == true)
            {
                Logger.Information($"UpdateLanguageServiceOnConnection: skipping '{info.OwnerUri}' - file already has a SQL project binding context");

                // The file's IntelliSense comes from its project, which is ready: files are only stamped
                // with the project context once the project's model is published.
                await ServiceHostInstance.SendEvent(IntelliSenseReadyNotification.Type, new IntelliSenseReadyParams() { OwnerUri = info.OwnerUri });
                return;
            }

            if (ConnectionStringHelper.IsDedicatedAdminConnection(info.ConnectionDetails, ConnectionServiceInstance.EnableSqlAuthenticationProvider, !ConnectionServiceInstance.EnableGlobalConnectionPooling))
            {
                // Intellisense cannot be run on these connections as only 1 SqlConnection can be opened on them at a time
                Logger.Information($"UpdateLanguageServiceOnConnection: skipping '{info.OwnerUri}' - IntelliSense is not supported on dedicated admin connections");
                await ServiceHostInstance.SendEvent(IntelliSenseReadyNotification.Type, new IntelliSenseReadyParams() { OwnerUri = info.OwnerUri });
                return;
            }

            ScriptParseInfo scriptInfo = GetScriptParseInfo(info.OwnerUri, createIfNotExists: true);

            if (await scriptInfo.BuildingMetadataLock.TryEnterAsync(TSqlLanguageService.OnConnectionWaitTimeout))
            {
                try
                {
                    scriptInfo.ConnectionKey = await this.BindingQueue.AddConnectionContextAsync(info, Constants.LanguageServiceFeature);
                    scriptInfo.BindingContextKind = this.BindingQueue.IsBindingContextConnected(scriptInfo.ConnectionKey)
                        ? BindingContextKindEnum.LiveConnection
                        : BindingContextKindEnum.None;
                }
                catch (Exception ex)
                {
                    Logger.Error($"UpdateLanguageServiceOnConnection: failed setting up binding for '{info.OwnerUri}': {ex}");
                    scriptInfo.BindingContextKind = BindingContextKindEnum.None;
                }
                finally
                {
                    // Set Metadata Build event to Signal state.
                    // (Tell Language Service that I am ready with Metadata Provider Object)
                    scriptInfo.BuildingMetadataLock.Exit();
                }
            }
            await PrepopulateCommonMetadata(info, scriptInfo, this.BindingQueue).ContinueWith(async _ =>
            {
                // Send a notification to signal that autocomplete is ready
                await ServiceHostInstance.SendEvent(IntelliSenseReadyNotification.Type, new IntelliSenseReadyParams() { OwnerUri = info.OwnerUri });
            });
        }

        /// <summary>
        /// Registers an offline binding context for a SQL project (no server connection required).
        /// </summary>
        /// <returns>
        /// True when the binding context is registered and the .sqlproj and every project file are stamped.
        /// A failure to send the ready notification is logged but doesn't count as a failure.
        /// </returns>
        public async Task<bool> UpdateLanguageServiceOnProjectOpen(
            string projectUri,
            Microsoft.SqlServer.Management.SqlParser.MetadataProvider.IMetadataProvider metadataProvider,
            Microsoft.SqlServer.Management.SqlParser.Parser.ParseOptions parseOptions,
            string databaseName,
            IEnumerable<string> fileUris = null)
        {
            try
            {
                string contextKey = $"{ProjectContextKeyPrefix}{projectUri}";
                var binder = Microsoft.SqlServer.Management.SqlParser.Binder.BinderProvider.CreateBinder(metadataProvider);

                // Register the binding context with MetadataProvider FIRST, before stamping any files.
                // This ensures no file can be routed to an empty context.
                this.BindingQueue.AddProjectContext(contextKey, binder, parseOptions, metadataProvider);

                // Stamp the .sqlproj URI itself
                ScriptParseInfo scriptInfo = GetScriptParseInfo(projectUri, createIfNotExists: true);
                if (!await scriptInfo.BuildingMetadataLock.TryEnterAsync(TSqlLanguageService.OnConnectionWaitTimeout))
                {
                    Logger.Error($"Timed out stamping {projectUri} with its project context");
                    return false;
                }

                try
                {
                    scriptInfo.ConnectionKey = contextKey;
                    scriptInfo.BindingContextKind = BindingContextKindEnum.Project;
                    scriptInfo.ProjectDatabaseName = databaseName;
                }
                finally
                {
                    scriptInfo.BuildingMetadataLock.Exit();
                }

                // Stamp all .sql files with project context (IsProject == true)
                if (fileUris != null && !InitializeProjectFileContexts(fileUris, contextKey, databaseName))
                {
                    Logger.Error($"Timed out stamping one or more files with the project context for {projectUri}");
                    return false;
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Failed to set up project IntelliSense for {projectUri}: {ex}");
                return false;
            }

            try
            {
                await ServiceHostInstance.SendEvent(IntelliSenseReadyNotification.Type, new IntelliSenseReadyParams() { OwnerUri = projectUri });
            }
            catch (Exception ex)
            {
                Logger.Error($"Failed to send IntelliSense ready notification for {projectUri}: {ex}");
            }

            Logger.Information($"UpdateLanguageServiceOnProjectOpen: offline IntelliSense ready for project '{projectUri}' (database: '{databaseName}')");
            return true;
        }

        /// <summary>
        /// Stamps the project ConnectionKey and BindingContextKindEnum.Project onto every .sql file in the project.
        /// Must only be called AFTER AddProjectContext has registered the binding context, so that
        /// any request that arrives immediately after stamping finds a ready context with MetadataProvider set.
        /// </summary>
        /// <returns>True when every file was stamped; false when a file's lock timed out and it was skipped.</returns>
        public bool InitializeProjectFileContexts(IEnumerable<string> fileUris, string contextKey, string databaseName)
        {
            bool allStamped = true;
            foreach (string fileUri in fileUris)
            {
                ScriptParseInfo scriptInfo = GetScriptParseInfo(fileUri, createIfNotExists: true);
                if (scriptInfo.BuildingMetadataLock.TryEnter(TSqlLanguageService.OnConnectionWaitTimeout))
                {
                    try
                    {
                        scriptInfo.ConnectionKey = contextKey;
                        scriptInfo.BindingContextKind = BindingContextKindEnum.Project;
                        scriptInfo.ProjectDatabaseName = databaseName;
                    }
                    finally
                    {
                        scriptInfo.BuildingMetadataLock.Exit();
                    }
                }
                else
                {
                    allStamped = false;
                }
            }
            return allStamped;
        }

        /// <summary>
        /// Tears down the IntelliSense binding context for a closed SQL project.
        /// Removes the binding context from the queue (releasing the MetadataProvider reference)
        /// and removes ScriptParseInfo entries for all project files and the .sqlproj itself.
        /// </summary>
        public void TearDownProjectContext(string projectUri, string contextKey, IEnumerable<string> fileUris)
        {
            this.BindingQueue.RemoveProjectContext(contextKey);

            RemoveScriptParseInfo(projectUri);

            if (fileUris != null)
            {
                foreach (string fileUri in fileUris)
                {
                    RemoveScriptParseInfo(fileUri);
                }
            }
        }

        /// <summary>
        /// Preinitialize the parser and binder with common metadata.
        /// This should front load the long binding wait to the time the
        /// connection is established.  Once this is completed other binding
        /// requests should be faster.
        /// </summary>
        /// <param name="info"></param>
        /// <param name="scriptInfo"></param>
        internal async Task PrepopulateCommonMetadata(
            ConnectionInfoBase info,
            ScriptParseInfo scriptInfo,
            ConnectedBindingQueue bindingQueue)
        {
            if (scriptInfo.IsConnected)
            {
                var fileUri = info.OwnerUri;
                var scriptFile = CurrentWorkspace.GetFile(fileUri);
                if (scriptFile == null)
                {
                    return;
                }

                await ParseAndBind(scriptFile, info).ContinueWith(async t =>
                {
                    if (await scriptInfo.BuildingMetadataLock.TryEnterAsync(TSqlLanguageService.OnConnectionWaitTimeout))
                    {
                        try
                        {
                            await bindingQueue.QueueBindingOperationAsync(
                                key: scriptInfo.ConnectionKey,
                                bindingTimeout: PrepopulateBindTimeout,
                                waitForLockTimeout: PrepopulateBindTimeout,
                                bindOperation: (bindingContext, cancelToken) =>
                                {
                                    // parse a simple statement that returns common metadata
                                    ParseResult parseResult = Parser.Parse(
                                        "select ",
                                        bindingContext.ParseOptions);
                                    if (bindingContext.IsConnected && bindingContext.Binder != null)
                                    {
                                        List<ParseResult> parseResults = new List<ParseResult>();
                                        parseResults.Add(parseResult);
                                        bindingContext.Binder.Bind(
                                            parseResults,
                                            info.ConnectionDetails.DatabaseName,
                                            BindMode.Batch);

                                        // get the completion list from SQL Parser
                                        var suggestions = Resolver.FindCompletions(
                                            parseResult, 1, 8,
                                            bindingContext.MetadataDisplayInfoProvider);

                                        // this forces lazy evaluation of the suggestion metadata
                                        AutoCompleteHelper.ConvertDeclarationsToCompletionItems(suggestions, 1, 8, 8);

                                        parseResult = Parser.Parse(
                                            "exec ",
                                            bindingContext.ParseOptions);

                                        parseResults = new List<ParseResult>();
                                        parseResults.Add(parseResult);
                                        bindingContext.Binder.Bind(
                                            parseResults,
                                            info.ConnectionDetails.DatabaseName,
                                            BindMode.Batch);

                                        // get the completion list from SQL Parser
                                        suggestions = Resolver.FindCompletions(
                                            parseResult, 1, 6,
                                            bindingContext.MetadataDisplayInfoProvider);

                                        // this forces lazy evaluation of the suggestion metadata
                                        AutoCompleteHelper.ConvertDeclarationsToCompletionItems(suggestions, 1, 6, 6);
                                    }
                                    return null;
                                });
                        }
                        catch (Exception ex)
                        {
                            Logger.Error("Exception in PrepopulateCommonMetadata " + ex.ToString());
                        }
                        finally
                        {
                            scriptInfo.BuildingMetadataLock.Exit();
                        }
                    }
                }).Unwrap();
            }
        }

        private bool ShouldSkipNonMssqlFile(TextDocumentPosition textDocPosition)
        {
            return ShouldSkipNonMssqlFile(textDocPosition.TextDocument.Uri);
        }

        private bool ShouldSkipNonMssqlFile(ScriptFile scriptFile)
        {
            return ShouldSkipNonMssqlFile(scriptFile.ClientUri);
        }

        /// <summary>
        /// Checks if a given URI is not an MSSQL file. Only files explicitly excluded by a language flavor change
        /// notification will be treated as skippable
        /// </summary>
        public virtual bool ShouldSkipNonMssqlFile(string uri)
        {
            bool isNonMssql = false;
            nonMssqlUriMap.TryGetValue(uri, out isNonMssql);
            return isNonMssql;
        }

        /// <summary>
        /// Determines whether intellisense should be skipped for a document.
        /// If IntelliSense is disabled or it's a non-MSSQL doc this will be skipped
        /// </summary>
        private bool ShouldSkipIntellisense(string uri)
        {
            return !CurrentWorkspaceSettings.IsSuggestionsEnabled
                || ShouldSkipNonMssqlFile(uri);
        }

        /// <summary>
        /// Determines whether a reparse and bind is required to provide autocomplete
        /// </summary>
        /// <param name="info"></param>
        private bool RequiresReparse(ScriptParseInfo info, ScriptFile scriptFile)
        {
            if (info.ParseResult == null)
            {
                return true;
            }

            string prevSqlText = info.ParseResult.Script.Sql;
            string currentSqlText = scriptFile.Contents;

            return prevSqlText.Length != currentSqlText.Length
                || !string.Equals(prevSqlText, currentSqlText);
        }

        /// <summary>
        /// Resolves the details and documentation for a completion item
        /// </summary>
        /// <param name="completionItem"></param>
        internal virtual async Task<CompletionItem> ResolveCompletionItem(CompletionItem completionItem)
        {
            var scriptParseInfo = currentCompletionParseInfo;
            if (scriptParseInfo != null && scriptParseInfo.CurrentSuggestions != null)
            {
                if (scriptParseInfo.BuildingMetadataLock.TryEnter())
                {
                    try
                    {
                        await this.BindingQueue.QueueBindingOperationAsync(
                            key: scriptParseInfo.ConnectionKey,
                            bindingTimeout: ConnectedBindingQueue.BindingTimeout,
                            bindOperation: (bindingContext, cancelToken) =>
                            {
                                foreach (var suggestion in scriptParseInfo.CurrentSuggestions)
                                {
                                    if (string.Equals(suggestion.Title, completionItem.Label))
                                    {
                                        completionItem.Detail = suggestion.DatabaseQualifiedName;
                                        completionItem.Documentation = suggestion.Description;
                                        break;
                                    }
                                }
                                return completionItem;
                            });
                    }
                    catch (Exception ex)
                    {
                        // if any exceptions are raised looking up extended completion metadata
                        // then just return the original completion item
                        Logger.Error("Exception in ResolveCompletionItem " + ex.ToString());
                    }
                    finally
                    {
                        scriptParseInfo.BuildingMetadataLock.Exit();
                    }
                }
            }


            return completionItem;
        }


        /// <summary>
        /// Queue a task to the binding queue (server-connected path only).
        /// For project files use <see cref="QueueProjectTask"/> instead.
        /// </summary>
        /// <param name="textDocumentPosition"></param>
        /// <param name="scriptParseInfo"></param>
        /// <param name="connectionInfo"></param>
        /// <param name="scriptFile"></param>
        /// <param name="tokenText"></param>
        /// <returns> Returns the result of the task as a DefinitionResult </returns>
        private async Task<DefinitionResult> QueueTask(TextDocumentPosition textDocumentPosition, ScriptParseInfo scriptParseInfo,
                                            ConnectionInfoBase connInfo, ScriptFile scriptFile, string tokenText)
        {
            // Queue the task with the binding queue
            QueueItem queueItem = await this.BindingQueue.QueueBindingOperationAsync(
                key: scriptParseInfo.ConnectionKey,
                bindingTimeout: TSqlLanguageService.PeekDefinitionTimeout,
                bindOperation: (bindingContext, cancelToken) =>
                {
                    // Project contexts do not have a server connection; only SMO-connected contexts can script objects.
                    if (bindingContext.ServerConnection == null)
                    {
                        return new DefinitionResult
                        {
                            IsErrorResult = true,
                            Message = SR.PeekDefinitionNotConnectedError,
                            Locations = null
                        };
                    }

                    Sql4PartIdentifier identifier = this.GetFullIdentifier(scriptParseInfo, textDocumentPosition.Position);

                    // Script object using SMO
                    Scripter scripter = new Scripter(
                        bindingContext.ServerConnection,
                        connInfo,
                        enableSqlAuthenticationProvider: ConnectionServiceInstance.EnableSqlAuthenticationProvider,
                        enableGlobalConnectionPooling: ConnectionServiceInstance.EnableGlobalConnectionPooling);
                    return scripter.GetScript(
                        scriptParseInfo.ParseResult,
                        textDocumentPosition.Position,
                        bindingContext.MetadataDisplayInfoProvider,
                        identifier);
                },
                timeoutOperation: (bindingContext) =>
                {
                    // return error result
                    return new DefinitionResult
                    {
                        IsErrorResult = true,
                        Message = SR.PeekDefinitionTimedoutError,
                        Locations = null
                    };
                },
                errorHandler: ex =>
                {
                    // return error result
                    return new DefinitionResult
                    {
                        IsErrorResult = true,
                        Message = ex.Message,
                        Locations = null
                    };
                });

            var result = queueItem.GetResultAsT<DefinitionResult>();
            return result;
        }

        #region Rename Refactor

        // Rename / Find-All-References support for SQL project files.
        //
        // The feature splits into two concerns:
        //   1. DacFx answers the semantic question "which files reference this object?" via the
        //      dependency graph exposed by TSqlModelMetadataProvider.
        //   2. ScriptDom answers the syntactic question "where, exactly, does the name appear in
        //      each file?" by walking a real T-SQL abstract syntax tree.
        //
        // The ScriptDom parsing/visitor logic lives in RenameScriptDomHelper; the request handlers
        // below stay here because they need the LanguageService workspace and binding state.

        /// <summary>
        /// Core resolution logic for <see cref="HandleReferencesRequest"/> and
        /// <see cref="HandleSqlRenameRequest"/>.  Resolves every <see cref="Location"/> in the
        /// project that matches the symbol at the given cursor position.
        /// Returns <c>null</c> when IntelliSense is disabled, the file is not found, or it is not a
        /// project file.  Returns an empty array when the symbol could not be resolved.
        /// </summary>
        /// <param name="qualifiedNameOut">The resolved schema-qualified name (e.g. "dbo.Customers") used for refactorlog lookup; null on failure.</param>
        /// <param name="providerOut">The <see cref="TSqlModelMetadataProvider"/> resolved for the project; null on failure.</param>
        /// <param name="tokenTextOut">The bare (unbracketed) token text at the cursor; null on failure.</param>
        /// <param name="isAmbiguousColumnOut">
        /// <c>true</c> when rename can't change just the one object: the name is a column that several
        /// tables share and the file does not single one out (the returned locations then cover every
        /// same-named column), an unqualified name is both an object and a column the file uses, or a
        /// file with locations also uses something else with that name.
        /// </param>
        internal Location[] FindProjectSymbolLocations(
            string fileUri, int line0, int col0,
            out string qualifiedNameOut,
            out TSqlModelMetadataProvider providerOut,
            out string tokenTextOut,
            out bool isAmbiguousColumnOut)
        {
            qualifiedNameOut = null;
            providerOut = null;
            tokenTextOut = null;
            isAmbiguousColumnOut = false;

            if (ShouldSkipIntellisense(fileUri))
                return null;

            var scriptFile = CurrentWorkspace.GetFile(fileUri);
            if (scriptFile == null)
                return null;

            ScriptParseInfo scriptParseInfo = GetScriptParseInfo(scriptFile.ClientUri);
            if (scriptParseInfo == null || !scriptParseInfo.IsProject)
                return null;

            // Resolve the project URI from the context key so we can access the provider directly.
            // Going through the binding queue would cause empty results when a concurrent save
            // (which calls AddProjectContext and rebuilds the context) holds the binding lock.
            string contextKey = scriptParseInfo.ConnectionKey;
            string projectUri = (contextKey != null && contextKey.StartsWith(ProjectContextKeyPrefix, StringComparison.Ordinal))
                ? contextKey.Substring(ProjectContextKeyPrefix.Length)
                : null;

            if (projectUri == null ||
                !this.BindingQueue.BindingContextMap.TryGetValue(contextKey, out var bindCtx) ||
                bindCtx is not ConnectedBindingContext connBindCtx ||
                connBindCtx.MetadataProvider is not TSqlModelMetadataProvider provider)
                return Array.Empty<Location>();

            // Step 1+2: resolve the clicked name (and any schema-qualified prefix) from the editor
            // buffer using the ScriptDom token stream.
            if (!RenameScriptDomHelper.TryResolveCursorName(scriptFile.Contents, line0, col0, out string tokenText, out string qualifiedName)
                || string.IsNullOrWhiteSpace(tokenText))
                return Array.Empty<Location>();
            bool cursorNameIsQualified = qualifiedName != null;

            // Normalize schema-qualified names: strip leading db-prefix segments until
            // the model recognises the name (handles 3-part names like MyDb.dbo.Customers → dbo.Customers).
            // CanResolveName matches both top-level objects and columns, so a column reference
            // such as dbo.Table.Column is preserved instead of being stripped away.
            if (qualifiedName != null)
            {
                string normalized = qualifiedName;
                while (!string.IsNullOrEmpty(normalized) && !provider.CanResolveName(normalized))
                {
                    int dot = normalized.IndexOf('.');
                    if (dot < 0) { normalized = null; break; }
                    normalized = normalized.Substring(dot + 1);
                }
                qualifiedName = string.IsNullOrEmpty(normalized) ? null : normalized;
            }

            // Fallback: for unqualified or unresolved names, look up directly in the DacFx
            // model by the last name part. This works for project contexts where
            // MetadataDisplayInfoProvider is not available (FindCompletions would return nothing).
            if (qualifiedName == null)
            {
                // A name read after a qualifier that didn't resolve, such as b.Status with b an alias
                // of [OtherDb].dbo.b, belongs to that qualifier, not to whichever object has its name.
                string objectName = cursorNameIsQualified ? null : provider.FindQualifiedNameByLastPart(tokenText);
                // A column and a table (or other object) can share a name, such as an Orders.Status
                // column whose foreign key references the table dbo.Status. The token alone can't
                // say which one is meant, and the object lookup would win even with the cursor on the
                // column. When the file uses a column with this name, let rename refuse; Find All
                // References keeps the object.
                if (objectName != null && provider.FileUsesColumnNamed(tokenText, scriptFile.FilePath))
                    isAmbiguousColumnOut = true;
                qualifiedName = objectName ?? tokenText;
            }

            // A name that is still unqualified is a column (e.g. "description"), unless it is an
            // object that qualifies another name, as the schema does in sales.t, even when a column
            // has its name, as in CREATE TABLE sales.t (sales INT). A column can qualify a name too,
            // as in [Location].Lat or payload.value(...). Same-named columns in other tables would
            // all match it, so pin it to the one column this file defines or references (e.g.
            // "dbo.a.description"). If the file doesn't single one out, keep the old behavior for
            // Find All References and let rename refuse.
            if (qualifiedName.IndexOf('.') < 0 &&
                !(RenameScriptDomHelper.IsCursorOnQualifier(scriptFile.Contents, line0, col0) && provider.FindObject(qualifiedName) != null))
            {
                string columnName = provider.ResolveUnqualifiedColumnName(
                    qualifiedName, scriptFile.FilePath, out bool isAmbiguousColumn);
                if (columnName != null)
                    qualifiedName = columnName;
                isAmbiguousColumnOut = isAmbiguousColumnOut || isAmbiguousColumn;
            }

            // Step 3: collect candidate files via DacFx dependency graph
            var candidateFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string defFile;
            try
            {
                defFile = provider.GetDefiningFilePath(qualifiedName);
            }
            catch (Exception ex)
            {
                Logger.Error($"FindProjectSymbolLocations: GetDefiningFilePath failed: {ex}");
                return Array.Empty<Location>();
            }

            // Only add files if we can successfully get ALL references.
            // If getting references fails, the model is corrupted - return empty instead of partial results.
            if (defFile != null)
            {
                try
                {
                    foreach (string path in provider.GetReferencingFilePaths(qualifiedName))
                        candidateFiles.Add(path);

                    // Only add defining file after successfully getting all references
                    candidateFiles.Add(defFile);
                }
                catch (Exception ex)
                {
                    Logger.Error($"FindProjectSymbolLocations: GetReferencingFilePaths failed: {ex}");
                    return Array.Empty<Location>();
                }
            }

            // Each candidate file has every identifier with this name rewritten. A file that also uses
            // something else with the name (for a column, another table's column, e.g. through a foreign
            // key to it, or a table, schema or data type with that name; for a table, a column or another
            // schema's table with that name) would get that renamed too, with no refactorlog entry.
            // Treat that as ambiguous so rename refuses.
            if (!isAmbiguousColumnOut && provider.FilesUseAnotherSameNamedObject(qualifiedName, candidateFiles))
                isAmbiguousColumnOut = true;

            // A column rename follows view columns that pass the column on, so the string-literal
            // aliases naming those columns change with it. A table or other object rename leaves them.
            bool renamesColumn = provider.IsColumnName(qualifiedName);
            var results = new List<Location>();
            foreach (string filePath in candidateFiles)
            {
                try { results.AddRange(RenameScriptDomHelper.FindNameLocationsInFile(filePath, tokenText, renamesColumn)); }
                catch (Exception ex) { Logger.Verbose($"FindProjectSymbolLocations: error scanning '{filePath}': {ex.Message}"); }
            }

            qualifiedNameOut = qualifiedName;
            providerOut = provider;
            tokenTextOut = tokenText;
            return results.ToArray();
        }

        // Overload for callers that only need the locations (references handler, tests).
        internal Location[] FindProjectSymbolLocations(string fileUri, int line0, int col0)
            => FindProjectSymbolLocations(fileUri, line0, col0, out _, out _, out _, out _);

        /// <summary>
        /// Reparses a project file if it changed since its last parse. Call before
        /// <see cref="FindProjectSymbolLocations(string, int, int)"/>, which reads the parse result.
        /// </summary>
        private async Task ReparseProjectFileIfRequired(string fileUri)
        {
            if (ShouldSkipIntellisense(fileUri))
                return;

            var scriptFile = CurrentWorkspace.GetFile(fileUri);
            if (scriptFile == null)
                return;

            ScriptParseInfo scriptParseInfo = GetScriptParseInfo(scriptFile.ClientUri);
            if (scriptParseInfo != null && scriptParseInfo.IsProject && RequiresReparse(scriptParseInfo, scriptFile))
            {
                scriptParseInfo.ParseResult = await ParseAndBind(scriptFile, null);
            }
        }

        /// <summary>
        /// Handles LSP <c>textDocument/references</c> — returns all locations where the SQL object
        /// under the cursor is referenced across the project.  Only supported for project files
        /// (offline model); returns an empty result for connected-only scripts.
        /// </summary>
        internal async Task HandleReferencesRequest(ReferencesParams referencesParams, RequestContext<Location[]> requestContext)
        {
            await ReparseProjectFileIfRequired(referencesParams.TextDocument.Uri);
            var locations = FindProjectSymbolLocations(
                referencesParams.TextDocument.Uri,
                referencesParams.Position.Line,
                referencesParams.Position.Character);

            await requestContext.SendResult(locations ?? Array.Empty<Location>());
        }

        private static bool IsBetweenApostrophes(string lineText, int startChar, int endChar) =>
            lineText != null && startChar > 0 && endChar < lineText.Length &&
            lineText[startChar - 1] == '\'' && lineText[endChar] == '\'';

        /// <summary>
        /// Determines why a rename cannot proceed and returns a user-facing error message,
        /// or <c>null</c> when the rename is allowed.
        /// Schema names are rejected earlier in <see cref="HandleSqlRenameRequest"/> before
        /// <see cref="FindProjectSymbolLocations"/> runs, so this only handles keyword/not-found cases.
        /// </summary>
        /// <param name="locations">Locations returned by <see cref="FindProjectSymbolLocations"/>.</param>
        private static string GetRenameErrorMessage(Location[] locations)
        {
            if (locations.Length == 0)
                return SR.RenameNotSupported;

            return null;
        }

        /// <summary>
        /// Handles <c>sql/rename</c> — finds all occurrences of the symbol at the cursor
        /// using <see cref="FindProjectSymbolLocations"/>, returns a <see cref="SqlSymbolRenameResponse"/>
        /// with both the WorkspaceEdit and the element name so the client can append a
        /// <c>.refactorlog</c> entry after the user confirms the preview.
        /// </summary>
        internal async Task HandleSqlRenameRequest(
            SqlSymbolRenameParams renameParams,
            RequestContext<SqlSymbolRenameResponse> requestContext)
        {
            // Check binding context early so we can return a targeted error instead of the
            // generic "not a project file" fallback shown by the client.
            var scriptFile = CurrentWorkspace.GetFile(renameParams.TextDocument.Uri);
            if (scriptFile != null)
            {
                var parseInfo = GetScriptParseInfo(scriptFile.ClientUri);
                if (parseInfo != null && parseInfo.IsConnected && !parseInfo.IsProject)
                {
                    await requestContext.SendResult(new SqlSymbolRenameResponse
                    {
                        Message = SR.RenameNotSupportedLiveServer
                    });
                    return;
                }
            }

            // Reject rename for any alias (SELECT column alias, table alias, CTE name, etc.) —
            // aliases are syntactic constructs inside the enclosing statement, not independently
            // renameable schema objects, and would generate an invalid .refactorlog entry.
            if (scriptFile != null
                && RenameScriptDomHelper.IsCursorOnAlias(
                       scriptFile.Contents,
                       renameParams.Position.Line,
                       renameParams.Position.Character))
            {
                await requestContext.SendResult(new SqlSymbolRenameResponse
                {
                    Message = SR.RenameNotSupported
                });
                return;
            }

            // Reject schema names before the expensive symbol-location scan.
            string earlyTokenText = GetTokenTextAtPosition(renameParams.TextDocument.Uri, renameParams.Position.Line, renameParams.Position.Character);
            if (!string.IsNullOrWhiteSpace(earlyTokenText)
                && TryGetProjectMetadataProvider(renameParams.TextDocument.Uri, out var schemaCheckProvider)
                && schemaCheckProvider.GetSchemaNames().Contains(earlyTokenText, StringComparer.OrdinalIgnoreCase))
            {
                await requestContext.SendResult(new SqlSymbolRenameResponse
                {
                    Message = SR.RenameNotSupported
                });
                return;
            }

            await ReparseProjectFileIfRequired(renameParams.TextDocument.Uri);
            var locations = FindProjectSymbolLocations(
                renameParams.TextDocument.Uri,
                renameParams.Position.Line,
                renameParams.Position.Character,
                out string qualifiedName,
                out TSqlModelMetadataProvider provider,
                out string tokenText,
                out bool isAmbiguousColumn);

            if (locations == null)
            {
                // File is not a project file — client's prepareRename already handles this
                // with the standard "open a project" message.
                await requestContext.SendResult(null);
                return;
            }

            // Renaming every same-named column would silently rename columns of other tables, and
            // publishing would then drop and re-create them (data loss), so refuse instead.
            if (isAmbiguousColumn)
            {
                await requestContext.SendResult(new SqlSymbolRenameResponse { Message = SR.RenameAmbiguousColumn });
                return;
            }

            string errorMessage = GetRenameErrorMessage(locations);

            if (errorMessage != null)
            {
                await requestContext.SendResult(new SqlSymbolRenameResponse { Message = errorMessage });
                return;
            }

            // Warn if an object with the new name already exists in the same scope.
            // Workspace edits are still computed and returned so the client can apply them after confirmation.
            string nameCollisionWarning = null;
            if (provider != null && qualifiedName != null)
            {
                int lastDot = qualifiedName.LastIndexOf('.');
                string newQualifiedName = lastDot >= 0
                    ? qualifiedName.Substring(0, lastDot + 1) + renameParams.NewName
                    : renameParams.NewName;

                if (!string.Equals(newQualifiedName, qualifiedName, StringComparison.OrdinalIgnoreCase)
                    && provider.FindObject(newQualifiedName) != null)
                {
                    nameCollisionWarning = string.Format(DuplicateNameWarningFormat, $"[{renameParams.NewName.Replace("]", "]]")}]");
                }
            }

            var changes = new Dictionary<string, List<TextEdit>>(StringComparer.OrdinalIgnoreCase);

            // Cache line lookups so each candidate file is read at most once, regardless of how
            // many occurrences it contains.
            var lineCache = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var loc in locations)
            {
                if (!changes.TryGetValue(loc.Uri, out var edits))
                    changes[loc.Uri] = edits = new List<TextEdit>();

                // Preserve bracket-quoting style: if the original span was bracket-quoted,
                // wrap the new name in brackets too.  Extended-property names sit inside string
                // literals (the neighbouring characters are quotes, not brackets) so they are
                // rewritten verbatim.  Works for both open files (workspace buffer) and project
                // files discovered via the dependency graph that are not open (read from disk).
                string newText = renameParams.NewName;
                try
                {
                    string lineText = GetSourceLine(loc.Uri, loc.Range.Start.Line, lineCache);
                    newText = TextUtilities.ApplyBracketQuoting(
                        lineText,
                        loc.Range.Start.Character,
                        loc.Range.End.Character,
                        renameParams.NewName);
                    // A name inside a string literal (an extended-property level name, or a column
                    // alias such as AS 'description') keeps its quotes, and an apostrophe in the new
                    // name is doubled inside them.
                    if (IsBetweenApostrophes(lineText, loc.Range.Start.Character, loc.Range.End.Character))
                        newText = renameParams.NewName.Replace("'", "''");
                }
                catch (Exception ex)
                {
                    Logger.Verbose($"HandleSqlRenameRequest: bracket-quoting detection failed for '{loc.Uri}': {ex.Message}");
                    /* fall through — use unbracketed newText */
                }

                edits.Add(new TextEdit { Range = loc.Range, NewText = newText });
            }

            // Resolve refactorlog metadata using the qualifiedName and provider already resolved
            // during the location scan — no extra model round-trip needed — then build the full
            // .refactorlog document so the client only has to write the returned content.
            string refactorElementName = null, refactorElementType = null;
            string refactorParentName = null, refactorParentType = null;
            if (provider != null && qualifiedName != null)
            {
                provider.TryGetRefactorInfo(
                    qualifiedName, tokenText,
                    out refactorElementName, out refactorElementType,
                    out refactorParentName, out refactorParentType);
            }

            // Only objects with a resolved element type (table, column, etc.) need a refactorlog entry.
            string refactorLogContent = null;
            if (refactorElementType != null)
            {
                refactorLogContent = RefactorLogGenerator.GenerateRenameDocument(
                    renameParams.ExistingRefactorLogContent,
                    refactorElementName,
                    refactorElementType,
                    refactorParentName,
                    refactorParentType,
                    renameParams.NewName);
            }

            await requestContext.SendResult(new SqlSymbolRenameResponse
            {
                Changes = changes,
                RefactorLogContent = refactorLogContent,
                NewName = renameParams.NewName,
                Message = nameCollisionWarning,
                IsWarning = nameCollisionWarning != null
            });
        }

        /// <summary>
        /// Handles <c>sql/moveToSchema</c> — rewrites every schema-qualified (or unqualified)
        /// reference to the object under the cursor so it points at the target schema, and returns
        /// the full <c>.refactorlog</c> content with a <c>Move Schema</c> entry appended.
        /// </summary>
        internal async Task HandleMoveToSchemaRequest(
            SqlMoveToSchemaParams moveParams,
            RequestContext<SqlMoveToSchemaResponse> requestContext)
        {
            await ReparseProjectFileIfRequired(moveParams.TextDocument.Uri);
            var locations = FindProjectSymbolLocations(
                moveParams.TextDocument.Uri,
                moveParams.Position.Line,
                moveParams.Position.Character,
                out string qualifiedName,
                out TSqlModelMetadataProvider provider,
                out string tokenText,
                out _);

            if (locations == null || locations.Length == 0 || provider == null || qualifiedName == null)
            {
                await requestContext.SendResult(null);
                return;
            }

            // Resolve element metadata. Move to schema only applies to schema-level objects
            // (tables, views, procs, functions) — i.e. those whose parent is a schema. Columns and
            // unresolved symbols are rejected.
            if (!provider.TryGetRefactorInfo(
                    qualifiedName, tokenText,
                    out string elementName, out string elementType,
                    out string parentElementName, out string parentElementType)
                || parentElementType != "SqlSchema")
            {
                await requestContext.SendResult(null);
                return;
            }

            string oldSchema = TextUtilities.RemoveSquareBracketSyntax(parentElementName);
            if (string.Equals(oldSchema, moveParams.TargetSchema, StringComparison.OrdinalIgnoreCase))
            {
                // Already in the target schema — nothing to do.
                await requestContext.SendResult(null);
                return;
            }

            // Validate memory-optimized tables cannot be moved
            // (ALTER SCHEMA TRANSFER does not support them).
            DacModel.TSqlObject obj = provider.FindObject(qualifiedName);
            if (obj != null && obj.ObjectType == DacModel.ModelSchema.Table)
            {
                bool isMemoryOptimized = obj.GetProperty<bool>(DacModel.Table.MemoryOptimized);
                if (isMemoryOptimized)
                {
                    await requestContext.SendResult(null);
                    return;
                }
            }

            // Check for name collision: warn if an object with the same name already exists in
            // the target schema. The workspace edits are still computed and returned so the client
            // can apply them after the user confirms the SSDT-style warning dialog.
            string unqualifiedName = TextUtilities.RemoveSquareBracketSyntax(elementName.Split('.').Last());
            string targetQualifiedName = $"{moveParams.TargetSchema}.{unqualifiedName}";
            DacModel.TSqlObject existingObject = provider.FindObject(targetQualifiedName);
            string moveCollisionWarning = existingObject != null
                ? string.Format(DuplicateNameWarningFormat, $"[{moveParams.TargetSchema.Replace("]", "]]")}].[{unqualifiedName.Replace("]", "]]")}]")
                : null;

            // Re-scan each file that references the object and compute the schema-qualifier edits.
            // We use both the identifier-reference locations AND the defining file, because the
            // defining file may contain sp_addextendedproperty calls that reference the object only
            // as string literals — those won't appear in `locations` (which tracks SQL identifiers),
            // but FindSchemaMoveEditsInFile handles them via the AST ExecuteStatement visitor.
            var changes = new Dictionary<string, List<TextEdit>>(StringComparer.OrdinalIgnoreCase);
            var scannedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var filesToScan = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var loc in locations)
                filesToScan.Add(new Uri(loc.Uri).LocalPath);
            string definingFile = null;
            try
            {
                definingFile = provider.GetDefiningFilePath(qualifiedName);
            }
            catch (Exception ex)
            {
                Logger.Error($"HandleMoveToSchemaRequest: GetDefiningFilePath failed: {ex}");
            }
            if (definingFile != null)
                filesToScan.Add(definingFile);

            foreach (string localPath in filesToScan)
            {
                string fileUri = LocalPathToFileUri(localPath);
                if (!scannedFiles.Add(fileUri))
                    continue;

                foreach (var edit in RenameScriptDomHelper.FindSchemaMoveEditsInFile(
                             localPath, tokenText, oldSchema, moveParams.TargetSchema))
                {
                    if (!changes.TryGetValue(edit.Location.Uri, out var edits))
                        changes[edit.Location.Uri] = edits = new List<TextEdit>();
                    edits.Add(new TextEdit { Range = edit.Location.Range, NewText = edit.NewText });
                }
            }

            string refactorLogContent = RefactorLogGenerator.GenerateMoveSchemaDocument(
                moveParams.ExistingRefactorLogContent,
                elementName,
                elementType,
                moveParams.TargetSchema);

            await requestContext.SendResult(new SqlMoveToSchemaResponse
            {
                Changes = changes,
                RefactorLogContent = refactorLogContent,
                TargetSchema = moveParams.TargetSchema,
                DefinitionFileUri = definingFile != null ? LocalPathToFileUri(definingFile) : null,
                ElementType = elementType,
                Message = moveCollisionWarning,
                IsWarning = moveCollisionWarning != null
            });
        }

        /// <summary>
        /// Handles <c>sql/listSchemas</c> — returns the schemas defined in the SQL project that owns
        /// the given document, for the move-to-schema target picker.
        /// </summary>
        internal async Task HandleListSchemasRequest(
            ListProjectSchemasParams listParams,
            RequestContext<ListProjectSchemasResponse> requestContext)
        {
            string[] schemas = TryGetProjectMetadataProvider(listParams.TextDocument?.Uri, out var provider)
                ? provider.GetSchemaNames().ToArray()
                : Array.Empty<string>();

            await requestContext.SendResult(new ListProjectSchemasResponse { Schemas = schemas });
        }

        /// <summary>
        /// Resolves the <see cref="TSqlModelMetadataProvider"/> for the SQL project that owns
        /// <paramref name="fileUri"/>. Returns false when the file is not a project file or the
        /// provider is not available.
        /// </summary>
        private bool TryGetProjectMetadataProvider(string fileUri, out TSqlModelMetadataProvider provider)
        {
            provider = null;
            if (string.IsNullOrEmpty(fileUri) || ShouldSkipIntellisense(fileUri))
                return false;

            var scriptFile = CurrentWorkspace.GetFile(fileUri);
            if (scriptFile == null)
                return false;

            ScriptParseInfo scriptParseInfo = GetScriptParseInfo(scriptFile.ClientUri);
            if (scriptParseInfo == null || !scriptParseInfo.IsProject)
                return false;

            string contextKey = scriptParseInfo.ConnectionKey;
            if (contextKey == null ||
                !this.BindingQueue.BindingContextMap.TryGetValue(contextKey, out var bindCtx) ||
                bindCtx is not ConnectedBindingContext connBindCtx ||
                connBindCtx.MetadataProvider is not TSqlModelMetadataProvider resolved)
                return false;

            provider = resolved;
            return true;
        }

        /// <summary>
        /// Returns the source text of a single 0-based line for the given file URI.  Prefers the
        /// in-memory workspace buffer (so unsaved edits are honoured) and falls back to reading the
        /// file from disk for project files that are not open in the editor.  Results are cached in
        /// <paramref name="lineCache"/> so each file is read at most once per request.
        /// </summary>
        private string GetSourceLine(string fileUri, int line0, Dictionary<string, string[]> lineCache)
        {
            if (!lineCache.TryGetValue(fileUri, out string[] lines))
            {
                string contents = CurrentWorkspace.GetFile(fileUri)?.Contents;
                if (contents != null)
                {
                    lines = contents.Split('\n');
                }
                else
                {
                    string localPath = new Uri(fileUri).LocalPath;
                    lines = File.Exists(localPath) ? File.ReadAllLines(localPath) : Array.Empty<string>();
                }
                lineCache[fileUri] = lines;
            }

            return (line0 >= 0 && line0 < lines.Length) ? lines[line0].TrimEnd('\r') : null;
        }

        /// <summary>
        /// Extracts the bare name (brackets/quotes stripped) of the symbol at the given 0-based
        /// line/column position. Returns <c>null</c> if the position does not resolve to a name.
        /// </summary>
        private string GetTokenTextAtPosition(string fileUri, int line0, int col0)
        {
            var scriptFile = CurrentWorkspace.GetFile(fileUri);
            if (scriptFile == null)
                return null;

            return RenameScriptDomHelper.TryResolveCursorName(scriptFile.Contents, line0, col0, out string tokenText, out _)
                ? tokenText
                : null;
        }

        #endregion

        private async Task<DefinitionResult> GetDefinitionFromTokenList(TextDocumentPosition textDocumentPosition, List<Token> tokenList,
                ScriptParseInfo scriptParseInfo, ScriptFile scriptFile, ConnectionInfoBase connInfo)
        {

            DefinitionResult lastResult = null;
            foreach (var token in tokenList)
            {

                // Strip "[" and "]"(if present) from the token text to enable matching with the suggestions.
                // The suggestion title does not contain any sql punctuation
                string tokenText = TextUtilities.RemoveSquareBracketSyntax(token.Text);
                textDocumentPosition.Position.Line = token.StartLocation.LineNumber;
                textDocumentPosition.Position.Character = token.StartLocation.ColumnNumber;
                if (scriptParseInfo.BuildingMetadataLock.TryEnter())
                {
                    try
                    {
                        var result = await QueueTask(textDocumentPosition, scriptParseInfo, connInfo, scriptFile, tokenText);
                        lastResult = result;
                        if (!result.IsErrorResult)
                        {
                            return result;
                        }
                    }
                    catch (Exception ex)
                    {
                        // if any exceptions are raised return error result with message
                        Logger.Error("Exception in GetDefinition " + ex.ToString());
                        return new DefinitionResult
                        {
                            IsErrorResult = true,
                            Message = PeekDefSR.PeekDefinitionError(ex.Message),
                            Locations = null
                        };
                    }
                    finally
                    {
                        scriptParseInfo.BuildingMetadataLock.Exit();
                    }
                }
                else
                {
                    Logger.Error("Timeout waiting to query metadata from server");
                }
            }
            return (lastResult != null) ? lastResult : null;
        }

        /// <summary>
        /// Get definition for a selected sql object using SMO Scripting
        /// </summary>
        /// <param name="textDocumentPosition"></param>
        /// <param name="scriptFile"></param>
        /// <param name="connInfo"></param>
        /// <returns> Location with the URI of the script file</returns>
        internal virtual async Task<DefinitionResult> GetDefinition(TextDocumentPosition textDocumentPosition, ScriptFile scriptFile, ConnectionInfoBase connInfo)
        {
            // Parse sql
            ScriptParseInfo scriptParseInfo = GetScriptParseInfo(scriptFile.ClientUri);
            if (scriptParseInfo == null)
            {
                return null;
            }

            // Project file: route directly to the offline engine — no token peeling, raw position only.
            if (scriptParseInfo.IsProject)
            {
                scriptParseInfo.ParseResult = await ParseAndBind(scriptFile, null);
                return await QueueProjectTask(textDocumentPosition, scriptParseInfo);
            }
            if (RequiresReparse(scriptParseInfo, scriptFile))
            {
                scriptParseInfo.ParseResult = await ParseAndBind(scriptFile, connInfo);
            }

            // Get token from selected text
            Tuple<Stack<Token>, Queue<Token>> selectedToken = ScriptDocumentInfo.GetPeekDefinitionTokens(scriptParseInfo,
                textDocumentPosition.Position.Line + 1, textDocumentPosition.Position.Character + 1);

            if (selectedToken == null)
            {
                return null;
            }

            if (scriptParseInfo.IsConnected)
            {
                //try children tokens first
                Stack<Token> childrenTokens = selectedToken.Item1;
                List<Token> tokenList = childrenTokens.ToList();
                DefinitionResult childrenResult = await GetDefinitionFromTokenList(textDocumentPosition, tokenList, scriptParseInfo, scriptFile, connInfo);

                // if the children peak definition returned null then
                // try the parents
                if (childrenResult == null || childrenResult.IsErrorResult)
                {
                    Queue<Token> parentTokens = selectedToken.Item2;
                    tokenList = parentTokens.ToList();
                    DefinitionResult parentResult = await GetDefinitionFromTokenList(textDocumentPosition, tokenList, scriptParseInfo, scriptFile, connInfo);
                    return (parentResult == null) ? null : parentResult;
                }
                else
                {
                    return childrenResult;
                }
            }
            else
            {
                // User is not connected.
                return new DefinitionResult
                {
                    IsErrorResult = true,
                    Message = SR.PeekDefinitionNotConnectedError,
                    Locations = null
                };
            }
        }

        /// <summary>
        /// Queues a Go-to-Definition operation for a SQL project file via the project binding context.
        /// </summary>
        private async Task<DefinitionResult> QueueProjectTask(
            TextDocumentPosition textDocumentPosition,
            ScriptParseInfo scriptParseInfo)
        {
            // Convert from LSP 0-based to parser 1-based
            int parserLine = textDocumentPosition.Position.Line + 1;
            int parserColumn = textDocumentPosition.Position.Character + 1;

            QueueItem queueItem = await this.BindingQueue.QueueBindingOperationAsync(
                key: scriptParseInfo.ConnectionKey,
                bindingTimeout: TSqlLanguageService.PeekDefinitionTimeout,
                bindOperation: (bindingContext, cancelToken) =>
                {
                    if (bindingContext is ConnectedBindingContext cbc &&
                        cbc.MetadataProvider is TSqlModelMetadataProvider lazyProvider)
                    {
                        // Step 1: Identify the identifier token at the cursor
                        int tokenIndex = scriptParseInfo.ParseResult?.Script?.TokenManager?.FindToken(parserLine, parserColumn) ?? -1;
                        if (tokenIndex < 0)
                            return CreateErrorResult(PeekDefSR.PeekDefinitionNoResultsError);

                        var token = scriptParseInfo.ParseResult.Script.TokenManager.GetToken(tokenIndex);
                        string tokenText = token?.Text?.Trim('[', ']');
                        if (string.IsNullOrWhiteSpace(tokenText))
                            return CreateErrorResult(PeekDefSR.PeekDefinitionNoResultsError);

                        Microsoft.SqlServer.Dac.SourceInformation? sourceInfo = null;

                        // Step 2: Walk backward from tokenIndex to reconstruct the full
                        // schema-qualified name, including dotted schema names such as
                        // SwaggerPetstore.Models.TableName where "SwaggerPetstore.Models" is
                        // the schema. The greedy walk collects all consecutive identifier.
                        // segments, so both simple (dbo.Table) and dotted-schema names resolve
                        // correctly. If the first lookup misses we progressively strip leading
                        // segments to handle database-qualified names (MyDB.dbo.Table →
                        // dbo.Table). Works in DDL REFERENCES clauses where FindCompletions
                        // returns nothing.
                        string schemaPrefix = GetPrecedingSchemaPrefix(scriptParseInfo.ParseResult.Script.TokenManager, tokenIndex);
                        if (schemaPrefix != null)
                            TryGetSourceInfoWithFallback(lazyProvider, $"{schemaPrefix}.{tokenText}", out sourceInfo);

                        // Step 3: Fallback — use FindCompletions for unqualified names where
                        // the token walk can't reconstruct a schema-qualified key.
                        if (sourceInfo?.SourceName == null)
                        {
                            var declarations = Microsoft.SqlServer.Management.SqlParser.Intellisense.Resolver.FindCompletions(
                                scriptParseInfo.ParseResult, parserLine, parserColumn, cbc.MetadataDisplayInfoProvider);
                            var match = declarations?.FirstOrDefault(d =>
                                string.Equals(d.Title, tokenText, StringComparison.OrdinalIgnoreCase));
                            if (match?.DatabaseQualifiedName != null)
                                TryGetSourceInfoWithFallback(lazyProvider, match.DatabaseQualifiedName, out sourceInfo);
                        }

                        if (sourceInfo?.SourceName == null)
                            return CreateErrorResult(PeekDefSR.PeekDefinitionNoResultsError);

                        string fileUri = LocalPathToFileUri(sourceInfo.SourceName);
                        return new DefinitionResult
                        {
                            Locations = new[]
                            {
                                new Location
                                {
                                    Uri = fileUri,
                                    Range = new Range
                                    {
                                        // LSP is 0-based; DacFx SourceInformation is 1-based
                                        Start = new Position { Line = sourceInfo.StartLine - 1, Character = sourceInfo.StartColumn - 1 },
                                        End   = new Position { Line = sourceInfo.StartLine - 1, Character = sourceInfo.StartColumn - 1 }
                                    }
                                }
                            }
                        };
                    }
                    return CreateErrorResult(PeekDefSR.PeekDefinitionNoResultsError);
                },
                timeoutOperation: (_) => new DefinitionResult
                {
                    IsErrorResult = true,
                    Message = SR.PeekDefinitionTimedoutError,
                    Locations = null
                },
                errorHandler: ex => new DefinitionResult
                {
                    IsErrorResult = true,
                    Message = ex.Message,
                    Locations = null
                });

            return queueItem.GetResultAsT<DefinitionResult>();
        }

        /// <summary>
        /// Looks up <paramref name="candidate"/> in <paramref name="provider"/>. On a miss,
        /// progressively strips the leading dot-delimited segment and retries. This handles
        /// both database-qualified names (MyDB.dbo.Table → dbo.Table) and dotted-schema names
        /// (SwaggerPetstore.Models.Table) that are stored verbatim in the index.
        /// The first successful hit is returned; stripping stops as soon as one is found.
        /// </summary>
        private static bool TryGetSourceInfoWithFallback(
            TSqlModelMetadataProvider provider,
            string candidate,
            out Microsoft.SqlServer.Dac.SourceInformation? sourceInfo)
        {
            string current = candidate;
            while (!string.IsNullOrEmpty(current))
            {
                if (provider.TryGetSourceInformation(current, out sourceInfo) && sourceInfo?.SourceName != null)
                    return true;
                int dot = current.IndexOf('.');
                if (dot < 0) break;
                current = current.Substring(dot + 1);
            }
            sourceInfo = null;
            return false;
        }

        /// <summary>
        /// Walks backward from <paramref name="tokenIndex"/> through the token stream, collecting
        /// all consecutive <c>identifier.</c> prefixes (handles both simple schema names such as
        /// <c>dbo</c> and dotted schema names such as <c>SwaggerPetstore.Models</c>). Returns
        /// null if no schema prefix exists immediately before the token.
        /// </summary>
        private static string? GetPrecedingSchemaPrefix(TokenManager tokenManager, int tokenIndex)
        {
            var segments = new System.Collections.Generic.List<string>();
            int idx = tokenIndex;
            while (true)
            {
                int dotIdx = tokenManager.GetPreviousSignificantTokenIndex(idx);
                if (dotIdx < 0 || tokenManager.GetText(dotIdx) != ".")
                    break;

                int identIdx = tokenManager.GetPreviousSignificantTokenIndex(dotIdx);
                if (identIdx < 0)
                    break;

                string segment = tokenManager.GetText(identIdx)?.Trim('[', ']');
                if (string.IsNullOrEmpty(segment))
                    break;

                segments.Insert(0, segment);
                idx = identIdx;
            }
            return segments.Count > 0 ? string.Join(".", segments) : null;
        }

        /// <summary>Creates an error DefinitionResult with the specified message.</summary>
        private static DefinitionResult CreateErrorResult(string message)
        {
            return new DefinitionResult
            {
                IsErrorResult = true,
                Message = message,
                Locations = null
            };
        }

        /// <summary>
        /// Wrapper around find token method
        /// </summary>
        /// <param name="scriptParseInfo"></param>
        /// <param name="position"></param>
        /// <returns> token index</returns>
        private int FindTokenWithCorrectOffset(ScriptParseInfo scriptParseInfo, Position position)
        {
            var tokenIndex = scriptParseInfo.ParseResult.Script.TokenManager.FindToken(position.Line, position.Character);
            var end = scriptParseInfo.ParseResult.Script.TokenManager.GetToken(tokenIndex).EndLocation;
            if (end.LineNumber == position.Line && end.ColumnNumber == position.Character)
            {
                return tokenIndex + 1;
            }
            return tokenIndex;
        }

        /// <summary>
        /// Returns a 4 part identifier at the position in a script, if present
        /// </summary>
        /// <param name="scriptParseInfo"></param>
        /// <param name="position"></param>
        /// <returns></returns>
        private Sql4PartIdentifier GetFullIdentifier(ScriptParseInfo scriptParseInfo, Position position)
        {
            if (scriptParseInfo?.ParseResult?.Script?.Tokens == null) return null;
            var tokenManager = scriptParseInfo.ParseResult.Script.TokenManager;
            int tokenIndex = this.FindTokenWithCorrectOffset(scriptParseInfo, position);
            var identifiers = new string[4];
            //work backwards from the initial token to read identifier parts
            for (int i = 0; i < identifiers.Length; i++)
            {
                if (i > 0) //consume separator dot
                {
                    tokenIndex = tokenManager.GetPreviousSignificantTokenIndex(tokenIndex);
                    if (tokenIndex < 0) break;
                    var period = tokenManager.GetText(tokenIndex);
                    if (period is null or not ".") break;
                    tokenIndex = tokenManager.GetPreviousSignificantTokenIndex(tokenIndex);
                }

                if (tokenIndex < 0) break;
                string identifierText = tokenManager.GetText(tokenIndex);
                if (string.IsNullOrEmpty(identifierText)) break;
                identifiers[i] = TextUtilities.RemoveSquareBracketSyntax(identifierText);
            }
            return new Sql4PartIdentifier
            {
                ObjectName = identifiers[0],
                SchemaName = identifiers[1],
                DatabaseName = identifiers[2],
                ServerName = identifiers[3]
            };
        }

        /// <summary>
        /// Get quick info hover tooltips for the current position
        /// </summary>
        /// <param name="textDocumentPosition"></param>
        /// <param name="scriptFile"></param>
        internal virtual async Task<Hover> GetHoverItem(TextDocumentPosition textDocumentPosition, ScriptFile scriptFile)
        {
            int startLine = textDocumentPosition.Position.Line;
            int startColumn = TextUtilities.PositionOfPrevDelimeter(
                                scriptFile.Contents,
                                textDocumentPosition.Position.Line,
                                textDocumentPosition.Position.Character);
            int endColumn = textDocumentPosition.Position.Character;

            ScriptParseInfo scriptParseInfo = GetScriptParseInfo(scriptFile.ClientUri);
            if (scriptParseInfo != null && scriptParseInfo.ParseResult != null)
            {
                if (scriptParseInfo.BuildingMetadataLock.TryEnter())
                {
                    try
                    {
                        QueueItem queueItem = await this.BindingQueue.QueueBindingOperationAsync(
                            key: scriptParseInfo.ConnectionKey,
                            bindingTimeout: TSqlLanguageService.HoverTimeout,
                            bindOperation: (bindingContext, cancelToken) =>
                            {
                                // get the current quick info text
                                Babel.CodeObjectQuickInfo quickInfo = Resolver.GetQuickInfo(
                                    scriptParseInfo.ParseResult,
                                    startLine + 1,
                                    endColumn + 1,
                                    bindingContext.MetadataDisplayInfoProvider);

                                // convert from the parser format to the VS Code wire format
                                return AutoCompleteHelper.ConvertQuickInfoToHover(
                                        quickInfo,
                                        startLine,
                                        startColumn,
                                        endColumn);
                            });

                        return queueItem.GetResultAsT<Hover>();
                    }
                    finally
                    {
                        scriptParseInfo.BuildingMetadataLock.Exit();
                    }
                }
            }

            // return null if there isn't a tooltip for the current location
            return null;
        }

        /// <summary>
        /// Get function signature help for the current position
        /// </summary>
        internal virtual async Task<SignatureHelp> GetSignatureHelp(TextDocumentPosition textDocumentPosition, ScriptFile scriptFile)
        {
            Logger.Verbose($"GetSignatureHelp -  {scriptFile}");
            int startLine = textDocumentPosition.Position.Line;
            int endColumn = textDocumentPosition.Position.Character;

            ScriptParseInfo? scriptParseInfo = GetScriptParseInfo(scriptFile.ClientUri);

            if (scriptParseInfo == null)
            {
                Logger.Verbose($"GetSignatureHelp - Could not find ScriptParseInfo for {scriptFile}");
                // Cache not set up yet - skip and wait until later
                return null;
            }

            ConnectionInfoBase? connInfo;
            ConnectionServiceInstance.TryFindConnection(
                scriptFile.ClientUri,
                out connInfo);

            // reparse and bind the SQL statement if needed
            if (RequiresReparse(scriptParseInfo, scriptFile))
            {
                await ParseAndBind(scriptFile, connInfo);
            }
            else
            {
                Logger.Verbose($"GetSignatureHelp - No reparse needed for {scriptFile}");
            }

            if (scriptParseInfo.ParseResult != null)
            {
                if (scriptParseInfo.BuildingMetadataLock.TryEnter())
                {
                    try
                    {
                        QueueItem queueItem = await this.BindingQueue.QueueBindingOperationAsync(
                            key: scriptParseInfo.ConnectionKey,
                            bindingTimeout: ConnectedBindingQueue.BindingTimeout,
                            bindOperation: (bindingContext, cancelToken) =>
                            {
                                // get the list of possible current methods for signature help
                                var methods = Resolver.FindMethods(
                                    scriptParseInfo.ParseResult,
                                    startLine + 1,
                                    endColumn + 1,
                                    bindingContext.MetadataDisplayInfoProvider);

                                // get positional information on the current method
                                var methodLocations = Resolver.GetMethodNameAndParams(scriptParseInfo.ParseResult,
                                   startLine + 1,
                                   endColumn + 1,
                                   bindingContext.MetadataDisplayInfoProvider);

                                if (methodLocations != null)
                                {
                                    // convert from the parser format to the VS Code wire format
                                    return AutoCompleteHelper.ConvertMethodHelpTextListToSignatureHelp(methods,
                                        methodLocations,
                                        startLine + 1,
                                        endColumn + 1);
                                }
                                else
                                {
                                    Logger.Verbose($"GetSignatureHelp - Didn't get any method locations from parse result");
                                    return null;
                                }
                            });
                        Logger.Verbose($"GetSignatureHelp - Got result {queueItem.Result}");
                        return queueItem.GetResultAsT<SignatureHelp>();
                    }
                    catch (Exception ex)
                    {
                        Logger.Error("Exception in GetSignatureHelp " + ex.ToString());
                    }
                    finally
                    {
                        scriptParseInfo.BuildingMetadataLock.Exit();
                    }
                }
            }
            Logger.Verbose($"GetSignatureHelp - No ScriptParseInfo.ParseResult for {scriptFile}");

            // return null if there isn't a tooltip for the current location
            return null;
        }

        /// <summary>
        /// Return the completion item list for the current text position.
        /// This method does not await cache builds since it expects to return quickly
        /// </summary>
        /// <param name="textDocumentPosition"></param>
        public virtual async Task<CompletionItem[]> GetCompletionItems(
            TextDocumentPosition textDocumentPosition,
            ScriptFile scriptFile,
            ConnectionInfoBase connInfo,
            CancellationToken cancellationToken = default)
        {
            // initialize some state to parse and bind the current script file
            this.currentCompletionParseInfo = null;
            CompletionItem[] resultCompletionItems = null;
            CompletionService completionService = new CompletionService(BindingQueue)
            {
                HardTimeout = this.CurrentWorkspaceSettings.CompletionTimeoutInMilliseconds
            };
            bool useLowerCaseSuggestions = this.CurrentWorkspaceSettings.FormatKeywordCasing == Microsoft.SqlTools.LanguageService.Formatter.CasingOptions.Lowercase;

            // get the current script parse info object
            ScriptParseInfo scriptParseInfo = GetScriptParseInfo(scriptFile.ClientUri);

            if (scriptParseInfo == null)
            {
                var scriptDocInfo = ScriptDocumentInfo.CreateDefaultDocumentInfo(textDocumentPosition, scriptFile);
                resultCompletionItems = AutoCompleteHelper.GetDefaultCompletionItems(scriptDocInfo, useLowerCaseSuggestions);
                //call completion extensions only for default completion list
                resultCompletionItems = await ApplyCompletionExtensions(connInfo, resultCompletionItems, scriptDocInfo);
                Logger.Verbose($"Sending default items for {scriptFile.ClientUri} as no ScriptParseInfo was found");
                return resultCompletionItems;
            }

            // reparse and bind the SQL statement if needed
            if (RequiresReparse(scriptParseInfo, scriptFile))
            {
                // Parsing a very large script allocates enough that doing it on every keystroke causes GC stalls
                // and laggy typing. For large scripts, don't parse inline: return the default list now and let a
                // debounced background parse refresh the cached result, so a request after a brief pause is
                // accurate. Never proceed with a stale tree here — cursor positions are computed against the
                // current text, so a mismatched tree would locate the wrong token. The fast path relies on the
                // debounced diagnostics parse to refresh the cached tree, so only take it when diagnostics are
                // enabled; otherwise nothing would ever refresh the tree and completion would stay stuck on the
                // default list.
                if (CurrentWorkspaceSettings.IsLargeScriptOptimizationEnabled
                    && CurrentWorkspaceSettings.IsDiagnosticsEnabled
                    && (scriptFile.Contents?.Length ?? 0) > LargeScriptCompletionThresholdChars)
                {
                    ScriptDocumentInfo largeDocInfo = ScriptDocumentInfo.CreateDefaultDocumentInfo(textDocumentPosition, scriptFile);
                    CompletionItem[] largeDefaultItems = AutoCompleteHelper.GetDefaultCompletionItems(largeDocInfo, useLowerCaseSuggestions);
                    return await ApplyCompletionExtensions(connInfo, largeDefaultItems, largeDocInfo);
                }

                ParseResult parseResult = await ParseAndBind(scriptFile, connInfo);
                if (parseResult == null || RequiresReparse(scriptParseInfo, scriptFile))
                {
                    Logger.Verbose($"Stopping completion for {scriptFile.ClientUri} because the required reparse did not produce a current parse result");
                    return null;
                }

                Logger.Verbose($"Reparsed script for {scriptFile.ClientUri} in GetCompletionItems");
            }

            if (cancellationToken.IsCancellationRequested)
            {
                Logger.Verbose($"Cancellation requested for {scriptFile.ClientUri} in GetCompletionItems");
                return null;
            }

            ScriptDocumentInfo scriptDocumentInfo;
            Stopwatch buildingMetadataLockStopwatch = Stopwatch.StartNew();
            if (!await scriptParseInfo.BuildingMetadataLock.TryEnterAsync(ConnectedBindingQueue.BindingTimeout))
            {
                Logger.Warning($"Completion for '{scriptFile.ClientUri}' timed out after {buildingMetadataLockStopwatch.ElapsedMilliseconds} ms waiting for BuildingMetadataLock");
                return null;
            }

            long buildingMetadataLockWaitMs = buildingMetadataLockStopwatch.ElapsedMilliseconds;
            buildingMetadataLockStopwatch.Restart();
            Logger.Verbose($"Completion for '{scriptFile.ClientUri}' acquired BuildingMetadataLock after {buildingMetadataLockWaitMs} ms");
            try
            {
                if (RequiresReparse(scriptParseInfo, scriptFile))
                {
                    return null;
                }

                scriptDocumentInfo = new ScriptDocumentInfo(textDocumentPosition, scriptFile, scriptParseInfo);
            }
            finally
            {
                scriptParseInfo.BuildingMetadataLock.Exit();
                Logger.Verbose($"Completion for '{scriptFile.ClientUri}' released BuildingMetadataLock after holding it for {buildingMetadataLockStopwatch.ElapsedMilliseconds} ms");
            }

            // if the parse failed then return the default list
            if (scriptParseInfo.ParseResult == null)
            {
                resultCompletionItems = AutoCompleteHelper.GetDefaultCompletionItems(scriptDocumentInfo, useLowerCaseSuggestions);
                //call completion extensions only for default completion list
                resultCompletionItems = await ApplyCompletionExtensions(connInfo, resultCompletionItems, scriptDocumentInfo);
                Logger.Verbose($"Sending default items for {scriptFile.ClientUri} as parse result was null");
                return resultCompletionItems;
            }

            AutoCompletionResult result = await completionService.CreateCompletions(connInfo, scriptDocumentInfo, useLowerCaseSuggestions);
            if (result == null)
            {
                Logger.Verbose($"Stopping completion for {scriptFile.ClientUri} because the binding operation timed out");
                return null;
            }

            // A newer request may have cancelled us while we were in CreateCompletions.
            // Bail out so we don't overwrite currentCompletionParseInfo with stale data.
            if (cancellationToken.IsCancellationRequested || RequiresReparse(scriptParseInfo, scriptFile))
            {
                Logger.Verbose($"Stopping stale completion for {scriptFile.ClientUri}");
                return null;
            }

            resultCompletionItems = result.CompletionItems;


            // if there are no completions then provide the default list
            if (resultCompletionItems == null)
            {
                resultCompletionItems = AutoCompleteHelper.GetDefaultCompletionItems(scriptDocumentInfo, useLowerCaseSuggestions);
                //call completion extensions only for default completion list
                resultCompletionItems = await ApplyCompletionExtensions(connInfo, resultCompletionItems, scriptDocumentInfo);
                Logger.Verbose($"Sending default items for {scriptFile.ClientUri} as no completions were found");
            }

            if (cancellationToken.IsCancellationRequested || RequiresReparse(scriptParseInfo, scriptFile))
            {
                return null;
            }

            this.currentCompletionParseInfo = scriptParseInfo;
            return resultCompletionItems;
        }

        /// <summary>
        /// Run all completion extensions
        /// </summary>
        /// <param name="connInfo"></param>
        /// <param name="resultCompletionItems"></param>
        /// <param name="scriptDocumentInfo"></param>
        /// <returns></returns>
        private async Task<CompletionItem[]> ApplyCompletionExtensions(ConnectionInfoBase connInfo, CompletionItem[] resultCompletionItems, ScriptDocumentInfo scriptDocumentInfo)
        {
            //invoke the completion extensions
            foreach (var completionExt in completionExtensions.Values)
            {
                var cancellationTokenSource = new CancellationTokenSource();
                cancellationTokenSource.CancelAfter(CompletionExtTimeout);
                var cancellationToken = cancellationTokenSource.Token;
                try
                {
                    resultCompletionItems = await completionExt.HandleCompletionAsync(connInfo, scriptDocumentInfo, resultCompletionItems, cancellationToken).WithTimeout(CompletionExtTimeout);
                }
                catch (Exception e)
                {
                    Logger.Error(string.Format("Exception in calling completion extension {0}:\n{1}", completionExt.Name, e.ToString()));
                }

                cancellationTokenSource.Dispose();
            }

            return resultCompletionItems;
        }

        #endregion

        #region Diagnostic Provider methods

        /// <summary>
        /// Checks for non T-SQL syntax within the Parse Result, and
        /// sends notification if non T-SQL syntax is detected
        /// Public for testing purposes
        /// </summary>
        /// <param name="uri"></param>
        /// <param name="parseResult"></param>
        public async Task<bool> CheckForNonTSqlLanguage(string uri, ParseResult parseResult)
        {
            if (parseResult?.Script == null)
            {
                return false;
            }

            if (parseResult.Errors.Count() >= TSqlDetectionConstants.SqlFileErrorLimit)
            {
                await ServiceHostInstance.SendEvent(
                                   NonTSqlNotification.Type,
                                   new NonTSqlParams
                                   {
                                       OwnerUri = uri,
                                       NonTSqlKeyword = null,
                                   });
                return true;
            }

            HashSet<string> identifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IList<SqlIdentifier> scriptIdentifiers = parseResult.Script.RetrieveAllIdentifiers();
            foreach (SqlIdentifier identifier in scriptIdentifiers)
            {
                identifiers.Add(identifier.ToString());
            }

            int count = 0;
            string[] nonTSqlKeywords = new string[TSqlDetectionConstants.NonTSqlKeywordLimit];
            foreach (Token token in parseResult.Script.Tokens)
            {
                if (token.IsSignificant && TSqlDetectionConstants.Keywords.Contains(token.Text) && !identifiers.Contains(token.Text))
                {
                    nonTSqlKeywords[count] = token.Text;
                    count++;
                    if (count == TSqlDetectionConstants.NonTSqlKeywordLimit)
                    {
                        await ServiceHostInstance.SendEvent(
                        NonTSqlNotification.Type,
                        new NonTSqlParams
                        {
                            OwnerUri = uri,
                            NonTSqlKeyword = string.Join(", ", nonTSqlKeywords)
                        });
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Returns true if the error message matches the SqlParser "already exists" bind error:
        ///   "There is already an object named 'Foo' in the database."
        /// </summary>
        private static bool IsAlreadyExistsError(string message)
            => message != null && message.IndexOf("already an object named '", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>
        /// Extracts the schema-qualified object name directly from the SQL source using the
        /// error's character offsets (e.g. "[dbo].[Table1]" → "dbo.Table1").
        /// Falls back to null if the offsets are out of range.
        /// </summary>
        private static string ExtractQualifiedNameFromError(ErrorBase error, string scriptSql)
        {
            if (scriptSql == null || error.Start.Offset < 0) return null;
            int start = error.Start.Offset;
            int end = error.End.Offset + 1; // End offset is inclusive
            if (end > scriptSql.Length || end <= start) return null;
            // Strip SQL brackets and whitespace: "[dbo].[Table1]" → "dbo.Table1", "Foo" stays "Foo"
            return scriptSql.Substring(start, end - start)
                            .Replace("[", "")
                            .Replace("]", "")
                            .Trim();
        }

        private static ScriptFileMarker CreateMarkerFromError(ErrorBase error, string filePath)
            => new ScriptFileMarker()
            {
                Message = error.Message,
                Level = ScriptFileMarkerLevel.Error,
                ScriptRegion = new ScriptRegion()
                {
                    File = filePath,
                    StartLineNumber = error.Start.LineNumber,
                    StartColumnNumber = error.Start.ColumnNumber,
                    StartOffset = 0,
                    EndLineNumber = error.End.LineNumber,
                    EndColumnNumber = error.End.ColumnNumber,
                    EndOffset = 0
                }
            };

        /// <summary>
        /// Gets a list of semantic diagnostic marks for the provided script file
        /// </summary>
        /// <param name="scriptFile"></param>
        internal async Task<ScriptFileMarker[]> GetSemanticMarkers(ScriptFile scriptFile)
        {
            ConnectionInfoBase connInfo;
            ConnectionServiceInstance.TryFindConnection(
                scriptFile.ClientUri,
                out connInfo);
            var parseResult = await ParseAndBind(scriptFile, connInfo);

            _ = CheckForNonTSqlLanguage(scriptFile.ClientUri, parseResult);

            // For project files the binder fires spurious "already exists" bind errors because
            // every DDL object in the edited file is also pre-loaded into the TSqlModel (own-
            // reflection false positive).  Strategy:
            //   • Non-bind errors (syntax / parse) → always surface.
            //   • Bind errors → only surface when the referenced name is genuinely duplicated
            //     across 2 or more distinct (SourceFile, StartLine) entries in the TSqlModel,
            //     i.e. the same object really is defined more than once in the project.
            ScriptParseInfo parseInfo = GetScriptParseInfo(scriptFile.ClientUri);
            if (parseInfo?.IsProject == true)
            {
                if (parseResult?.Errors == null || !parseResult.Errors.Any())
                    return Array.Empty<ScriptFileMarker>();

                string contextKey = parseInfo.ConnectionKey;
                string? projectUri = (contextKey != null && contextKey.StartsWith(ProjectContextKeyPrefix, StringComparison.Ordinal))
                    ? contextKey.Substring(ProjectContextKeyPrefix.Length)
                    : null;

                var projectMarkers = new List<ScriptFileMarker>();
                foreach (var error in parseResult.Errors)
                {
                    // "already exists" bind errors are false positives for project files:
                    // the binder sees DDL objects as duplicates because they are pre-loaded
                    // into the TSqlModel. Only surface them when the object is genuinely
                    // defined in multiple files.
                    if (IsAlreadyExistsError(error.Message))
                    {
                        // Extract schema-qualified name from the SQL source using the error's
                        // character offsets: "[dbo].[Table1]" → "dbo.Table1"
                        string scriptSql = parseResult.Script?.Sql;
                        string lookupName = ExtractQualifiedNameFromError(error, scriptSql);
                        // Suppress only when we can verify this is not a real duplicate.
                        // If lookupName is null/empty or project state is unavailable, keep the
                        // diagnostic rather than risking suppression of a real error.
                        if (projectUri != null
                            && ProjectIntelliSenseService.TryIsDuplicate(projectUri, lookupName, out bool isDuplicate)
                            && !isDuplicate)
                        {
                            continue;
                        }
                    }
                    projectMarkers.Add(CreateMarkerFromError(error, scriptFile.FilePath));
                }
                return projectMarkers.ToArray();
            }

            // build a list of SQL script file markers from the errors
            List<ScriptFileMarker> markers = new List<ScriptFileMarker>();
            if (parseResult != null && parseResult.Errors != null)
            {
                foreach (var error in parseResult.Errors)
                {
                    markers.Add(CreateMarkerFromError(error, scriptFile.FilePath));
                }
            }

            if (CurrentWorkspaceSettings.IsAlwaysEncryptedParameterizationEnabled)
            {
                markers.AddRange(SqlParameterizer.CodeSense(scriptFile.Contents));
            }

            return markers.ToArray();
        }

        /// <summary>
        /// Runs script diagnostics on changed files
        /// </summary>
        /// <param name="filesToAnalyze"></param>
        /// <param name="eventContext"></param>
        private Task RunScriptDiagnostics(ScriptFile[] filesToAnalyze, EventContext eventContext)
        {
            if (!CurrentWorkspaceSettings.IsDiagnosticsEnabled)
            {
                // If the user has disabled script analysis, skip it entirely
                return Task.FromResult(true);
            }

            // If there's an existing task, attempt to cancel it
            try
            {
                if (existingRequestCancellation != null)
                {
                    // Try to cancel the request
                    existingRequestCancellation.Cancel();

                    // If cancellation didn't throw an exception,
                    // clean up the existing token
                    existingRequestCancellation.Dispose();
                    existingRequestCancellation = null;
                }
            }
            catch (Exception e)
            {
                Logger.Error(string.Format("Exception while cancelling analysis task:\n\n{0}", e.ToString()));

                TaskCompletionSource<bool> cancelTask = new TaskCompletionSource<bool>();
                cancelTask.SetCanceled();
                return cancelTask.Task;
            }

            // Create a fresh cancellation token and then start the task.
            // We create this on a different TaskScheduler so that we
            // don't block the main message loop thread.
            existingRequestCancellation = new CancellationTokenSource();
            // Capture the token now; a newer request may replace the field before the task starts.
            CancellationToken cancellationToken = existingRequestCancellation.Token;
            // Large scripts take much longer to parse, so debounce them longer: only refresh after the user has
            // truly stopped typing, so resuming after a brief pause doesn't collide with an in-flight parse.
            int diagnosticParseDelay = CurrentWorkspaceSettings.IsLargeScriptOptimizationEnabled
                && filesToAnalyze.Any(f => (f?.Contents?.Length ?? 0) > LargeScriptCompletionThresholdChars)
                ? LargeScriptDiagnosticParseDelay
                : DiagnosticParseDelay;
            Task.Factory.StartNew(
                () =>
                    this.DelayedDiagnosticsTask = DelayThenInvokeDiagnostics(
                        diagnosticParseDelay,
                        filesToAnalyze,
                        eventContext,
                        cancellationToken),
                CancellationToken.None,
                TaskCreationOptions.None,
                TaskScheduler.Default);

            return Task.FromResult(true);
        }

        /// <summary>
        /// Actually run the script diagnostics after waiting for some small delay
        /// </summary>
        /// <param name="delayMilliseconds"></param>
        /// <param name="filesToAnalyze"></param>
        /// <param name="eventContext"></param>
        /// <param name="cancellationToken"></param>
        internal async Task DelayThenInvokeDiagnostics(
            int delayMilliseconds,
            ScriptFile[] filesToAnalyze,
            EventContext eventContext,
            CancellationToken cancellationToken)
        {
            // First of all, wait for the desired delay period before
            // analyzing the provided list of files
            try
            {
                await Task.Delay(delayMilliseconds, cancellationToken);
            }
            catch (TaskCanceledException)
            {
                // If the task is cancelled, exit directly
                return;
            }

            // If we've made it past the delay period then the first file is
            // analyzed and published regardless of the cancellation token.
            // This could happen when the user stops typing for long enough
            // that the delay period ends but then starts typing while analysis
            // is going on.  It makes sense to send back the results from the
            // first delay period while the second one is ticking away.
            //
            // Further files are analyzed one at a time, and only while this request is
            // the newest: each analysis blocks a pool thread until the binding queue,
            // which runs on the same pool, has processed it.
            bool analysisStarted = false;

            // Get the requested files
            foreach (ScriptFile scriptFile in filesToAnalyze)
            {
                if (analysisStarted && cancellationToken.IsCancellationRequested)
                {
                    Logger.Verbose("Diagnostics request superseded by a newer one; skipping the remaining files");
                    return;
                }

                try
                {
                    if (IsPreviewWindow(scriptFile))
                    {
                        continue;
                    }
                    else if (ShouldSkipNonMssqlFile(scriptFile.ClientUri))
                    {
                        // Clear out any existing markers in case file type was changed
                        await DiagnosticsHelper.ClearScriptDiagnostics(scriptFile.ClientUri, eventContext);
                        continue;
                    }

                    Logger.Verbose("Analyzing script file: " + scriptFile.FilePath);
                    analysisStarted = true;

                    // This runs on the thread pool, so awaiting does not hold up the message loop.
                    await PublishSemanticMarkersAsync(scriptFile, GetSemanticMarkers(scriptFile), eventContext);
                }
                catch (Exception e)
                {
                    // If any errors occur while analyzing a script file then just log it and move on so
                    // we at least try to analyze the other files
                    Logger.Error($"Error while analyzing script file {scriptFile.FilePath}: {e}");
                }

            }
        }

        internal async Task PublishSemanticMarkersAsync(
            ScriptFile scriptFile,
            Task<ScriptFileMarker[]> semanticMarkersTask,
            EventContext eventContext)
        {
            try
            {
                ScriptFileMarker[] semanticMarkers = await semanticMarkersTask;
                Logger.Verbose($"Analysis complete for script file: {scriptFile.FilePath}");

                // Serialize the final flavor check and publish with flavor changes so completed analysis cannot
                // publish stale diagnostics after the document transitions to SQLCMD mode.
                await RunSerializedByUriAsync(
                    scriptFile.ClientUri,
                    async () =>
                    {
                        if (!ShouldSkipNonMssqlFile(scriptFile.ClientUri))
                        {
                            await DiagnosticsHelper.PublishScriptDiagnostics(scriptFile, semanticMarkers, eventContext);
                        }
                    });
            }
            catch (Exception ex)
            {
                Logger.Error($"Error analyzing script file {scriptFile.FilePath}: {ex}");
            }
        }

        #endregion

        /// <summary>
        /// Adds a new or updates an existing script parse info instance in local cache
        /// </summary>
        /// <param name="uri"></param>
        /// <param name="scriptInfo"></param>
        internal void AddOrUpdateScriptParseInfo(string uri, ScriptParseInfo scriptInfo)
        {
            lock (this.parseMapLock)
            {
                if (this.ScriptParseInfoMap.ContainsKey(uri))
                {
                    Logger.Verbose($"Updating ScriptParseInfo for uri {uri}");
                    this.ScriptParseInfoMap[uri] = scriptInfo;
                }
                else
                {
                    Logger.Verbose($"Adding ScriptParseInfo for uri {uri}");
                    this.ScriptParseInfoMap.TryAdd(uri, scriptInfo);
                }

            }
        }

        /// <summary>
        /// Gets a script parse info object for a file from the local cache
        /// Internal for testing purposes only
        /// </summary>
        /// <param name="uri"></param>
        /// <param name="createIfNotExists">Creates a new instance if one doesn't exist</param>
        internal ScriptParseInfo? GetScriptParseInfo(string uri, bool createIfNotExists = false)
        {
            // Normalize: decode percent-encoded chars (e.g. %3A -> :) so that
            // file:///c%3A/... (VS Code) and file:///C:/... (new Uri().AbsoluteUri) map to the same key.
            uri = Uri.UnescapeDataString(uri);
            lock (this.parseMapLock)
            {
                if (this.ScriptParseInfoMap.TryGetValue(uri, out ScriptParseInfo value))
                {
                    Logger.Verbose($"Found ScriptParseInfo for uri {uri}");
                    return value;
                }
                else if (createIfNotExists)
                {
                    Logger.Verbose($"ScriptParseInfo for uri {uri} did not exist, creating new one");
                    // create a new script parse info object and initialize with the current settings
                    ScriptParseInfo scriptInfo = new ScriptParseInfo();
                    this.ScriptParseInfoMap.TryAdd(uri, scriptInfo);
                    return scriptInfo;
                }
                else
                {
                    Logger.Verbose($"Could not find ScriptParseInfo for uri {uri}");
                    return null;
                }
            }
        }

        private ParseOptions GetParseOptionsForDocument(string uri, ParseOptions baseParseOptions)
        {
            if (string.IsNullOrEmpty(uri)
                || !batchSeparatorByUri.TryGetValue(NormalizeUri(uri), out string batchSeparator)
                || string.Equals(batchSeparator, baseParseOptions.BatchSeparator, StringComparison.OrdinalIgnoreCase))
            {
                return baseParseOptions;
            }

            return new ParseOptions(
                batchSeparator,
                baseParseOptions.IsQuotedIdentifierSet,
                baseParseOptions.CompatibilityLevel,
                baseParseOptions.TransactSqlVersion);
        }

        private static string NormalizeUri(string uri)
        {
            try
            {
                return Uri.UnescapeDataString(uri);
            }
            catch (ArgumentException)
            {
                // Fall back if the client sends a malformed percent-encoded URI.
                return uri;
            }
        }

        internal bool RemoveScriptParseInfo(string uri)
        {
            lock (this.parseMapLock)
            {
                Logger.Verbose($"Removing ScriptParseInfo for uri {uri}");
                return this.ScriptParseInfoMap.TryRemove(uri, out _);
            }
        }

        /// <summary>
        /// Returns a flag indicating if the ScriptFile refers to the output window.
        /// </summary>
        /// <param name="scriptFile"></param>
        internal bool IsPreviewWindow(ScriptFile scriptFile)
        {
            if (scriptFile != null && !string.IsNullOrWhiteSpace(scriptFile.ClientUri))
            {
                return scriptFile.ClientUri.StartsWith("tsqloutput:");
            }
            else
            {
                return false;
            }
        }

        internal void DeletePeekDefinitionScripts()
        {
            // Delete temp folder created to store peek definition scripts
            try
            {
                if (Directory.Exists(PeekDefinitionTempFolder.TempFolderPath))
                {
                    Directory.Delete(PeekDefinitionTempFolder.TempFolderPath, recursive: true);
                }
            }
            catch (Exception)
            {
                // Swallow exception, do nothing
            }
        }

        /// <summary>
        /// Converts an OS-native absolute path to a <c>file://</c> URI string, normalising
        /// Windows-style backslash separators first. Works correctly on all platforms:
        /// Windows paths (<c>C:\path\file.sql</c>) and Unix paths (<c>/home/user/file.sql</c>)
        /// both produce well-formed <c>file:///...</c> URIs.
        /// </summary>
        private static string LocalPathToFileUri(string localPath)
        {
            // Use UriBuilder so the path is percent-encoded correctly (e.g. '#' or '?' in file
            // names become %23 / %3F rather than being treated as URI fragment/query separators).
            // UriBuilder.Path expects a forward-slash path; normalise Windows backslashes first.
            string p = localPath.Replace('\\', '/');
            // Ensure a leading '/' — UriBuilder requires an absolute path.
            // Windows paths like "c:/Users/..." become "/c:/Users/..." here.
            if (p.Length > 0 && p[0] != '/')
                p = "/" + p;
            var builder = new UriBuilder { Scheme = Uri.UriSchemeFile, Host = string.Empty, Path = p };
            return builder.Uri.AbsoluteUri;
        }

        internal sealed class StatementParseInfo
        {
            public string StatementText { get; set; }

            public BufferRange StatementRange { get; set; }
        }

        internal string ParseStatementAtPosition(string sql, int line, int column)
        {
            return ParseStatementAtPositionInfo(sql, line, column)?.StatementText ?? string.Empty;
        }

        internal StatementParseInfo ParseStatementAtPositionInfo(string sql, int line, int column)
        {
            // adjust from 0-based to 1-based index
            int parserLine = line + 1;
            int parserColumn = column + 1;

            // parse current SQL file contents to retrieve a list of errors
            ParseResult parseResult = Parser.Parse(sql, this.DefaultParseOptions);
            SqlStatement statement = GetStatementAtPosition(parseResult, parserLine, parserColumn);
            if (statement == null)
            {
                return null;
            }

            return new StatementParseInfo
            {
                StatementText = statement.Sql,
                StatementRange = new BufferRange(
                    statement.StartLocation.LineNumber,
                    statement.StartLocation.ColumnNumber,
                    statement.EndLocation.LineNumber,
                    statement.EndLocation.ColumnNumber)
            };
        }

        private static SqlStatement GetStatementAtPosition(ParseResult parseResult, int parserLine, int parserColumn)
        {
            if (parseResult?.Script?.Batches == null)
            {
                return null;
            }

            foreach (var batch in parseResult.Script.Batches)
            {
                if (batch.Statements == null)
                {
                    continue;
                }

                // If there is a single statement on the line, track it so that we can return it regardless of where the user's cursor is
                SqlStatement lineStatement = null;
                bool? lineHasSingleStatement = null;

                // check if the batch matches parameters
                if (batch.StartLocation.LineNumber <= parserLine
                    && batch.EndLocation.LineNumber >= parserLine)
                {
                    foreach (var statement in batch.Statements)
                    {
                        // check if the statement matches parameters
                        if (statement.StartLocation.LineNumber <= parserLine
                            && statement.EndLocation.LineNumber >= parserLine)
                        {
                            if (statement.EndLocation.LineNumber == parserLine && statement.EndLocation.ColumnNumber < parserColumn
                                || statement.StartLocation.LineNumber == parserLine && statement.StartLocation.ColumnNumber > parserColumn)
                            {
                                if (lineHasSingleStatement == null)
                                {
                                    lineHasSingleStatement = true;
                                    lineStatement = statement;
                                }
                                else if (lineHasSingleStatement == true)
                                {
                                    lineHasSingleStatement = false;
                                }
                                continue;
                            }
                            return statement;
                        }
                    }
                }

                if (lineHasSingleStatement == true)
                {
                    return lineStatement;
                }
            }

            return null;
        }

        public void Dispose()
        {
            if (bindingQueue != null)
            {
                bindingQueue.Dispose();
            }
        }
    }
}
