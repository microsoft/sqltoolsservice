//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable
#pragma warning disable CS8632

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.SqlTools.Extensibility;
using Microsoft.SqlTools.Hosting;
using Microsoft.SqlTools.Hosting.Protocol;
using Microsoft.SqlTools.ServiceLayer.AzureBlob;
using Microsoft.SqlTools.ServiceLayer.Connection;
using Microsoft.SqlTools.ServiceLayer.DacFx;
using Microsoft.SqlTools.ServiceLayer.SqlPackage;
using Microsoft.SqlTools.ServiceLayer.DisasterRecovery;
using Microsoft.SqlTools.ServiceLayer.EditData;
using Microsoft.SqlTools.ServiceLayer.ExecutionPlan;
using Microsoft.SqlTools.ServiceLayer.FlatFile;
using Microsoft.SqlTools.ServiceLayer.FileBrowser;
using Microsoft.SqlTools.ServiceLayer.Hosting;
using Microsoft.SqlTools.ServiceLayer.Metadata;
using Microsoft.SqlTools.ServiceLayer.ObjectExplorer;
using Microsoft.SqlTools.ServiceLayer.ObjectManagement;
using Microsoft.SqlTools.ServiceLayer.Profiler;
using Microsoft.SqlTools.ServiceLayer.QueryExecution;
using Microsoft.SqlTools.ServiceLayer.SchemaCompare;
using Microsoft.SqlTools.ServiceLayer.SchemaDesigner;
using Microsoft.SqlTools.ServiceLayer.Scripting;
using Microsoft.SqlTools.ServiceLayer.SqlContext;
using Microsoft.SqlTools.ServiceLayer.SqlProjects;
using Microsoft.SqlTools.ServiceLayer.TableDesigner;
using Microsoft.SqlTools.ServiceLayer.TaskServices;
using Microsoft.SqlTools.ServiceLayer.Utility;
using Microsoft.SqlTools.LanguageService.Formatter;
using Microsoft.SqlTools.LanguageService.LanguageServices;
using Microsoft.SqlTools.LanguageService.Workspace;
using Microsoft.SqlTools.SqlCore.ObjectExplorer.SmoModel;

namespace Microsoft.SqlTools.ServiceLayer
{
    /// <summary>
    /// Provides support for starting up a service host. This is a common responsibility
    /// for both the main service program and test driver that interacts with it
    /// </summary>
    public static class HostLoader
    {
        private static Lock lockObject = new();
        private static bool isLoaded;

        internal static ServiceHost CreateAndStartServiceHost(SqlToolsContext sqlToolsContext, ServiceLayerCommandOptions? commandOptions, Stream? inputStream = null, Stream? outputStream = null)
        {
            ServiceHost serviceHost = ServiceHost.Instance;
            lock (lockObject)
            {
                if (!isLoaded)
                {
                    // Grab the instance of the service host
                    serviceHost.Initialize(inputStream, outputStream);

                    InitializeRequestHandlersAndServices(serviceHost, sqlToolsContext, commandOptions);

                    // Start the service only after all request handlers are setup. This is vital
                    // as otherwise the Initialize event can be lost - it's processed and discarded before the handler
                    // is hooked up to receive the message
                    serviceHost.Start().GetAwaiter().GetResult();
                    isLoaded = true;
                }
            }
            return serviceHost;
        }

