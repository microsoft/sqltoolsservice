//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable
using System;
using System.Threading.Tasks;
using Microsoft.SqlTools.Hosting.Protocol;
using Microsoft.SqlTools.ServiceLayer.Connection;
using Microsoft.SqlTools.ServiceLayer.ObjectManagement.Contracts;
using System.Collections.Generic;
using System.Collections.Concurrent;
using Microsoft.SqlTools.ServiceLayer.Management;
using System.Linq;
using Microsoft.SqlTools.ServiceLayer.ObjectManagement.PermissionsData;
using Microsoft.SqlTools.ServiceLayer.TaskServices;

namespace Microsoft.SqlTools.ServiceLayer.ObjectManagement
{
    /// <summary>
    /// Main class for ObjectManagement Service functionality
    /// </summary>
    public class ObjectManagementService
    {
        public const string ApplicationName = "object-management";
        private static Lazy<ObjectManagementService> objectManagementServiceInstance = new Lazy<ObjectManagementService>(() => new ObjectManagementService());
        public static ObjectManagementService Instance => objectManagementServiceInstance.Value;
        public static ConnectionService connectionService;
        private IProtocolEndpoint serviceHost;
        // The handlers load SMO and their object types when they are created, so they are created on
        // the first object management request rather than while the service host starts.
        private readonly Lazy<List<IObjectTypeHandler>> objectTypeHandlers = new Lazy<List<IObjectTypeHandler>>(CreateObjectTypeHandlers);
        private ConcurrentDictionary<string, SqlObjectViewContext> contextMap = new ConcurrentDictionary<string, SqlObjectViewContext>();

        public ObjectManagementService()
        {
        }

        private static List<IObjectTypeHandler> CreateObjectTypeHandlers()
        {
            return new List<IObjectTypeHandler>
            {
                new CommonObjectTypeHandler(ConnectionService.Instance),
                new LoginHandler(ConnectionService.Instance),
                new UserHandler(ConnectionService.Instance),
                new CredentialHandler(ConnectionService.Instance),
                new AppRoleHandler(ConnectionService.Instance),
                new DatabaseRoleHandler(ConnectionService.Instance),
                new ServerRoleHandler(ConnectionService.Instance),
                new DatabaseHandler(ConnectionService.Instance),
                new ServerHandler(ConnectionService.Instance),
            };
        }

        /// <summary>
        /// Internal for testing purposes only
        /// </summary>
        internal static ConnectionService ConnectionServiceInstance
        {
            get
            {
                connectionService ??= ConnectionService.Instance;
                return connectionService;
            }
            set
            {
                connectionService = value;
            }
        }

        public void InitializeService(IProtocolEndpoint serviceHost)
        {
            this.serviceHost = serviceHost;
            this.serviceHost.SetRequestHandler(RenameRequest.Type, HandleRenameRequest, true);
            this.serviceHost.SetRequestHandler(DropRequest.Type, HandleDropRequest, true);
            this.serviceHost.SetRequestHandler(CreateCredentialRequest.Type, HandleCreateCredentialRequest, true);
            this.serviceHost.SetRequestHandler(GetCredentialNamesRequest.Type, HandleGetCredentialNamesRequest, true);
            this.serviceHost.SetRequestHandler(InitializeViewRequest.Type, HandleInitializeViewRequest, true);
            this.serviceHost.SetRequestHandler(SaveObjectRequest.Type, HandleSaveObjectRequest, true);
            this.serviceHost.SetRequestHandler(ScriptObjectRequest.Type, HandleScriptObjectRequest, true);
            this.serviceHost.SetRequestHandler(DisposeViewRequest.Type, HandleDisposeViewRequest, true);
            this.serviceHost.SetRequestHandler(SearchRequest.Type, HandleSearchRequest, true);
            this.serviceHost.SetRequestHandler(DetachDatabaseRequest.Type, HandleDetachDatabaseRequest, true);
            this.serviceHost.SetRequestHandler(AttachDatabaseRequest.Type, HandleAttachDatabaseRequest, true);
            this.serviceHost.SetRequestHandler(DropDatabaseRequest.Type, HandleDropDatabaseRequest, true);
            this.serviceHost.SetRequestHandler(RenameDatabaseRequest.Type, HandleRenameDatabaseRequest, true);
            this.serviceHost.SetRequestHandler(PurgeQueryStoreDataRequest.Type, HandlePurgeQueryStoreDataRequest, true);
        }