        private static void InitializeRequestHandlersAndServices(ServiceHost serviceHost, SqlToolsContext sqlToolsContext, ServiceLayerCommandOptions? commandOptions)
        {
            RegisteredServiceProvider serviceProvider = CreateServiceProvider();
            serviceProvider.RegisterSingleService(sqlToolsContext);
            serviceProvider.RegisterSingleService(serviceHost);

            // Initialize and register singleton services so they're accessible for any hosted service
            WorkspaceService<SqlToolsSettings>.Instance.InitializeService(serviceHost);
            // Wire the workspace lifecycle callbacks here since the LanguageService project cannot
            // reference the concrete ServiceHost (inverted control).
            serviceHost.RegisterInitializeTask(WorkspaceService<SqlToolsSettings>.Instance.HandleInitialize);
            serviceHost.RegisterShutdownTask(WorkspaceService<SqlToolsSettings>.Instance.HandleShutdown);
            serviceProvider.RegisterSingleService(WorkspaceService<SqlToolsSettings>.Instance);

            ConnectionService.Instance.InitializeService(serviceHost, commandOptions);
            serviceProvider.RegisterSingleService(ConnectionService.Instance);

            TSqlLanguageService.Instance.InitializeService(serviceHost, sqlToolsContext, ConnectionService.Instance, SqlProjectsService.Instance, WorkspaceService<SqlToolsSettings>.Instance);
            serviceProvider.RegisterSingleService(TSqlLanguageService.Instance);

            QueryExecutionService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(QueryExecutionService.Instance);

            EditDataService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(EditDataService.Instance);

            MetadataService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(MetadataService.Instance);

            ScriptingService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(ScriptingService.Instance);

            DisasterRecoveryService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(DisasterRecoveryService.Instance);

            FileBrowserService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(FileBrowserService.Instance);

            ProfilerService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(ProfilerService.Instance);

            DacFxService.Instance.InitializeService(serviceHost, commandOptions);
            serviceProvider.RegisterSingleService(DacFxService.Instance);

            SqlPackageService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(SqlPackageService.Instance);

            SchemaCompare.SchemaCompareService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(SchemaCompareService.Instance);

            TableDesignerService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(TableDesignerService.Instance);

            BlobService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(BlobService.Instance);

            FlatFileService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(FlatFileService.Instance);

            InitializeHostedServices(serviceProvider, serviceHost);
            serviceHost.ServiceProvider = serviceProvider;

            // Wire the formatter's host-specific seams here (inverted control) since the formatter lives in the
            // LanguageService library and cannot reference the concrete SqlToolsSettings/WorkspaceService types.
            TSqlFormatterService formatterService = serviceProvider.GetService<TSqlFormatterService>();
            if (formatterService != null)
            {
                formatterService.SetFileResolver(uri => WorkspaceService<SqlToolsSettings>.Instance.Workspace?.GetFile(uri));
                WorkspaceService<SqlToolsSettings>.Instance.RegisterConfigChangeCallback((newSettings, oldSettings, eventContext) =>
                {
                    formatterService.UpdateFormatterSettings(newSettings?.SqlTools?.Format);
                    return Task.FromResult(true);
                });
            }

            ExecutionPlanService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(ExecutionPlanService.Instance);

            ObjectManagementService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(ObjectManagementService.Instance);

            SqlProjectsService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(SqlProjectsService.Instance);

            SchemaDesignerService.Instance.InitializeService(serviceHost);
            serviceProvider.RegisterSingleService(SchemaDesignerService.Instance);

            serviceHost.InitializeRequestHandlers();
        }

        /// <summary>
        /// Internal to support testing. Creates a service provider with the hosted services and the services that
        /// Object Explorer looks up. A new <see cref="IHostedService"/> must be added to the list here to be loaded.
        /// </summary>
        internal static RegisteredServiceProvider CreateServiceProvider()
        {
            IHostedService[] hostedServices =
            [
                new ObjectExplorerService(),
                new SerializationService(),
                new TaskService(),
                new TSqlFormatterService()
            ];

            return new RegisteredServiceProvider()
                .Register<IHostedService>(() => hostedServices)
                .RegisterObjectExplorerServices();
        }

        /// <summary>
        /// Internal to support testing. Initializes <see cref="IHostedService"/> instances in the service,
        /// and registers them for their preferred service type
        /// </summary>
        internal static void InitializeHostedServices(RegisteredServiceProvider provider, IProtocolEndpoint host)
        {
            // Pre-register all services before initializing. This ensures that if one service wishes to reference
            // another one during initialization, it will be able to safely do so
            foreach (IHostedService service in provider.GetServices<IHostedService>())
            {
                provider.RegisterSingleService(service.ServiceType, service);
            }

            ServiceHost serviceHost = host as ServiceHost;
            foreach (IHostedService service in provider.GetServices<IHostedService>())
            {
                // Initialize all hosted services, and register them in the service provider for their requested
                // service type. This ensures that when searching for the ConnectionService you can get it without
                // searching for an IHostedService of type ConnectionService
                service.InitializeService(host);

                IDisposable disposable = service as IDisposable;
                if (serviceHost != null && disposable != null)
                {
                    serviceHost.RegisterShutdownTask((_, _) =>
                    {
                        disposable.Dispose();
                        return Task.FromResult(0);
                    });
                }
            }
        }
    }
}