        internal async Task HandleRenameRequest(RenameRequestParams requestParams, RequestContext<RenameRequestResponse> requestContext)
        {
            var handler = this.GetObjectTypeHandler(requestParams.ObjectType);
            await handler.Rename(requestParams.ConnectionUri, requestParams.ObjectUrn, requestParams.NewName);
            await requestContext.SendResult(new RenameRequestResponse());
        }

        internal async Task HandleRenameDatabaseRequest(RenameDatabaseRequestParams requestParams, RequestContext<RenameDatabaseResponse> requestContext)
        {
            var handler = this.GetObjectTypeHandler(SqlObjectType.Database) as DatabaseHandler;
            var operation = new RenameDatabaseOperation(handler, requestParams);

            if (requestParams.GenerateScript)
            {
                operation.Execute(TaskExecutionMode.Script);
                await requestContext.SendResult(new RenameDatabaseResponse
                {
                    Script = operation.ScriptContent ?? string.Empty,
                });
                return;
            }

            ConnectionInfo connInfo;
            ConnectionServiceInstance.TryFindConnection(requestParams.ConnectionUri, out connInfo);
            TaskMetadata metadata = new TaskMetadata
            {
                Name = operation.TaskName,
                Description = operation.TaskDescription,
                TaskExecutionMode = TaskExecutionMode.Execute,
                ServerName = connInfo?.ConnectionDetails?.ServerName,
                DatabaseName = requestParams.NewName ?? connInfo?.ConnectionDetails?.DatabaseName,
                TaskOperation = operation,
                OwnerUri = requestParams.ConnectionUri,
                OperationName = typeof(RenameDatabaseOperation).Name,
            };
            SqlTask sqlTask = SqlTaskManager.Instance.CreateTask<SqlTask>(metadata);
            TaskExecutionResult taskResult = await RunTaskAsync(sqlTask);

            await requestContext.SendResult(new RenameDatabaseResponse
            {
                TaskId = taskResult.TaskId,
                ErrorMessage = taskResult.ErrorMessage,
            });
        }

        internal async Task HandleDropRequest(DropRequestParams requestParams, RequestContext<DropRequestResponse> requestContext)
        {
            var handler = this.GetObjectTypeHandler(requestParams.ObjectType);
            await handler.Drop(requestParams.ConnectionUri, requestParams.ObjectUrn, requestParams.ThrowIfNotExist);
            await requestContext.SendResult(new DropRequestResponse());
        }

        internal async Task HandleCreateCredentialRequest(CreateCredentialRequestParams requestParams, RequestContext<CreateCredentialRequestResponse> requestContext)
        {
            var handler = this.GetObjectTypeHandler(SqlObjectType.Credential) as CredentialHandler;
            await handler.Create(requestParams);
            await requestContext.SendResult(new CreateCredentialRequestResponse());
        }

        internal async Task HandleGetCredentialNamesRequest(GetCredentialNamesRequestParams requestParams, RequestContext<List<string>> requestContext)
        {
            var handler = this.GetObjectTypeHandler(SqlObjectType.Credential) as CredentialHandler;
            var credentials = handler.GetCredentialNames(requestParams);
            await requestContext.SendResult(credentials);
        }

        internal async Task HandleInitializeViewRequest(InitializeViewRequestParams requestParams, RequestContext<SqlObjectViewInfo> requestContext)
        {
            var handler = this.GetObjectTypeHandler(requestParams.ObjectType);
            var result = await handler.InitializeObjectView(requestParams);
            contextMap[requestParams.ContextId] = result.Context;
            await requestContext.SendResult(result.ViewInfo);
        }

        internal async Task HandleSaveObjectRequest(SaveObjectRequestParams requestParams, RequestContext<SaveObjectRequestResponse> requestContext)
        {
            var context = this.GetContext(requestParams.ContextId);
            var handler = this.GetObjectTypeHandler(context.Parameters.ObjectType);
            var obj = requestParams.Object.ToObject(handler.GetObjectType()) as SqlObject;
            var saveOperation = new SaveObjectOperation(handler, context, obj);

            ConnectionInfo connInfo;
            ConnectionServiceInstance.TryFindConnection(context.Parameters.ConnectionUri, out connInfo);

            TaskMetadata metadata = new TaskMetadata
            {
                Name = saveOperation.TaskName,
                Description = saveOperation.TaskDescription,
                TaskExecutionMode = TaskExecutionMode.Execute,
                ServerName = connInfo?.ConnectionDetails?.ServerName,
                DatabaseName = saveOperation.TargetDatabaseName ?? connInfo?.ConnectionDetails?.DatabaseName,
                TaskOperation = saveOperation,
                OwnerUri = context.Parameters.ConnectionUri,
                OperationName = typeof(SaveObjectOperation).Name,
            };

            SqlTask sqlTask = SqlTaskManager.Instance.CreateTask<SqlTask>(metadata);
            TaskExecutionResult taskResult = await RunTaskAsync(sqlTask, saveOperation.ExecutionException);

            await requestContext.SendResult(new SaveObjectRequestResponse
            {
                TaskId = taskResult.TaskId,
                ErrorMessage = taskResult.ErrorMessage,
            });
        }

        internal async Task HandleScriptObjectRequest(ScriptObjectRequestParams requestParams, RequestContext<string> requestContext)
        {
            var context = this.GetContext(requestParams.ContextId);
            var handler = this.GetObjectTypeHandler(context.Parameters.ObjectType);
            var obj = requestParams.Object.ToObject(handler.GetObjectType());
            var script = await handler.Script(context, obj as SqlObject);
            await requestContext.SendResult(script);
        }

        internal async Task HandleDisposeViewRequest(DisposeViewRequestParams requestParams, RequestContext<DisposeViewRequestResponse> requestContext)
        {
            SqlObjectViewContext context;
            if (contextMap.Remove(requestParams.ContextId, out context))
            {
                context.Dispose();
            }
            await requestContext.SendResult(new DisposeViewRequestResponse());
        }

        internal async Task HandleSearchRequest(SearchRequestParams requestParams, RequestContext<SearchResultItem[]> requestContext)
        {
            var context = this.GetContext(requestParams.ContextId);
            ConnectionInfo connInfo;
            ConnectionService.Instance.TryFindConnection(context.Parameters.ConnectionUri, out connInfo);
            if (connInfo == null)
            {
                throw new ArgumentException("Invalid ConnectionUri");
            }

            CDataContainer dataContainer = CDataContainer.CreateDataContainer(connInfo, databaseExists: true);

            List<SearchResultItem> res = new List<SearchResultItem>();
            var schemaTypes = SecurableUtils.GetSchemaTypes(dataContainer.Server).Select(Securable.GetSearchableObjectType).ToHashSet();

            foreach (string type in requestParams.ObjectTypes)
            {
                SearchableObjectCollection result = new SearchableObjectCollection();
                SearchableObjectType searchableObjectType = SecurableUtils.ConvertPotentialSqlObjectTypeToSearchableObjectType(type);

                if (searchableObjectType == SearchableObjectType.LastType)
                {
                    continue;
                }

                // only schema-Scoped securableTypes support schema level search
                if (!string.IsNullOrEmpty(requestParams.Schema) && !schemaTypes.Contains(searchableObjectType))
                {
                    continue;
                }

                SearchableObjectTypeDescription desc = SearchableObjectTypeDescription.GetDescription(searchableObjectType);

                if (desc.IsDatabaseObject)
                {
                    if (!string.IsNullOrEmpty(requestParams.Schema))
                    {
                        SearchableObject.Search(result, searchableObjectType, dataContainer.ConnectionInfo, context.Parameters.Database, requestParams.SearchText ?? string.Empty, false, requestParams.Schema, true, true);
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(requestParams.SearchText))
                        {
                            SearchableObject.Search(result, searchableObjectType, dataContainer.ConnectionInfo, context.Parameters.Database, requestParams.SearchText, false, true);
                        }
                        else
                        {
                            SearchableObject.Search(result, searchableObjectType, dataContainer.ConnectionInfo, context.Parameters.Database, true);
                        }
                    }
                }
                else
                {
                    // server object
                    if (string.IsNullOrEmpty(requestParams.SearchText))
                    {
                        SearchableObject.Search(result, searchableObjectType, dataContainer.ConnectionInfo, true);
                    }
                    else
                    {
                        SearchableObject.Search(result, searchableObjectType, dataContainer.ConnectionInfo, requestParams.SearchText, false, true);
                    }
                }

                foreach (SearchableObject obj in result)
                {
                    res.Add(new SearchResultItem
                    {
                        Name = obj.Name,
                        Type = type,
                        Schema = obj.Schema
                    });
                }
            }
            await requestContext.SendResult(res.ToArray());
        }

        internal async Task HandleDetachDatabaseRequest(DetachDatabaseRequestParams requestParams, RequestContext<string> requestContext)
        {
            var handler = this.GetObjectTypeHandler(SqlObjectType.Database) as DatabaseHandler;
            var sqlScript = handler.Detach(requestParams);
            await requestContext.SendResult(sqlScript);
        }

        internal async Task HandleAttachDatabaseRequest(AttachDatabaseRequestParams requestParams, RequestContext<string> requestContext)
        {
            var handler = this.GetObjectTypeHandler(SqlObjectType.Database) as DatabaseHandler;
            var sqlScript = handler.Attach(requestParams);
            await requestContext.SendResult(sqlScript);
        }

        internal async Task HandleDropDatabaseRequest(DropDatabaseRequestParams requestParams, RequestContext<DropDatabaseResponse> requestContext)
        {
            var handler = this.GetObjectTypeHandler(SqlObjectType.Database) as DatabaseHandler;
            var operation = new DropDatabaseOperation(handler, requestParams);

            if (requestParams.GenerateScript)
            {
                operation.Execute(TaskExecutionMode.Script);
                await requestContext.SendResult(new DropDatabaseResponse
                {
                    Script = operation.ScriptContent ?? string.Empty,
                });
                return;
            }

            ConnectionInfo connInfo;
            ConnectionServiceInstance.TryFindConnection(requestParams.ConnectionUri, out connInfo);
            TaskMetadata metadata = new TaskMetadata
            {
                Name = DropDatabaseOperation.TaskName,
                Description = operation.TaskDescription,
                TaskExecutionMode = TaskExecutionMode.Execute,
                ServerName = connInfo?.ConnectionDetails?.ServerName,
                DatabaseName = requestParams.Database ?? connInfo?.ConnectionDetails?.DatabaseName,
                TaskOperation = operation,
                OwnerUri = requestParams.ConnectionUri,
                OperationName = typeof(DropDatabaseOperation).Name,
            };
            SqlTask sqlTask = SqlTaskManager.Instance.CreateTask<SqlTask>(metadata);
            TaskExecutionResult taskResult = await RunTaskAsync(sqlTask);

            await requestContext.SendResult(new DropDatabaseResponse
            {
                TaskId = taskResult.TaskId,
                ErrorMessage = taskResult.ErrorMessage,
            });
        }

        internal async Task HandlePurgeQueryStoreDataRequest(PurgeQueryStoreDataRequestParams requestParams, RequestContext<PurgeQueryStoreDataRequestResponse> requestContext)
        {
            var handler = this.GetObjectTypeHandler(SqlObjectType.Database) as DatabaseHandler;
            handler.PurgeQueryStoreData(requestParams);
            await requestContext.SendResult(new PurgeQueryStoreDataRequestResponse());
        }

        private IObjectTypeHandler GetObjectTypeHandler(SqlObjectType objectType)
        {
            foreach (var handler in objectTypeHandlers.Value)
            {
                if (handler.CanHandleType(objectType))
                {
                    return handler;
                }
            }
            throw new NotSupportedException($"No handler found for object type '{objectType.ToString()}'");
        }

        private static async Task<TaskExecutionResult> RunTaskAsync(
            SqlTask sqlTask,
            Exception executionException = null)
        {
            await sqlTask.RunAsync();

            string errorMessage = null;
            if (sqlTask.TaskStatus != SqlTaskStatus.Succeeded)
            {
                errorMessage = executionException?.Message;
                if (string.IsNullOrWhiteSpace(errorMessage))
                {
                    errorMessage = sqlTask.Messages.LastOrDefault(m => !string.IsNullOrWhiteSpace(m.Description))?.Description;
                }
            }

            return new TaskExecutionResult
            {
                TaskId = sqlTask.TaskId.ToString(),
                ErrorMessage = errorMessage,
            };
        }

        private SqlObjectViewContext GetContext(string contextId)
        {
            if (contextMap.TryGetValue(contextId, out SqlObjectViewContext context))
            {
                return context;
            }
            throw new ArgumentException($"Context '{contextId}' not found");
        }

        private sealed class TaskExecutionResult
        {
            public string TaskId { get; set; }

            public string ErrorMessage { get; set; }
        }
    }
}